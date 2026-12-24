using DocuMind.Application.Abstractions;
using DocuMind.Application.Common;
using DocuMind.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;

namespace DocuMind.Application.Ai;

/// <summary>What the browser may see. The key itself is never included.</summary>
public sealed record ProviderView(
    Guid Id, string Name, AiProviderKind Provider, string? Endpoint, string MaskedApiKey, string? ChatModel, string? EmbeddingModel,
    int MaxOutputTokens, double? Temperature, bool IsDefaultChat, bool IsDefaultEmbedding, CapabilityStatus ChatStatus,
    CapabilityStatus EmbeddingStatus, DateTime? LastTestedAtUtc, string? LastTestMessage,
    double? ChatInputPrice, double? ChatOutputPrice, double? EmbeddingPrice);

public sealed class ProviderInput
{
    public Guid? Id { get; set; }
    public string Name { get; set; } = "";
    public AiProviderKind Provider { get; set; }
    public string? Endpoint { get; set; }

    /// <summary>Leave empty when editing to keep the stored key.</summary>
    public string? ApiKey { get; set; }
    public string? ChatModel { get; set; }
    public string? EmbeddingModel { get; set; }
    public int MaxOutputTokens { get; set; } = 2048;
    public double? Temperature { get; set; }
    public bool IsDefaultChat { get; set; } = true;
    public bool IsDefaultEmbedding { get; set; } = true;
    public double? ChatInputPrice { get; set; }
    public double? ChatOutputPrice { get; set; }
    public double? EmbeddingPrice { get; set; }
}

public sealed record AiReadiness(bool HasChat, bool HasEmbedding, string? EmbeddingModel);

public sealed class ProviderSettingsService(
    IAppDbContextFactory contexts,
    IAiClientFactory clients,
    ISecretProtector secrets,
    AiGateway gateway,
    IAuditLog audit,
    TimeProvider time)
{
    public async Task<IReadOnlyList<ProviderView>> ListAsync(Guid ownerId, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        var items = await db.AIProviderConfigurations.AsNoTracking().Where(c => c.OwnerId == ownerId).OrderBy(c => c.Name).ToListAsync(ct);
        return items.Select(ToView).ToList();
    }

    public async Task<AiReadiness> GetReadinessAsync(Guid ownerId, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        var items = await db.AIProviderConfigurations.AsNoTracking().Where(c => c.OwnerId == ownerId)
            .Select(c => new { c.IsDefaultChat, c.IsDefaultEmbedding, c.ChatModel, c.EmbeddingModel }).ToListAsync(ct);
        var embedding = items.FirstOrDefault(c => c.IsDefaultEmbedding && c.EmbeddingModel != null)?.EmbeddingModel;
        return new AiReadiness(items.Any(c => c.IsDefaultChat && c.ChatModel != null), embedding != null, embedding);
    }

    public async Task<ProviderView> SaveAsync(Guid ownerId, ProviderInput input, CancellationToken ct = default)
    {
        var name = input.Name.Trim();
        var chatModel = Clean(input.ChatModel);
        var embeddingModel = Clean(input.EmbeddingModel);
        var apiKey = Clean(input.ApiKey);
        Require(name.Length is > 0 and <= 100, "Enter a name of up to 100 characters.");
        Require(Enum.IsDefined(input.Provider), "Choose a provider.");
        Require(chatModel != null || embeddingModel != null, "Enter a chat model, an embedding model, or both.");
        Require((chatModel?.Length ?? 0) <= 200 && (embeddingModel?.Length ?? 0) <= 200, "Model names can have up to 200 characters.");
        Require(input.MaxOutputTokens is >= 16 and <= 200_000, "Max tokens must be between 16 and 200,000.");
        Require(input.Temperature is null or (>= 0 and <= 2), "Temperature must be between 0 and 2, or empty.");
        Require(new[] { input.ChatInputPrice, input.ChatOutputPrice, input.EmbeddingPrice }.All(p => p is null or (>= 0 and <= 10_000)), "Prices must be between 0 and 10,000.");
        Require(apiKey is null || (apiKey.Length is >= 4 and <= 500 && apiKey.All(c => c is > ' ' and < (char)127)), "The API key contains unexpected characters.");
        var endpoint = clients.ValidateEndpoint(input.Provider, Clean(input.Endpoint));

        await using var db = await contexts.CreateAsync(ct);
        AIProviderConfiguration config;
        if (input.Id is { } id)
        {
            config = await db.AIProviderConfigurations.FirstOrDefaultAsync(c => c.Id == id && c.OwnerId == ownerId, ct)
                ?? throw new NotFoundException("The provider");

            // Otherwise anyone with a borrowed session could point a stored key at a server they control.
            var destinationChanged = config.Provider != input.Provider || config.Endpoint != endpoint;
            Require(!destinationChanged || apiKey != null, "Enter the API key again when changing the provider or endpoint.");
            if (destinationChanged || apiKey != null || config.ChatModel != chatModel)
            {
                config.ChatStatus = CapabilityStatus.Untested;
            }
            if (destinationChanged || apiKey != null || config.EmbeddingModel != embeddingModel)
            {
                config.EmbeddingStatus = CapabilityStatus.Untested;
            }
        }
        else
        {
            Require(apiKey != null, "Enter an API key.");
            config = new AIProviderConfiguration { OwnerId = ownerId, Name = name, EncryptedApiKey = "", ApiKeyHint = "" };
            db.AIProviderConfigurations.Add(config);
        }

        if (apiKey != null)
        {
            config.EncryptedApiKey = secrets.Protect(ownerId, apiKey);
            // A short key would be mostly revealed by its last four characters.
            config.ApiKeyHint = apiKey.Length >= 12 ? apiKey[^4..] : "";
        }
        config.Name = name;
        config.Provider = input.Provider;
        config.Endpoint = endpoint;
        config.ChatModel = chatModel;
        config.EmbeddingModel = embeddingModel;
        config.MaxOutputTokens = input.MaxOutputTokens;
        config.Temperature = input.Temperature;
        config.IsDefaultChat = input.IsDefaultChat && chatModel != null;
        config.IsDefaultEmbedding = input.IsDefaultEmbedding && embeddingModel != null;
        config.ChatInputPrice = input.ChatInputPrice;
        config.ChatOutputPrice = input.ChatOutputPrice;
        config.EmbeddingPrice = input.EmbeddingPrice;

        foreach (var other in await db.AIProviderConfigurations.Where(c => c.OwnerId == ownerId && c.Id != config.Id).ToListAsync(ct))
        {
            other.IsDefaultChat &= !config.IsDefaultChat;
            other.IsDefaultEmbedding &= !config.IsDefaultEmbedding;
        }
        await db.SaveChangesAsync(ct);
        audit.Record(apiKey != null ? "provider.saved-with-new-key" : "provider.saved", ownerId, config.Id.ToString());
        return ToView(config);
    }

    public async Task DeleteAsync(Guid ownerId, Guid id, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        if (await db.AIProviderConfigurations.Where(c => c.Id == id && c.OwnerId == ownerId).ExecuteDeleteAsync(ct) == 0)
        {
            throw new NotFoundException("The provider");
        }
        audit.Record("provider.deleted", ownerId, id.ToString());
    }

    /// <summary>Calls each configured model once. Chat and embedding are judged separately, since a key may allow only one.</summary>
    public async Task<ProviderView> TestAsync(Guid ownerId, Guid id, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        var config = await db.AIProviderConfigurations.FirstOrDefaultAsync(c => c.Id == id && c.OwnerId == ownerId, ct)
            ?? throw new NotFoundException("The provider");
        var context = new UsageContext(AiOperation.ConnectionTest);
        var results = new List<string>();

        if (config.ChatModel is { } chat)
        {
            (config.ChatStatus, var message) = await ProbeAsync(async () =>
            {
                await gateway.CompleteAsync(gateway.Resolve(config, chat), [new ChatMessage(ChatRole.User, "Reply with OK.")], 64, context, ct);
                return "working";
            });
            results.Add($"Chat ({chat}): {message}");
        }
        if (config.EmbeddingModel is { } embedding)
        {
            (config.EmbeddingStatus, var message) = await ProbeAsync(async () =>
            {
                var vectors = await gateway.EmbedAsync(gateway.Resolve(config, embedding), ["connection test"], context, ct);
                return $"working, {vectors[0].Length} dimensions";
            });
            results.Add($"Embeddings ({embedding}): {message}");
        }

        config.LastTestedAtUtc = time.GetUtcNow().UtcDateTime;
        config.LastTestMessage = Text.Truncate(string.Join("\n", results), 1000);
        await db.SaveChangesAsync(ct);
        return ToView(config);
    }

    /// <summary>Lists the models a key can access, so the names entered by the user can be checked.</summary>
    public async Task<IReadOnlyList<string>> ListModelsAsync(Guid ownerId, Guid id, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        var config = await db.AIProviderConfigurations.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id && c.OwnerId == ownerId, ct)
            ?? throw new NotFoundException("The provider");
        return await clients.ListModelsAsync(gateway.Resolve(config, "").Connection, ct);
    }

    private static async Task<(CapabilityStatus, string)> ProbeAsync(Func<Task<string>> probe)
    {
        try
        {
            return (CapabilityStatus.Working, await probe());
        }
        catch (AppException ex)
        {
            return (CapabilityStatus.Failed, ex.Message);
        }
    }

    private static ProviderView ToView(AIProviderConfiguration c) => new(
        c.Id, c.Name, c.Provider, c.Endpoint, "••••••••" + c.ApiKeyHint, c.ChatModel, c.EmbeddingModel, c.MaxOutputTokens, c.Temperature,
        c.IsDefaultChat, c.IsDefaultEmbedding, c.ChatStatus, c.EmbeddingStatus, c.LastTestedAtUtc, c.LastTestMessage,
        c.ChatInputPrice, c.ChatOutputPrice, c.EmbeddingPrice);

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static void Require([System.Diagnostics.CodeAnalysis.DoesNotReturnIf(false)] bool condition, string message)
    {
        if (!condition)
        {
            throw new ValidationException(message);
        }
    }
}
