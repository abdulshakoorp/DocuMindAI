using System.Text;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Common;
using DocuMind.Infrastructure.Formats;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace DocuMind.TestSupport;

/// <summary>Builds small PDF and Word files in memory, so that no binary fixtures are kept in the repository.</summary>
public static class SampleFiles
{
    public static byte[] Pdf(params string[][] pages)
    {
        var builder = new PdfDocumentBuilder();
        var regular = builder.AddStandard14Font(Standard14Font.Helvetica);
        var bold = builder.AddStandard14Font(Standard14Font.HelveticaBold);
        foreach (var lines in pages)
        {
            var page = builder.AddPage(UglyToad.PdfPig.Content.PageSize.A4);
            var y = 780.0;
            foreach (var line in lines)
            {
                // A leading "#" marks a heading.
                var heading = line.StartsWith('#');
                y -= heading ? 40 : 18;
                page.AddText(line.TrimStart('#', ' '), heading ? 20 : 11, new PdfPoint(60, y), heading ? bold : regular);
            }
        }
        return builder.Build();
    }

    public static byte[] Docx(Action<Body> write, bool numberedHeadings = false)
    {
        using var stream = new MemoryStream();
        using (var document = WordprocessingDocument.Create(stream, WordprocessingDocumentType.Document))
        {
            var main = document.AddMainDocumentPart();
            main.Document = new Document(new Body());
            var styles = main.AddNewPart<StyleDefinitionsPart>();
            styles.Styles = new Styles(Enumerable.Range(1, 2).Select(level => new Style(
                new StyleName { Val = $"heading {level}" },
                new StyleParagraphProperties(numberedHeadings
                    ? new NumberingProperties(new NumberingLevelReference { Val = level - 1 }, new NumberingId { Val = 1 })
                    : new OutlineLevel { Val = level - 1 }))
            { Type = StyleValues.Paragraph, StyleId = $"Heading{level}" }));
            if (numberedHeadings)
            {
                var numbering = main.AddNewPart<NumberingDefinitionsPart>();
                numbering.Numbering = new Numbering(
                    new AbstractNum(
                        new Level(new StartNumberingValue { Val = 1 }, new NumberingFormat { Val = NumberFormatValues.Decimal }, new LevelText { Val = "%1" }) { LevelIndex = 0 },
                        new Level(new StartNumberingValue { Val = 1 }, new NumberingFormat { Val = NumberFormatValues.Decimal }, new LevelText { Val = "%1.%2" }) { LevelIndex = 1 })
                    { AbstractNumberId = 0 },
                    new NumberingInstance(new AbstractNumId { Val = 0 }) { NumberID = 1 });
            }
            write(main.Document.Body!);
        }
        return stream.ToArray();
    }

    public static Paragraph Heading(string text, int level) =>
        new(new ParagraphProperties(new ParagraphStyleId { Val = $"Heading{level}" }), new Run(new DocumentFormat.OpenXml.Wordprocessing.Text(text)));

    public static Paragraph Paragraph(string text) => new(new Run(new DocumentFormat.OpenXml.Wordprocessing.Text(text)));

    public static Table Table(params string[][] rows) =>
        new(rows.Select(r => new TableRow(r.Select(c => new TableCell(Paragraph(c))))));
}
