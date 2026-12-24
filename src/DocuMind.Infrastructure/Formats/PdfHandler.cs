using System.Text;
using System.Text.RegularExpressions;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Common;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.DocumentLayoutAnalysis.PageSegmenter;
using UglyToad.PdfPig.DocumentLayoutAnalysis.ReadingOrderDetector;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using UglyToad.PdfPig.DocumentLayoutAnalysis.WordExtractor;
using UglyToad.PdfPig.Exceptions;

namespace DocuMind.Infrastructure.Formats;

internal sealed partial class PdfHandler(IEnumerable<IOcrEngine> ocrEngines) : IDocumentFormatHandler
{
    private const double HeadingSizeRatio = 1.15;
    private readonly IOcrEngine? _ocr = ocrEngines.FirstOrDefault();

    private sealed record Line(string Text, double Size, bool Bold);

    private sealed record Region(int Page, IReadOnlyList<Line> Lines);

    public string Format => "PDF";
    public string ContentType => "application/pdf";
    public IReadOnlyCollection<string> Extensions { get; } = [".pdf"];

    public async Task<bool> MatchesContentAsync(Stream content, CancellationToken cancellationToken = default)
    {
        // The specification allows other bytes before the header, within the first kilobyte.
        var buffer = new byte[1024];
        var length = await content.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken);
        return buffer.AsSpan(0, length).IndexOf("%PDF-"u8) >= 0;
    }

    public async Task<ExtractedDocument> ExtractAsync(Stream content, CancellationToken cancellationToken = default)
    {
        PdfDocument pdf;
        try
        {
            pdf = PdfDocument.Open(content, new ParsingOptions { UseLenientParsing = true });
        }
        catch (PdfDocumentEncryptedException ex)
        {
            throw new DocumentUnreadableException("This PDF is password-protected. Remove the password and upload it again.", ex);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new DocumentUnreadableException("This PDF is damaged and could not be opened.", ex);
        }

        using (pdf)
        {
            var regions = new List<Region>();
            var unreadable = 0;
            for (var number = 1; number <= pdf.NumberOfPages; number++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var found = ReadPage(pdf, number);
                if (found.Count == 0 && _ocr != null)
                {
                    content.Position = 0;
                    if (await _ocr.RecognizePdfPageAsync(content, number, cancellationToken) is { Length: > 0 } text)
                    {
                        found = [new Region(number, [new Line(text, 0, false)])];
                    }
                }
                unreadable += found.Count == 0 ? 1 : 0;
                regions.AddRange(found);
            }
            if (regions.Count == 0)
            {
                throw new DocumentUnreadableException("This PDF contains no readable text. It is probably a scan; text recognition (OCR) is not available.");
            }
            var warning = unreadable == 0 ? null : $"{unreadable} of {pdf.NumberOfPages} pages contain no readable text and are not searchable.";
            return new ExtractedDocument(ToBlocks(regions), pdf.NumberOfPages, warning);
        }
    }

    private static List<Region> ReadPage(PdfDocument pdf, int number)
    {
        Page page;
        try
        {
            page = pdf.GetPage(number);
            if (page.Letters.Count == 0)
            {
                return [];
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return []; // One damaged page must not lose the rest of the document. It is counted in the warning.
        }
        try
        {
            var words = page.GetWords(NearestNeighbourWordExtractor.Instance).ToList();
            var ordered = UnsupervisedReadingOrderDetector.Instance.Get(DocstrumBoundingBoxes.Instance.GetBlocks(words));
            return ordered.OrderBy(b => b.ReadingOrder)
                .Select(b => new Region(number, b.TextLines.Select(ToLine).Where(l => l.Text.Length > 0).ToList()))
                .Where(r => r.Lines.Count > 0).ToList();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Layout analysis can fail on unusual geometry. The plain content order is still useful.
            var text = ContentOrderTextExtractor.GetText(page).Trim();
            return text.Length == 0 ? [] : [new Region(number, [new Line(text, 0, false)])];
        }
    }

    private static Line ToLine(UglyToad.PdfPig.DocumentLayoutAnalysis.TextLine line)
    {
        var letters = line.Words.SelectMany(w => w.Letters).ToList();
        return new Line(
            line.Text.Trim(),
            letters.Count == 0 ? 0 : Math.Round(letters.Average(l => l.PointSize), 1),
            letters.Count > 0 && letters.All(l => l.FontName?.Contains("bold", StringComparison.OrdinalIgnoreCase) == true));
    }

    /// <summary>PDFs carry no structure, so headings are recognised by a larger font, or bold type with a section number.</summary>
    private static List<ExtractedBlock> ToBlocks(List<Region> regions)
    {
        var lines = regions.SelectMany(r => r.Lines).Where(l => l.Size > 0).ToList();
        var bodySize = lines.Count == 0 ? 0 : lines.GroupBy(l => l.Size).MaxBy(g => g.Sum(l => l.Text.Length))!.Key;
        bool IsHeading(Line l) => l.Size > 0 && l.Text.Length <= 150 && l.Text.Any(char.IsLetter)
            && (l.Size >= bodySize * HeadingSizeRatio || (l.Bold && NumberedHeading().IsMatch(l.Text)));

        // The largest heading size becomes level 1, the next level 2, and so on.
        var sizes = lines.Where(IsHeading).Select(l => Math.Round(l.Size)).Distinct().OrderDescending().ToList();

        var blocks = new List<ExtractedBlock>();
        foreach (var region in regions)
        {
            for (var i = 0; i < region.Lines.Count;)
            {
                var first = region.Lines[i];
                var heading = IsHeading(first);
                var run = region.Lines.Skip(i).TakeWhile(l => IsHeading(l) == heading && (!heading || Math.Abs(l.Size - first.Size) < 0.5)).ToList();
                i += run.Count;
                var text = JoinLines(run);

                // Several large lines in a row are display text, not a heading.
                var isHeading = heading && text.Length <= 200;
                blocks.Add(new ExtractedBlock(text, isHeading ? BlockKind.Heading : BlockKind.Paragraph)
                {
                    Page = region.Page,
                    HeadingLevel = isHeading ? sizes.IndexOf(Math.Round(first.Size)) + 1 : 1,
                });
            }
        }
        return blocks;
    }

    private static string JoinLines(IEnumerable<Line> lines)
    {
        var text = new StringBuilder();
        foreach (var line in lines)
        {
            if (text.Length > 1 && text[^1] == '-' && char.IsLetter(text[^2]) && char.IsLower(line.Text[0]))
            {
                text.Length--; // rejoin a word hyphenated at the line end
            }
            else if (text.Length > 0)
            {
                text.Append(' ');
            }
            text.Append(line.Text);
        }
        return text.ToString();
    }

    [GeneratedRegex(@"^\d{1,3}(\.\d{1,3})*\.?\s+\p{L}")]
    private static partial Regex NumberedHeading();
}
