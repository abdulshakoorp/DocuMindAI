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

using DocuMind.TestSupport;

namespace DocuMind.UnitTests;

public class FormatHandlerTests
{
    private static Stream Bytes(byte[] bytes) => new MemoryStream(bytes);
    private static Stream Utf8(string text) => Bytes(Encoding.UTF8.GetBytes(text));

    [Fact]
    public async Task Pdf_text_keeps_its_page_numbers_and_headings()
    {
        var pdf = SampleFiles.Pdf(
            ["# 2 Overtime", "Overtime is paid at 1.5 times the normal hourly rate.", "It must be approved by the line manager."],
            ["# 3 Public holidays", "Work on a public holiday is paid at 2.5 times the normal rate."]);
        var handler = new PdfHandler([]);

        Assert.True(await handler.MatchesContentAsync(Bytes(pdf)));
        var document = await handler.ExtractAsync(Bytes(pdf));

        Assert.Equal(2, document.PageCount);
        Assert.Null(document.Warning);
        Assert.Contains(document.Blocks, b => b is { Kind: BlockKind.Heading, Page: 1 } && b.Text == "2 Overtime");
        Assert.Contains(document.Blocks, b => b is { Kind: BlockKind.Paragraph, Page: 1 } && b.Text.Contains("1.5 times"));
        Assert.Contains(document.Blocks, b => b is { Kind: BlockKind.Paragraph, Page: 2 } && b.Text.Contains("2.5 times"));
    }

    [Fact]
    public async Task A_pdf_without_text_is_reported_as_unreadable_not_as_completed()
    {
        var handler = new PdfHandler([]);

        var error = await Assert.ThrowsAsync<DocumentUnreadableException>(() => handler.ExtractAsync(Bytes(SampleFiles.Pdf([], []))));

        Assert.Contains("no readable text", error.Message);
    }

    [Fact]
    public async Task Pages_without_text_produce_a_warning()
    {
        var handler = new PdfHandler([]);

        var document = await handler.ExtractAsync(Bytes(SampleFiles.Pdf(["Some text on page one."], [])));

        Assert.Equal("1 of 2 pages contain no readable text and are not searchable.", document.Warning);
    }

    [Fact]
    public async Task A_page_without_text_is_sent_to_the_ocr_engine_when_one_is_registered()
    {
        var handler = new PdfHandler([new FakeOcr()]);

        var document = await handler.ExtractAsync(Bytes(SampleFiles.Pdf(Array.Empty<string>())));

        Assert.Equal("Recognised text of page 1", Assert.Single(document.Blocks).Text);
    }

    private sealed class FakeOcr : IOcrEngine
    {
        public Task<string?> RecognizePdfPageAsync(Stream pdf, int pageNumber, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>($"Recognised text of page {pageNumber}");
    }

    [Fact]
    public async Task A_corrupt_pdf_is_reported_as_damaged()
    {
        var pdf = SampleFiles.Pdf(["Text"]);
        var truncated = pdf.AsSpan(0, pdf.Length / 3).ToArray();
        Array.Fill(truncated, (byte)'x', 20, truncated.Length - 20);
        var handler = new PdfHandler([]);

        Assert.True(await handler.MatchesContentAsync(Bytes(truncated)));
        await Assert.ThrowsAsync<DocumentUnreadableException>(() => handler.ExtractAsync(Bytes(truncated)));
    }

    [Fact]
    public async Task Content_is_checked_not_the_file_name()
    {
        var executable = new byte[] { 0x4D, 0x5A, 0x90, 0x00, 0x03, 0x00, 0x00, 0x00, 0x04, 0x00, 0x00, 0x00, 0xFF, 0xFF };
        var pdf = SampleFiles.Pdf(["Text"]);
        var docx = SampleFiles.Docx(body => body.Append(SampleFiles.Paragraph("Text")));
        var zipThatIsNotWord = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(zipThatIsNotWord, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            zip.CreateEntry("readme.txt");
        }

        Assert.False(await new PdfHandler([]).MatchesContentAsync(Bytes(executable)));
        Assert.False(await new PdfHandler([]).MatchesContentAsync(Utf8("just text")));
        Assert.False(await new DocxHandler().MatchesContentAsync(Bytes(pdf)));
        Assert.False(await new DocxHandler().MatchesContentAsync(Bytes(zipThatIsNotWord.ToArray())));
        Assert.False(await new PlainTextHandler().MatchesContentAsync(Bytes(executable)));
        Assert.False(await new PlainTextHandler().MatchesContentAsync(Bytes(pdf)));
        Assert.False(await new MarkdownHandler().MatchesContentAsync(Bytes(docx)));
        Assert.True(await new DocxHandler().MatchesContentAsync(Bytes(docx)));
        Assert.True(await new PlainTextHandler().MatchesContentAsync(Utf8("Plain text, naïve café ✓")));
    }

    [Fact]
    public async Task Docx_headings_tables_and_automatic_numbering_are_extracted()
    {
        var docx = SampleFiles.Docx(body => body.Append(
            SampleFiles.Heading("Introduction", 1),
            SampleFiles.Paragraph("This guide explains payroll."),
            SampleFiles.Heading("Pay runs", 1),
            SampleFiles.Heading("Schedule", 2),
            SampleFiles.Paragraph("Salaries are paid on the 25th."),
            SampleFiles.Heading("Pay codes", 2),
            SampleFiles.Table(["Code", "Multiplier"], ["OT15", "1.5"], ["PH25", "2.5"])), numberedHeadings: true);

        var document = await new DocxHandler().ExtractAsync(Bytes(docx));

        var headings = document.Blocks.Where(b => b.Kind == BlockKind.Heading).Select(b => (b.SectionNumber, b.Text, b.HeadingLevel)).ToList();
        Assert.Equal([("1", "Introduction", 1), ("2", "Pay runs", 1), ("2.1", "Schedule", 2), ("2.2", "Pay codes", 2)], headings);
        Assert.Equal(["Code: OT15 | Multiplier: 1.5", "Code: PH25 | Multiplier: 2.5"], document.Blocks.Where(b => b.Kind == BlockKind.TableRow).Select(b => b.Text));
        Assert.Contains(document.Blocks, b => b.Text == "Salaries are paid on the 25th.");
    }

    [Fact]
    public async Task Docx_headings_without_numbering_have_no_section_number()
    {
        var docx = SampleFiles.Docx(body => body.Append(SampleFiles.Heading("Overview", 1), SampleFiles.Paragraph("Text.")));

        var heading = (await new DocxHandler().ExtractAsync(Bytes(docx))).Blocks[0];

        Assert.Equal((BlockKind.Heading, null), (heading.Kind, heading.SectionNumber));
    }

    [Fact]
    public async Task A_corrupt_docx_is_reported_as_damaged()
    {
        var docx = SampleFiles.Docx(body => body.Append(SampleFiles.Paragraph("Text")));

        await Assert.ThrowsAsync<DocumentUnreadableException>(() => new DocxHandler().ExtractAsync(Bytes(docx.AsSpan(0, docx.Length / 2).ToArray())));
    }

    [Fact]
    public async Task Markdown_structure_is_preserved()
    {
        const string markdown = "---\ntitle: x\n---\n# Guide\n\nIntro *text*.\n\n## 5.3 Pay codes\n\n| Code | Rate |\n|---|---|\n| OT15 | 1.5 |\n\n- item one\n- item two\n";

        var blocks = (await new MarkdownHandler().ExtractAsync(Utf8(markdown))).Blocks;

        Assert.Equal(("Guide", 1), (blocks[0].Text, blocks[0].HeadingLevel));
        Assert.Contains(blocks, b => b is { Kind: BlockKind.Heading, HeadingLevel: 2, Text: "5.3 Pay codes" });
        Assert.Contains(blocks, b => b is { Kind: BlockKind.TableRow, Text: "Code: OT15 | Rate: 1.5" });
        Assert.Contains(blocks, b => b.Text.Contains("- item one"));
        Assert.DoesNotContain(blocks, b => b.Text.Contains("title: x"));
    }

    [Theory]
    [InlineData("utf-8"), InlineData("utf-16"), InlineData("utf-16BE"), InlineData("windows-1252")]
    public async Task Text_files_are_decoded_in_common_encodings(string encodingName)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var encoding = Encoding.GetEncoding(encodingName);
        var bytes = encoding.GetPreamble().Concat(encoding.GetBytes("Café résumé.\r\n\r\nSecond paragraph.")).ToArray();

        Assert.True(await new PlainTextHandler().MatchesContentAsync(Bytes(bytes)));
        var blocks = (await new PlainTextHandler().ExtractAsync(Bytes(bytes))).Blocks;

        Assert.Equal(["Café résumé.", "Second paragraph."], blocks.Select(b => b.Text));
    }
}
