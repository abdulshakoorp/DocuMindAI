using System.ComponentModel.DataAnnotations;

namespace DocuMind.Application.Common;

public sealed class UploadOptions
{
    public const string Section = "Uploads";

    [Range(1, 2048)]
    public int MaxFileSizeMb { get; set; } = 100;

    [Range(1, 200)]
    public int MaxFilesPerSelection { get; set; } = 20;

    /// <summary>Per user. Uploads from the computer have their own limit, which is applied to the request.</summary>
    [Range(1, 10_000)]
    public int MaxCloudImportsPerMinute { get; set; } = 60;

    public long MaxFileSizeBytes => MaxFileSizeMb * 1024L * 1024L;
}

public sealed class ProcessingOptions
{
    public const string Section = "Processing";

    /// <summary>Set to false when DocuMind.Worker runs as a separate process.</summary>
    public bool RunInWebProcess { get; set; } = true;

    [Range(1, 16)]
    public int MaxConcurrency { get; set; } = 2;

    [Range(1, 10)]
    public int MaxAttempts { get; set; } = 4;

    [Range(1, 500)]
    public int BatchSize { get; set; } = 100;

    [Range(10, 3600)]
    public int LeaseSeconds { get; set; } = 90;

    [Range(0.05, 300)]
    public double PollSeconds { get; set; } = 3;

    /// <summary>First retry delay; doubles after each attempt.</summary>
    [Range(0, 600)]
    public double RetryBaseSeconds { get; set; } = 5;
}

public sealed class RagOptions
{
    public const string Section = "Rag";

    [Range(1, 50)]
    public int TopK { get; set; } = 8;

    [Range(500, 200_000)]
    public int ContextTokenBudget { get; set; } = 6000;

    [Range(0, 100_000)]
    public int HistoryTokenBudget { get; set; } = 2000;

    /// <summary>Cosine similarity below which a vector match is treated as unrelated.</summary>
    [Range(0, 1)]
    public double MinSimilarity { get; set; } = 0.2;

    [Range(100, 2000)]
    public int ChunkSizeTokens { get; set; } = 500;

    [Range(0, 500)]
    public int ChunkOverlapTokens { get; set; } = 75;

    /// <summary>Use the chat model to turn follow-ups into standalone search queries.</summary>
    public bool RewriteFollowUps { get; set; } = true;

    /// <summary>Longest wait for that query. After it, the previous and the new question are searched as they are.</summary>
    [Range(1, 100)]
    public int RewriteTimeoutSeconds { get; set; } = 5;

    /// <summary>Replace uncited answers with the "not found" reply when general knowledge is off.</summary>
    public bool RequireCitations { get; set; } = true;

    [Range(1, 1000)]
    public int MaxQuestionsPerMinute { get; set; } = 20;
}

public sealed class ModelPrice
{
    public double InputPerMillion { get; set; }
    public double OutputPerMillion { get; set; }
}

public sealed class PricingOptions
{
    public const string Section = "Pricing";

    /// <summary>USD per million tokens, keyed by model name. Values set on a provider in the UI take precedence.</summary>
    public Dictionary<string, ModelPrice> Models { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}
