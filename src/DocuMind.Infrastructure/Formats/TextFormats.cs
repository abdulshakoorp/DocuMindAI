using System.Text;
using System.Text.RegularExpressions;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Common;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace DocuMind.Infrastructure.Formats;

internal static class TextDecoder
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);

    /// <summary>Plain text has no signature, so the check is that the bytes do not look binary.</summary>
    public static async Task<bool> LooksLikeTextAsync(Stream content, CancellationToken ct)
    {
        var buffer = new byte[65536];
        var length = await content.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct);
        var head = buffer.AsSpan(0, length);
        if (head.StartsWith("%PDF-"u8) || head.StartsWith("PK\x03\x04"u8))
        {
            return false;
        }
        if (IsUtf16(head))
        {
            return true;
        }
        var control = 0;
        foreach (var b in head)
        {
            if (b == 0)
            {
                return false;
            }
            control += b < 32 && b is not ((byte)'\t' or (byte)'\n' or (byte)'\r' or (byte)'\f' or 27) ? 1 : 0;
        }
        return control <= length / 100;
    }

    public static async Task<string> ReadAsync(Stream content, CancellationToken ct)
    {
        using var memory = new MemoryStream();
        await content.CopyToAsync(memory, ct);
        var bytes = memory.GetBuffer().AsSpan(0, (int)memory.Length);
        string text;
        if (IsUtf16(bytes))
        {
            text = (bytes[0] == 0xFF ? Encoding.Unicode : Encoding.BigEndianUnicode).GetString(bytes[2..]);
        }
        else
        {
            bytes = bytes.StartsWith(Encoding.UTF8.Preamble) ? bytes[3..] : bytes;
            try
            {
                text = StrictUtf8.GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                text = CodePagesEncodingProvider.Instance.GetEncoding(1252)!.GetString(bytes);
            }
        }
        return text.Contains('\0') ? throw new DocumentUnreadableException("This file contains binary data and cannot be read as text.") : text.ReplaceLineEndings("\n");
    }

    private static bool IsUtf16(ReadOnlySpan<byte> bytes) => bytes.Length >= 2 && ((bytes[0] == 0xFF && bytes[1] == 0xFE) || (bytes[0] == 0xFE && bytes[1] == 0xFF));
}

internal sealed partial class PlainTextHandler : IDocumentFormatHandler
{
    public string Format => "TXT";
    public string ContentType => "text/plain";
    public IReadOnlyCollection<string> Extensions { get; } = [".txt"];

    public Task<bool> MatchesContentAsync(Stream content, CancellationToken cancellationToken = default) => TextDecoder.LooksLikeTextAsync(content, cancellationToken);

    public async Task<ExtractedDocument> ExtractAsync(Stream content, CancellationToken cancellationToken = default)
    {
        var text = await TextDecoder.ReadAsync(content, cancellationToken);
        return new ExtractedDocument(BlankLines().Split(text).Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => new ExtractedBlock(p.Trim())).ToList());
    }

    [GeneratedRegex(@"\n[ \t]*\n\s*")]
    private static partial Regex BlankLines();
}

internal sealed class MarkdownHandler : IDocumentFormatHandler
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().UsePipeTables().UseYamlFrontMatter().Build();

    public string Format => "Markdown";
    public string ContentType => "text/markdown";
    public IReadOnlyCollection<string> Extensions { get; } = [".md", ".markdown"];

    public Task<bool> MatchesContentAsync(Stream content, CancellationToken cancellationToken = default) => TextDecoder.LooksLikeTextAsync(content, cancellationToken);

    public async Task<ExtractedDocument> ExtractAsync(Stream content, CancellationToken cancellationToken = default)
    {
        var source = await TextDecoder.ReadAsync(content, cancellationToken);
        var blocks = new List<ExtractedBlock>();
        foreach (var block in Markdown.Parse(source, Pipeline))
        {
            switch (block)
            {
                case HeadingBlock heading:
                    blocks.Add(new ExtractedBlock(InlineText(heading.Inline), BlockKind.Heading) { HeadingLevel = heading.Level });
                    break;
                case Table table:
                    var rows = table.OfType<TableRow>().Select(r => r.OfType<TableCell>().Select(CellText).ToList()).ToList();
                    blocks.AddRange(TableRows.Describe(rows, hasHeader: table.OfType<TableRow>().FirstOrDefault()?.IsHeader == true));
                    break;
                case LinkReferenceDefinitionGroup or Markdig.Extensions.Yaml.YamlFrontMatterBlock:
                    break;
                default:
                    // Keep the original Markdown, so lists and code stay readable to the model.
                    blocks.Add(new ExtractedBlock(source.Substring(block.Span.Start, Math.Min(block.Span.Length, source.Length - block.Span.Start))));
                    break;
            }
        }
        return new ExtractedDocument(blocks.Where(b => !string.IsNullOrWhiteSpace(b.Text)).ToList());
    }

    private static string CellText(TableCell cell) => string.Join(" ", cell.Descendants<ParagraphBlock>().Select(p => InlineText(p.Inline)));

    private static string InlineText(ContainerInline? inline) => inline is null ? "" : string.Concat(inline.Descendants().Select(i => i switch
    {
        LiteralInline literal => literal.Content.ToString(),
        CodeInline code => code.Content,
        LineBreakInline => " ",
        _ => "",
    }));
}

/// <summary>Writes each table row together with its column headers, so a row still makes sense when separated from its table.</summary>
internal static class TableRows
{
    public static IEnumerable<ExtractedBlock> Describe(IReadOnlyList<List<string>> rows, bool hasHeader)
    {
        var header = hasHeader && rows.Count > 1 ? rows[0] : null;
        foreach (var row in rows.Skip(header is null ? 0 : 1))
        {
            var cells = row.Select((value, i) => header != null && i < header.Count && header[i].Length > 0 && value.Length > 0 ? $"{header[i]}: {value}" : value);
            var text = string.Join(" | ", cells.Where(c => c.Length > 0));
            if (text.Length > 0)
            {
                yield return new ExtractedBlock(text, BlockKind.TableRow);
            }
        }
    }
}
