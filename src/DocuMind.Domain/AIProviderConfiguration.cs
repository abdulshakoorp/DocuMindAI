namespace DocuMind.Domain;

public class AIProviderConfiguration : OwnedEntity
{
    public required string Name { get; set; }
    public AiProviderKind Provider { get; set; }

    /// <summary>Null means the provider's public endpoint (OpenAI only).</summary>
    public string? Endpoint { get; set; }

    /// <summary>Ciphertext. Never leaves the infrastructure layer in decrypted form.</summary>
    public required string EncryptedApiKey { get; set; }

    /// <summary>Last characters of the key, for recognition in the UI.</summary>
    public required string ApiKeyHint { get; set; }

    public string? ChatModel { get; set; }
    public string? EmbeddingModel { get; set; }
    public int MaxOutputTokens { get; set; } = 2048;

    /// <summary>Null sends no temperature; some reasoning models reject the parameter.</summary>
    public double? Temperature { get; set; }

    public bool IsDefaultChat { get; set; }
    public bool IsDefaultEmbedding { get; set; }

    public CapabilityStatus ChatStatus { get; set; }
    public CapabilityStatus EmbeddingStatus { get; set; }
    public DateTime? LastTestedAtUtc { get; set; }
    public string? LastTestMessage { get; set; }

    /// <summary>USD per million tokens. Overrides the configured price table when set.</summary>
    public double? ChatInputPrice { get; set; }
    public double? ChatOutputPrice { get; set; }
    public double? EmbeddingPrice { get; set; }
}
