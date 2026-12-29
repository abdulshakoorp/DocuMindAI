using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Common;
using DocuMind.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace DocuMind.Application.Ai;

/// <summary>A user's model, ready to call. Not a record, because it carries the decrypted key.</summary>
public sealed class ResolvedModel(AIProviderConfiguration configuration, AiConnection connection, string model)
{
    public AIProviderConfiguration Configuration { get; } = configuration;
    public AiConnection Connection { get; } = connection;
    public string Model { get; } = model;
}

public readonly record struct UsageContext(AiOperation Operation, Guid? ConversationId = null, Guid? DocumentId = null);

/// <summary>Every model call goes through here, so usage is always recorded.</summary>
public sealed class AiGateway(
    IAppDbContextFactory contexts,
    IAiClientFactory clients,
    ISecretProtector secrets,
    TokenCounter tokens,
    CostEstimator costs,
    ILogger<AiGateway> logger)
{
    public async Task<ResolvedModel?> FindChatModelAsync(Guid ownerId, CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        var config = await db.AIProviderConfigurations.AsNoTracking()
            .FirstOrDefaultAsync(c => c.OwnerId == ownerId && c.IsDefaultChat && c.ChatModel != null, ct);
        return config is null ? null : Resolve(config, config.ChatModel!);
    }

    public async Task<ResolvedModel?> FindEmbeddingModelAsync(Guid ownerId, CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        var config = await db.AIProviderConfigurations.AsNoTracking()
            .FirstOrDefaultAsync(c => c.OwnerId == ownerId && c.IsDefaultEmbedding && c.EmbeddingModel != null, ct);
        return config is null ? null : Resolve(config, config.EmbeddingModel!);
    }

    public ResolvedModel Resolve(AIProviderConfiguration config, string model) =>
        new(config, new AiConnection(config.Provider, config.Endpoint, secrets.Unprotect(config.OwnerId, config.EncryptedApiKey)), model);

    public async Task<IReadOnlyList<ReadOnlyMemory<float>>> EmbedAsync(
        ResolvedModel model, IReadOnlyList<string> inputs, UsageContext context, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        UsageDetails? usage = null;
        var succeeded = false;
        try
        {
            using var generator = clients.CreateEmbeddingGenerator(model.Connection, model.Model);
            var result = await generator.GenerateAsync(inputs, cancellationToken: ct);
            usage = result.Usage;
            if (result.Count != inputs.Count || result.Any(e => e.Vector.IsEmpty))
            {
                throw new AiProviderException(AiFailure.InvalidRequest, "The embedding model returned an unexpected result.");
            }
            succeeded = true;
            return result.Select(e => e.Vector).ToList();
        }
        finally
        {
            var input = usage?.InputTokenCount ?? usage?.TotalTokenCount;
            await RecordAsync(model, context, input ?? (succeeded ? inputs.Sum(tokens.Count) : 0), 0,
                input is null, model.Configuration.EmbeddingPrice, null, clock.Elapsed, succeeded);
        }
    }

    public async Task<string> CompleteAsync(ResolvedModel model, IList<ChatMessage> messages, int maxOutputTokens, UsageContext context, CancellationToken ct)
    {
        var text = new StringBuilder();
        await foreach (var part in StreamAsync(model, messages, maxOutputTokens, context, ct))
        {
            text.Append(part);
        }
        return text.ToString();
    }

    public async IAsyncEnumerable<string> StreamAsync(
        ResolvedModel model, IList<ChatMessage> messages, int maxOutputTokens, UsageContext context, [EnumeratorCancellation] CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var output = new StringBuilder();
        long? inputTokens = null, outputTokens = null, firstTextMs = null;
        var succeeded = false;
        try
        {
            using var client = clients.CreateChatClient(model.Connection, model.Model);
            var options = new ChatOptions { MaxOutputTokens = maxOutputTokens, Temperature = (float?)model.Configuration.Temperature };
            await foreach (var update in client.GetStreamingResponseAsync(messages, options, ct))
            {
                foreach (var usage in update.Contents.OfType<UsageContent>())
                {
                    inputTokens = usage.Details.InputTokenCount ?? inputTokens;
                    outputTokens = usage.Details.OutputTokenCount ?? outputTokens;
                }
                if (!string.IsNullOrEmpty(update.Text))
                {
                    firstTextMs ??= clock.ElapsedMilliseconds;
                    output.Append(update.Text);
                    yield return update.Text;
                }
            }
            succeeded = true;
        }
        finally
        {
            logger.LogInformation("AI call {Operation} to {Model}: first text after {FirstTextMs} ms, ended after {ElapsedMs} ms, succeeded: {Succeeded}",
                context.Operation, model.Model, firstTextMs, clock.ElapsedMilliseconds, succeeded);
            // A stopped stream reports no usage, but the tokens were still consumed.
            var billed = succeeded || output.Length > 0;
            await RecordAsync(model, context,
                inputTokens ?? (billed ? messages.Sum(m => tokens.Count(m.Text)) : 0),
                outputTokens ?? tokens.Count(output.ToString()),
                inputTokens is null || outputTokens is null,
                model.Configuration.ChatInputPrice, model.Configuration.ChatOutputPrice, clock.Elapsed, succeeded);
        }
    }

    private async Task RecordAsync(ResolvedModel model, UsageContext context, long input, long output, bool estimated,
        double? inputPrice, double? outputPrice, TimeSpan duration, bool succeeded)
    {
        try
        {
            // Not cancellable: usage must be recorded even when the user pressed Stop.
            await using var db = await contexts.CreateAsync(CancellationToken.None);
            db.AIUsageLogs.Add(new AIUsageLog
            {
                OwnerId = model.Configuration.OwnerId,
                Operation = context.Operation,
                Provider = model.Configuration.Provider,
                Model = model.Model,
                InputTokens = input,
                OutputTokens = output,
                IsEstimated = estimated,
                CostNanoUsd = costs.EstimateNanoUsd(model.Model, input, output, inputPrice, outputPrice),
                DurationMs = (int)Math.Min(duration.TotalMilliseconds, int.MaxValue),
                Succeeded = succeeded,
                ConversationId = context.ConversationId,
                DocumentId = context.DocumentId,
            });
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not record AI usage for {Operation}", context.Operation);
        }
    }
}
