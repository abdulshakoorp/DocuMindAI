using DocuMind.Application.Abstractions;
using DocuMind.Application.Ai;
using DocuMind.Application.Preferences;
using DocuMind.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace DocuMind.Application.Retrieval;

public sealed record RetrievedChunk(
    Guid ChunkId, Guid DocumentId, int VersionNumber, string DocumentName, string Content, int TokenCount, int? PageStart, int? PageEnd,
    string? Section, string? Heading, string? Worksheet, double Score, double? Similarity);

/// <summary>
/// Hybrid search: vector and keyword rankings merged with Reciprocal Rank Fusion. Without an embedding model only the
/// keyword ranking is used.
/// </summary>
public sealed class RetrievalService(
    IAppDbContextFactory contexts,
    IVectorStore vectors,
    IKeywordSearch keywords,
    AiGateway ai,
    ILogger<RetrievalService> logger)
{
    private const int FusionConstant = 60;

    public async Task<IReadOnlyList<RetrievedChunk>> SearchAsync(
        Guid ownerId, IReadOnlyCollection<Guid> knowledgeBaseIds, string query, ResolvedModel? embeddingModel, UserPreferences prefs, Guid? conversationId, CancellationToken ct)
    {
        // Fetch extra: some hits belong to unpublished index runs, and fusion works better with deeper lists.
        var depth = Math.Max(prefs.TopK * 4, 20);

        IReadOnlyList<VectorSearchHit> semantic = [];
        if (embeddingModel != null)
        {
            var embedding = await ai.EmbedAsync(embeddingModel, [query], new UsageContext(AiOperation.QueryEmbedding, conversationId), ct);
            semantic = (await vectors.SearchAsync(new VectorQuery(ownerId, knowledgeBaseIds, embeddingModel.Model, embedding[0], depth), ct))
                .Where(h => h.Score >= prefs.MinSimilarity).ToList();
        }
        var lexical = await keywords.SearchAsync(ownerId, knowledgeBaseIds, query, depth, ct);

        var scores = new Dictionary<Guid, double>();
        for (var i = 0; i < semantic.Count; i++)
        {
            scores[semantic[i].ChunkId] = 1.0 / (FusionConstant + i + 1);
        }
        for (var i = 0; i < lexical.Count; i++)
        {
            scores[lexical[i].ChunkId] = scores.GetValueOrDefault(lexical[i].ChunkId) + 1.0 / (FusionConstant + i + 1);
        }
        if (scores.Count == 0)
        {
            return [];
        }

        // The stores only return ids. Text is read here, where ownership and visibility are checked once more.
        await using var db = await contexts.CreateAsync(ct);
        var ids = scores.Keys.ToList();
        var rows = await db.DocumentChunks.AsNoTracking()
            .Where(c => ids.Contains(c.Id) && c.OwnerId == ownerId && knowledgeBaseIds.Contains(c.KnowledgeBaseId)
                && c.Document!.OwnerId == ownerId && c.Document.Status != DocumentStatus.Deleting && c.IndexRunId == c.Document.ActiveIndexRunId)
            .Select(c => new { Chunk = c, DocumentName = c.Document!.Name })
            .ToListAsync(ct);

        var similarity = semantic.ToDictionary(h => h.ChunkId, h => h.Score);
        var ranked = rows
            .Select(r => new RetrievedChunk(r.Chunk.Id, r.Chunk.DocumentId, r.Chunk.VersionNumber, r.DocumentName, r.Chunk.Content, r.Chunk.TokenCount,
                r.Chunk.PageStart, r.Chunk.PageEnd, r.Chunk.Section, r.Chunk.Heading, r.Chunk.Worksheet, scores[r.Chunk.Id],
                similarity.TryGetValue(r.Chunk.Id, out var s) ? s : null))
            .OrderByDescending(r => r.Score).ThenByDescending(r => r.Similarity);

        var selected = SelectWithinBudget(ranked, prefs.TopK, prefs.ContextTokenBudget);
        logger.LogInformation("Retrieval found {Semantic} semantic and {Lexical} keyword matches; using {Selected}", semantic.Count, lexical.Count, selected.Count);
        return selected;
    }

    internal static IReadOnlyList<RetrievedChunk> SelectWithinBudget(IEnumerable<RetrievedChunk> ranked, int topK, int tokenBudget)
    {
        var selected = new List<RetrievedChunk>();
        foreach (var chunk in ranked)
        {
            if (selected.Count == topK)
            {
                break;
            }
            // Skip a chunk that does not fit rather than stopping: a smaller one further down may still fit.
            if (chunk.TokenCount <= tokenBudget)
            {
                selected.Add(chunk);
                tokenBudget -= chunk.TokenCount;
            }
        }
        return selected;
    }
}
