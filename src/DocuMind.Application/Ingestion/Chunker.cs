using System.Text;
using System.Text.RegularExpressions;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Ai;

namespace DocuMind.Application.Ingestion;

public sealed record TextChunk(int Order, string Content, int TokenCount, int? PageStart, int? PageEnd, string? Section, string? Heading, string? Worksheet);

/// <summary>
/// Splits a document into token-bounded chunks. Chunks never cross a heading or worksheet, so each has exactly one section
/// reference. Paragraphs are kept whole when they fit, then split by sentence, then by token.
/// </summary>
public sealed partial class Chunker(TokenCounter tokens)
{
    private sealed record Piece(string Text, int Tokens, int? Page, bool IsRow);

    public IReadOnlyList<TextChunk> Chunk(ExtractedDocument document, int maxTokens, int overlapTokens)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxTokens, 10);
        overlapTokens = Math.Clamp(overlapTokens, 0, maxTokens / 2);

        var chunks = new List<TextChunk>();
        var pieces = new List<Piece>();
        var headings = new List<(int Level, string Text, string? Number)>();
        var hasNewContent = false;
        string? worksheet = null;

        foreach (var block in document.Blocks)
        {
            var text = Normalize(block.Text);
            if (text.Length == 0)
            {
                continue;
            }
            if (block.Worksheet != worksheet)
            {
                Flush(keepOverlap: false);
                worksheet = block.Worksheet;
            }
            if (block.Kind == BlockKind.Heading)
            {
                // Consecutive headings stay together and lead the text that follows them.
                if (hasNewContent)
                {
                    Flush(keepOverlap: false);
                }
                text = text.ReplaceLineEndings(" ");
                headings.RemoveAll(h => h.Level >= block.HeadingLevel);
                headings.Add((block.HeadingLevel, text, block.SectionNumber ?? ParseNumber(text)));
                if (block.SectionNumber is { } number && !text.StartsWith(number, StringComparison.Ordinal))
                {
                    text = $"{number} {text}";
                }
            }
            foreach (var part in Split(text, maxTokens))
            {
                var count = tokens.Count(part);
                if (pieces.Count > 0 && pieces.Sum(p => p.Tokens) + count > maxTokens)
                {
                    Flush(keepOverlap: true);
                    // The overlap must leave room for the new text.
                    while (pieces.Count > 0 && pieces.Sum(p => p.Tokens) + count > maxTokens)
                    {
                        pieces.RemoveAt(0);
                    }
                }
                pieces.Add(new Piece(part, count, block.Page, block.Kind == BlockKind.TableRow));
                hasNewContent |= block.Kind != BlockKind.Heading;
            }
        }
        hasNewContent |= pieces.Count > 0 && (chunks.Count == 0 || !chunks[^1].Content.EndsWith(pieces[^1].Text, StringComparison.Ordinal));
        Flush(keepOverlap: false);
        return chunks;

        void Flush(bool keepOverlap)
        {
            if (hasNewContent || (keepOverlap && pieces.Count > 0))
            {
                var content = Join(pieces);
                var pages = pieces.Where(p => p.Page != null).Select(p => p.Page!.Value).ToList();
                chunks.Add(new TextChunk(
                    chunks.Count, content, tokens.Count(content),
                    pages.Count > 0 ? pages.Min() : null, pages.Count > 0 ? pages.Max() : null,
                    headings.Count > 0 ? headings[^1].Number : null,
                    headings.Count > 0 ? string.Join(" > ", headings.Select(h => h.Text)) : null,
                    worksheet));
            }
            var overlap = keepOverlap ? TakeOverlap(pieces, overlapTokens) : [];
            pieces.Clear();
            pieces.AddRange(overlap);
            hasNewContent = false;
        }
    }

    private List<Piece> TakeOverlap(List<Piece> pieces, int budget)
    {
        var result = new List<Piece>();
        for (var i = pieces.Count - 1; i >= 0 && budget > 0; i--)
        {
            var piece = pieces[i];
            if (piece.Tokens > budget)
            {
                if (result.Count == 0 && !piece.IsRow)
                {
                    // Start at a word boundary; half a word has no meaning.
                    var tail = piece.Text[tokens.SuffixStart(piece.Text, budget)..];
                    var space = tail.IndexOf(' ');
                    tail = space >= 0 ? tail[(space + 1)..].Trim() : "";
                    if (tail.Length > 0)
                    {
                        result.Add(piece with { Text = tail, Tokens = tokens.Count(tail) });
                    }
                }
                break;
            }
            result.Insert(0, piece);
            budget -= piece.Tokens;
        }
        return result;
    }

    private IEnumerable<string> Split(string text, int maxTokens)
    {
        if (tokens.Count(text) <= maxTokens)
        {
            yield return text;
            yield break;
        }
        var current = new StringBuilder();
        var currentTokens = 0;
        foreach (var sentence in SentenceBoundary().Split(text).Where(s => !string.IsNullOrWhiteSpace(s)))
        {
            var rest = sentence;
            var count = tokens.Count(rest);
            if (currentTokens + count > maxTokens && current.Length > 0)
            {
                yield return current.ToString();
                current.Clear();
                currentTokens = 0;
            }
            while (count > maxTokens)
            {
                var cut = tokens.PrefixLength(rest, maxTokens);
                var space = rest.LastIndexOf(' ', Math.Max(cut - 1, 0));
                cut = space > cut / 2 ? space : Math.Max(cut, 1);
                if (cut < rest.Length && char.IsLowSurrogate(rest[cut]))
                {
                    cut = cut > 1 ? cut - 1 : cut + 1;
                }
                yield return rest[..cut].Trim();
                rest = rest[cut..].TrimStart();
                count = tokens.Count(rest);
            }
            if (rest.Length > 0)
            {
                current.Append(current.Length > 0 ? " " : "").Append(rest);
                currentTokens += count + 1;
            }
        }
        if (current.Length > 0)
        {
            yield return current.ToString();
        }
    }

    private static string Join(List<Piece> pieces)
    {
        var text = new StringBuilder();
        for (var i = 0; i < pieces.Count; i++)
        {
            if (i > 0)
            {
                text.Append(pieces[i].IsRow && pieces[i - 1].IsRow ? "\n" : "\n\n");
            }
            text.Append(pieces[i].Text);
        }
        return text.ToString();
    }

    internal static string Normalize(string text)
    {
        // NFKC folds PDF ligatures such as "ﬁ" so that searches match.
        text = RemoveInvalid(text).Normalize(NormalizationForm.FormKC).ReplaceLineEndings("\n").Replace("\u00AD", "");
        text = HorizontalSpace().Replace(text, " ");
        text = SpaceAroundNewline().Replace(text, "\n");
        return ExtraNewlines().Replace(text, "\n\n").Trim();
    }

    private static string RemoveInvalid(string text)
    {
        var result = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                result.Append(c).Append(text[++i]);
            }
            else if (!char.IsSurrogate(c) && (!char.IsControl(c) || c is '\n' or '\r' or '\t'))
            {
                result.Append(c);
            }
        }
        return result.ToString();
    }

    /// <summary>Reads a leading section number such as "5.3" in "5.3 Overtime".</summary>
    internal static string? ParseNumber(string heading)
    {
        var match = LeadingNumber().Match(heading);
        return match.Success ? match.Groups[1].Value : null;
    }

    [GeneratedRegex(@"^(?:(?:section|chapter|article)\s+)?(\d{1,3}(?:\.\d{1,3}){0,5})[.):]?\s+\S", RegexOptions.IgnoreCase)]
    private static partial Regex LeadingNumber();

    [GeneratedRegex(@"(?<=[.!?。！？؟][""')\]]?)\s+|\n+")]
    private static partial Regex SentenceBoundary();

    [GeneratedRegex(@"[^\S\n]+")]
    private static partial Regex HorizontalSpace();

    [GeneratedRegex(@" ?\n ?")]
    private static partial Regex SpaceAroundNewline();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex ExtraNewlines();
}
