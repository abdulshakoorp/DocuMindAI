using System.Linq.Expressions;
using DocuMind.Application.Abstractions;
using DocuMind.Domain;
using Microsoft.EntityFrameworkCore;

namespace DocuMind.Application.Retrieval;

public sealed record KeywordHit(Guid ChunkId, double Score);

public interface IKeywordSearch
{
    Task<IReadOnlyList<KeywordHit>> SearchAsync(Guid ownerId, IReadOnlyCollection<Guid> knowledgeBaseIds, string query, int limit, CancellationToken ct = default);
}

/// <summary>
/// Portable keyword search. LIKE selects the chunks that contain the most query terms, then BM25 orders them in memory.
/// Uses no provider-specific SQL, so it works unchanged on SQL Server.
/// </summary>
public sealed class EfKeywordSearch(IAppDbContextFactory contexts) : IKeywordSearch
{
    private const int MaxTerms = 10;
    private const int MaxCandidates = 200;

    // Matching only one word of a longer question is usually a coincidence.
    private const double MinTermCoverage = 0.4;

    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "a", "about", "after", "all", "also", "an", "and", "any", "are", "as", "at", "be", "been", "but", "by", "can", "could", "did", "do", "does",
        "each", "explain", "find", "for", "from", "get", "give", "had", "has", "have", "how", "i", "if", "in", "into", "is", "it", "its", "list", "many",
        "me", "more", "much", "my", "no", "not", "of", "on", "or", "our", "please", "say", "should", "show", "so", "some", "such", "tell", "than", "that",
        "the", "their", "them", "then", "there", "these", "they", "this", "to", "us", "was", "we", "were", "what", "when", "where", "which", "who",
        "why", "will", "with", "would", "you", "your",
    };

    public async Task<IReadOnlyList<KeywordHit>> SearchAsync(Guid ownerId, IReadOnlyCollection<Guid> knowledgeBaseIds, string query, int limit, CancellationToken ct = default)
    {
        var terms = ExtractTerms(query);
        if (terms.Count == 0 || knowledgeBaseIds.Count == 0)
        {
            return [];
        }
        var required = Math.Max(1, (int)Math.Ceiling(terms.Count * MinTermCoverage));

        await using var db = await contexts.CreateAsync(ct);
        var searchable = db.DocumentChunks.AsNoTracking().Where(c => c.OwnerId == ownerId && knowledgeBaseIds.Contains(c.KnowledgeBaseId)
            && c.Document!.Status != DocumentStatus.Deleting && c.IndexRunId == c.Document.ActiveIndexRunId);
        var matches = MatchCount(terms);
        var candidates = await searchable
            .Where(Expression.Lambda<Func<DocumentChunk, bool>>(Expression.GreaterThanOrEqual(matches.Body, Expression.Constant(required)), matches.Parameters))
            .OrderByDescending(matches).ThenBy(c => c.DocumentId).ThenBy(c => c.Order)
            .Take(MaxCandidates)
            .Select(c => new { c.Id, c.Content, c.Heading, c.TokenCount })
            .ToListAsync(ct);

        return RankBm25(terms, candidates.Select(c => (c.Id, $"{c.Heading}\n{c.Content}", c.TokenCount)).ToList()).Take(limit).ToList();
    }

    internal static IReadOnlyList<string> ExtractTerms(string query)
    {
        var terms = new List<string>();
        var start = -1;
        for (var i = 0; i <= query.Length; i++)
        {
            if (i < query.Length && char.IsLetterOrDigit(query[i]))
            {
                start = start < 0 ? i : start;
                continue;
            }
            if (start >= 0)
            {
                var term = query[start..i].ToLowerInvariant();
                if ((term.Length > 1 || char.IsDigit(term[0])) && !StopWords.Contains(term) && !terms.Contains(term))
                {
                    terms.Add(term);
                }
                start = -1;
            }
        }
        return terms.Take(MaxTerms).ToList();
    }

    internal static IEnumerable<KeywordHit> RankBm25(IReadOnlyList<string> terms, IReadOnlyList<(Guid Id, string Text, int Length)> candidates)
    {
        const double k1 = 1.2, b = 0.75;
        if (candidates.Count == 0)
        {
            return [];
        }
        var averageLength = Math.Max(1, candidates.Average(c => c.Length));
        var counts = candidates.Select(c => terms.Select(t => CountOccurrences(c.Text, t)).ToArray()).ToList();
        var idf = terms.Select((_, t) =>
        {
            var containing = counts.Count(c => c[t] > 0);
            return Math.Log(1 + (candidates.Count - containing + 0.5) / (containing + 0.5));
        }).ToArray();

        return candidates.Select((candidate, i) =>
        {
            var norm = k1 * (1 - b + b * candidate.Length / averageLength);
            return new KeywordHit(candidate.Id, terms.Select((_, t) => idf[t] * counts[i][t] * (k1 + 1) / (counts[i][t] + norm)).Sum());
        }).OrderByDescending(h => h.Score).ToList();
    }

    private static int CountOccurrences(string text, string term)
    {
        var count = 0;
        for (var i = text.IndexOf(term, StringComparison.OrdinalIgnoreCase); i >= 0; i = text.IndexOf(term, i + term.Length, StringComparison.OrdinalIgnoreCase))
        {
            count++;
        }
        return count;
    }

    /// <summary>Builds: (contains term 1 ? 1 : 0) + (contains term 2 ? 1 : 0) + …</summary>
    private static Expression<Func<DocumentChunk, int>> MatchCount(IReadOnlyList<string> terms)
    {
        var chunk = Expression.Parameter(typeof(DocumentChunk), "c");
        Expression sum = Expression.Constant(0);
        foreach (var term in terms)
        {
            // Terms contain only letters and digits, so no LIKE escaping is needed.
            var pattern = $"%{term}%";
            Expression<Func<DocumentChunk, bool>> contains = c =>
                EF.Functions.Like(c.Content, pattern) || (c.Heading != null && EF.Functions.Like(c.Heading, pattern));
            var body = new ReplaceParameter(contains.Parameters[0], chunk).Visit(contains.Body);
            sum = Expression.Add(sum, Expression.Condition(body, Expression.Constant(1), Expression.Constant(0)));
        }
        return Expression.Lambda<Func<DocumentChunk, int>>(sum, chunk);
    }

    private sealed class ReplaceParameter(ParameterExpression from, ParameterExpression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : node;
    }
}
