using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Common;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;

namespace DocuMind.Infrastructure.Formats;

internal sealed partial class DocxHandler : IDocumentFormatHandler
{
    private const long MaxUncompressedBytes = 1024L * 1024 * 1024;
    private const int MaxEntries = 10_000;

    public string Format => "DOCX";
    public string ContentType => "application/vnd.openxmlformats-officedocument.wordprocessingml.document";
    public IReadOnlyCollection<string> Extensions { get; } = [".docx"];

    public Task<bool> MatchesContentAsync(Stream content, CancellationToken cancellationToken = default)
    {
        try
        {
            using var zip = new ZipArchive(content, ZipArchiveMode.Read, leaveOpen: true);
            // Also rejects archives that would expand to an unreasonable size.
            var valid = zip.Entries.Count <= MaxEntries && zip.Entries.Sum(e => e.Length) <= MaxUncompressedBytes
                && zip.GetEntry("[Content_Types].xml") != null && zip.Entries.Any(e => e.FullName.StartsWith("word/document", StringComparison.OrdinalIgnoreCase));
            return Task.FromResult(valid);
        }
        catch (InvalidDataException)
        {
            return Task.FromResult(false);
        }
    }

    public Task<ExtractedDocument> ExtractAsync(Stream content, CancellationToken cancellationToken = default)
    {
        try
        {
            using var word = WordprocessingDocument.Open(content, false, new OpenSettings { MaxCharactersInPart = 200_000_000 });
            var body = word.MainDocumentPart?.Document?.Body ?? throw new DocumentUnreadableException("This Word document has no content.");
            var styles = new Styles(word.MainDocumentPart.StyleDefinitionsPart?.Styles);
            var numbering = new SectionNumbering(word.MainDocumentPart.NumberingDefinitionsPart?.Numbering);
            var blocks = new List<ExtractedBlock>();
            foreach (var element in Flatten(body))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (element is Table table)
                {
                    var rows = table.Elements<TableRow>().Select(r => r.Elements<TableCell>().Select(c => string.Join(" ", c.Descendants<Paragraph>().Select(ParagraphText)).Trim()).ToList()).ToList();
                    blocks.AddRange(TableRows.Describe(rows, hasHeader: true));
                }
                else if (element is Paragraph paragraph)
                {
                    var number = numbering.Next(styles.NumberingOf(paragraph)); // every numbered paragraph advances the count
                    var text = ParagraphText(paragraph).Trim();
                    if (text.Length == 0)
                    {
                        continue;
                    }
                    var level = styles.HeadingLevelOf(paragraph);
                    blocks.Add(level is null
                        ? new ExtractedBlock(text)
                        : new ExtractedBlock(text, BlockKind.Heading) { HeadingLevel = level.Value, SectionNumber = number });
                }
            }
            return Task.FromResult(new ExtractedDocument(blocks));
        }
        catch (Exception ex) when (ex is OpenXmlPackageException or InvalidDataException or System.Xml.XmlException or FormatException or IOException)
        {
            throw new DocumentUnreadableException("This Word document is damaged and could not be opened.", ex);
        }
    }

    private static IEnumerable<OpenXmlElement> Flatten(OpenXmlElement parent)
    {
        foreach (var child in parent.ChildElements)
        {
            if (child is Paragraph or Table)
            {
                yield return child;
            }
            else if (child is SdtBlock or SdtContentBlock or CustomXmlBlock)
            {
                foreach (var nested in Flatten(child))
                {
                    yield return nested;
                }
            }
        }
    }

    private static string ParagraphText(Paragraph paragraph)
    {
        var text = new StringBuilder();
        foreach (var item in paragraph.Descendants())
        {
            switch (item)
            {
                // Fallback content repeats a drawing's text for old versions of Word.
                case DocumentFormat.OpenXml.Wordprocessing.Text t when !t.Ancestors<AlternateContentFallback>().Any():
                    text.Append(t.Text);
                    break;
                case TabChar:
                    text.Append(' ');
                    break;
                case Break or CarriageReturn:
                    text.Append('\n');
                    break;
                case NoBreakHyphen:
                    text.Append('-');
                    break;
            }
        }
        return text.ToString();
    }

    private sealed partial class Styles(DocumentFormat.OpenXml.Wordprocessing.Styles? styles)
    {
        private readonly Dictionary<string, Style> _byId = styles?.Elements<Style>().Where(s => s.StyleId?.Value != null).GroupBy(s => s.StyleId!.Value!).ToDictionary(g => g.Key, g => g.First()) ?? [];

        public int? HeadingLevelOf(Paragraph paragraph)
        {
            // Outline level 9 means body text.
            if (paragraph.ParagraphProperties?.OutlineLevel?.Val?.Value is { } direct)
            {
                return direct < 9 ? direct + 1 : null;
            }
            foreach (var style in Chain(paragraph))
            {
                if (style.StyleParagraphProperties?.OutlineLevel?.Val?.Value is { } level)
                {
                    return level < 9 ? level + 1 : null;
                }
                if (HeadingName().Match(style.StyleName?.Val?.Value ?? "") is { Success: true } match)
                {
                    return int.Parse(match.Groups[1].Value);
                }
                if (string.Equals(style.StyleName?.Val?.Value, "title", StringComparison.OrdinalIgnoreCase))
                {
                    return 1;
                }
            }
            return HeadingName().Match(paragraph.ParagraphProperties?.ParagraphStyleId?.Val?.Value ?? "") is { Success: true } id ? int.Parse(id.Groups[1].Value) : null;
        }

        public (int NumId, int Level)? NumberingOf(Paragraph paragraph)
        {
            var direct = paragraph.ParagraphProperties?.NumberingProperties;
            var id = direct?.NumberingId?.Val?.Value;
            var level = direct?.NumberingLevelReference?.Val?.Value;
            foreach (var style in Chain(paragraph))
            {
                var inherited = style.StyleParagraphProperties?.NumberingProperties;
                id ??= inherited?.NumberingId?.Val?.Value;
                level ??= inherited?.NumberingLevelReference?.Val?.Value;
            }
            return id is null or 0 ? null : (id.Value, level ?? 0);
        }

        private IEnumerable<Style> Chain(Paragraph paragraph)
        {
            var id = paragraph.ParagraphProperties?.ParagraphStyleId?.Val?.Value;
            for (var depth = 0; id != null && depth < 20 && _byId.TryGetValue(id, out var style); depth++)
            {
                yield return style;
                id = style.BasedOn?.Val?.Value;
            }
        }

        [GeneratedRegex(@"^heading\s*([1-9])$", RegexOptions.IgnoreCase)]
        private static partial Regex HeadingName();
    }

    /// <summary>
    /// Reproduces Word's automatic decimal numbering, which is not part of the text. Returns null whenever the result is not
    /// certain: a missing section number is better than a wrong one.
    /// </summary>
    private sealed partial class SectionNumbering(Numbering? numbering)
    {
        private readonly Dictionary<int, int?[]> _counters = [];

        public string? Next((int NumId, int Level)? reference)
        {
            if (reference is not var (numId, level) || level is < 0 or > 8
                || numbering?.Elements<NumberingInstance>().FirstOrDefault(n => n.NumberID?.Value == numId) is not { } instance
                || instance.AbstractNumId?.Val?.Value is not { } abstractId
                || numbering.Elements<AbstractNum>().FirstOrDefault(a => a.AbstractNumberId?.Value == abstractId) is not { } definition)
            {
                return null;
            }
            var levels = definition.Elements<Level>().Where(l => l.LevelIndex?.Value != null).GroupBy(l => l.LevelIndex!.Value).ToDictionary(g => g.Key, g => g.First());
            if (!levels.TryGetValue(level, out var current))
            {
                return null;
            }
            if (!_counters.TryGetValue(abstractId, out var counters))
            {
                _counters[abstractId] = counters = new int?[9];
            }
            counters[level] = counters[level] + 1 ?? current.StartNumberingValue?.Val?.Value ?? 1;
            Array.Clear(counters, level + 1, 8 - level);

            if (instance.Elements<LevelOverride>().Any() || current.LevelText?.Val?.Value is not { } pattern)
            {
                return null;
            }
            var certain = true;
            var text = Placeholder().Replace(pattern, match =>
            {
                var index = match.Value[1] - '1';
                certain &= counters[index] != null && levels.TryGetValue(index, out var used) && (used.NumberingFormat?.Val?.Value ?? NumberFormatValues.Decimal) == NumberFormatValues.Decimal;
                return counters[index]?.ToString() ?? "";
            }).Trim().TrimEnd('.', ')');
            return certain && DecimalNumber().IsMatch(text) ? text : null;
        }

        [GeneratedRegex("%[1-9]")]
        private static partial Regex Placeholder();

        [GeneratedRegex(@"^\d+(\.\d+)*$")]
        private static partial Regex DecimalNumber();
    }
}
