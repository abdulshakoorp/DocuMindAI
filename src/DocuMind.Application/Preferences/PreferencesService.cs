using System.Text.Json;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Common;
using DocuMind.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DocuMind.Application.Preferences;

public sealed class UserPreferences
{
    public int TopK { get; set; }
    public int ContextTokenBudget { get; set; }
    public int HistoryTokenBudget { get; set; }
    public double MinSimilarity { get; set; }
    public int ChunkSizeTokens { get; set; }
    public int ChunkOverlapTokens { get; set; }
    public bool AllowGeneralKnowledge { get; set; }
}

public sealed class PreferencesService(IAppDbContextFactory contexts, IOptionsMonitor<RagOptions> defaults)
{
    private const string Key = "preferences";

    public async Task<UserPreferences> GetAsync(Guid ownerId, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        var json = await db.ApplicationSettings.AsNoTracking()
            .Where(s => s.OwnerId == ownerId && s.Key == Key).Select(s => s.Value).FirstOrDefaultAsync(ct);
        return (json is null ? null : JsonSerializer.Deserialize<UserPreferences>(json)) ?? CreateDefaults();
    }

    public UserPreferences CreateDefaults()
    {
        var o = defaults.CurrentValue;
        return new UserPreferences
        {
            TopK = o.TopK,
            ContextTokenBudget = o.ContextTokenBudget,
            HistoryTokenBudget = o.HistoryTokenBudget,
            MinSimilarity = o.MinSimilarity,
            ChunkSizeTokens = o.ChunkSizeTokens,
            ChunkOverlapTokens = o.ChunkOverlapTokens,
        };
    }

    public async Task SaveAsync(Guid ownerId, UserPreferences p, CancellationToken ct = default)
    {
        Require(p.TopK is >= 1 and <= 50, "Sources per answer must be between 1 and 50.");
        Require(p.ContextTokenBudget is >= 500 and <= 200_000, "The context budget must be between 500 and 200,000 tokens.");
        Require(p.HistoryTokenBudget is >= 0 and <= 100_000, "The history budget must be between 0 and 100,000 tokens.");
        Require(p.MinSimilarity is >= 0 and <= 1, "Minimum similarity must be between 0 and 1.");
        Require(p.ChunkSizeTokens is >= 100 and <= 2000, "Chunk size must be between 100 and 2,000 tokens.");
        Require(p.ChunkOverlapTokens >= 0 && p.ChunkOverlapTokens <= p.ChunkSizeTokens / 2, "Overlap can be at most half the chunk size.");

        await using var db = await contexts.CreateAsync(ct);
        var setting = await db.ApplicationSettings.FirstOrDefaultAsync(s => s.OwnerId == ownerId && s.Key == Key, ct);
        if (setting is null)
        {
            setting = new ApplicationSetting { OwnerId = ownerId, Key = Key, Value = "" };
            db.ApplicationSettings.Add(setting);
        }
        setting.Value = JsonSerializer.Serialize(p);
        await db.SaveChangesAsync(ct);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new ValidationException(message);
        }
    }
}
