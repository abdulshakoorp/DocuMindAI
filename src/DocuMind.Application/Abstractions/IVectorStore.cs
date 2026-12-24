using System.Data.Common;

namespace DocuMind.Application.Abstractions;

public sealed record VectorRecord(
    Guid ChunkId,
    Guid OwnerId,
    Guid KnowledgeBaseId,
    Guid DocumentId,
    Guid IndexRunId,
    string EmbeddingModel,
    ReadOnlyMemory<float> Embedding);

/// <summary>
/// The filter is mandatory: an owner, at least one knowledge base, and the model that produced the query vector.
/// Vectors from different models are not comparable.
/// </summary>
public sealed record VectorQuery(
    Guid OwnerId,
    IReadOnlyCollection<Guid> KnowledgeBaseIds,
    string EmbeddingModel,
    ReadOnlyMemory<float> Embedding,
    int TopK);

/// <param name="Score">Cosine similarity; higher is closer.</param>
public sealed record VectorSearchHit(Guid ChunkId, double Score, Guid KnowledgeBaseId, Guid DocumentId, Guid IndexRunId);

public sealed record VectorStoreHealth(bool IsHealthy, string Description, long VectorCount);

/// <summary>Restricts a delete to the output of particular processing runs.</summary>
public readonly record struct IndexRunScope
{
    public Guid? OnlyRunId { get; private init; }
    public Guid? ExceptRunId { get; private init; }

    public static IndexRunScope All => default;
    public static IndexRunScope Only(Guid runId) => new() { OnlyRunId = runId };
    public static IndexRunScope Except(Guid runId) => new() { ExceptRunId = runId };
}

/// <summary>
/// The only gateway to embeddings. Implementations must behave identically; see VectorStoreContractTests.
/// </summary>
/// <remarks>
/// Write methods accept the caller's transaction. A store inside the application database enlists in it, making chunk and
/// vector writes atomic. A store in another database ignores it, so callers must stay correct if a crash leaves the two out
/// of step: writes are idempotent per index run, and deletions are resumable.
/// </remarks>
public interface IVectorStore
{
    /// <summary>Inserts vectors, replacing any that have the same chunk id.</summary>
    Task UpsertAsync(IReadOnlyList<VectorRecord> records, DbTransaction? transaction = null, CancellationToken cancellationToken = default);

    /// <returns>The number of vectors removed.</returns>
    Task<int> DeleteByDocumentAsync(Guid ownerId, Guid documentId, IndexRunScope scope = default, DbTransaction? transaction = null, CancellationToken cancellationToken = default);

    /// <summary>Returns the closest vectors, best first.</summary>
    Task<IReadOnlyList<VectorSearchHit>> SearchAsync(VectorQuery query, CancellationToken cancellationToken = default);

    Task<long> CountByDocumentAsync(Guid ownerId, Guid documentId, CancellationToken cancellationToken = default);

    Task<VectorStoreHealth> CheckHealthAsync(CancellationToken cancellationToken = default);
}
