namespace DocuMind.Domain;

public class AIUsageLog : OwnedEntity
{
    public AiOperation Operation { get; set; }
    public AiProviderKind Provider { get; set; }
    public required string Model { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }

    /// <summary>True when the provider did not report usage and the token counts are a local estimate.</summary>
    public bool IsEstimated { get; set; }

    /// <summary>Billionths of a US dollar; null when no price is known. Integer, so SUM is exact on every provider.</summary>
    public long? CostNanoUsd { get; set; }
    public int DurationMs { get; set; }
    public bool Succeeded { get; set; }
    public Guid? ConversationId { get; set; }
    public Guid? DocumentId { get; set; }
}

/// <summary>Key/value settings owned by a user.</summary>
public class ApplicationSetting : OwnedEntity
{
    public required string Key { get; set; }
    public required string Value { get; set; }
}
