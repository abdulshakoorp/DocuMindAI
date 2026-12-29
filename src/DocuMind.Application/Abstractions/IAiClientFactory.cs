using DocuMind.Domain;
using Microsoft.Extensions.AI;

namespace DocuMind.Application.Abstractions;

/// <summary>Decrypted connection details. Deliberately not a record: a generated ToString would print the key.</summary>
public sealed class AiConnection(AiProviderKind provider, string? endpoint, string apiKey)
{
    public AiProviderKind Provider { get; } = provider;
    public string? Endpoint { get; } = endpoint;
    public string ApiKey { get; } = apiKey;
}

/// <summary>Creates provider clients. All failures surface as <see cref="Common.AiProviderException"/>.</summary>
public interface IAiClientFactory
{
    /// <summary>Checks an endpoint against the SSRF policy.</summary>
    /// <returns>The normalised endpoint, or null for the provider's default.</returns>
    string? ValidateEndpoint(AiProviderKind provider, string? endpoint);
    IChatClient CreateChatClient(AiConnection connection, string model);
    IEmbeddingGenerator<string, Embedding<float>> CreateEmbeddingGenerator(AiConnection connection, string model);
    Task<IReadOnlyList<string>> ListModelsAsync(AiConnection connection, CancellationToken cancellationToken = default);
}

public enum SecretKind
{
    ApiKey,
    CloudToken,
}

/// <summary>Encrypts secrets at rest. Ciphertext is bound to its owner and to its kind.</summary>
public interface ISecretProtector
{
    string Protect(Guid ownerId, string plaintext, SecretKind kind = SecretKind.ApiKey);
    string Unprotect(Guid ownerId, string ciphertext, SecretKind kind = SecretKind.ApiKey);
}

/// <summary>Security-relevant events. Details must not contain secrets or document content.</summary>
public interface IAuditLog
{
    void Record(string action, Guid? userId, string? target = null, bool succeeded = true);
}
