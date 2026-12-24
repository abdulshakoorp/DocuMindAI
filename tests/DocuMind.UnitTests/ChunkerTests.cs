using DocuMind.Application.Abstractions;
using DocuMind.Application.Ai;
using DocuMind.Application.Ingestion;

namespace DocuMind.UnitTests;

public class ChunkerTests
{
    private static readonly TokenCounter Tokens = new();
    private readonly Chunker _chunker = new(Tokens);

    private static ExtractedBlock Heading(string text, int level = 1) => new(text, BlockKind.Heading) { HeadingLevel = level };

    [Fact]
    public void Chunks_never_exceed_the_token_limit()
    {
        var blocks = Enumerable.Range(1, 200).Select(i => new ExtractedBlock($"Paragraph {i}. " + string.Join(" ", Enumerable.Repeat("The quick brown fox jumps over the lazy dog.", i % 9 + 1)))).ToList();

        var chunks = _chunker.Chunk(new ExtractedDocument(blocks), maxTokens: 120, overlapTokens: 20);

        Assert.True(chunks.Count > 10);
        Assert.All(chunks, c => Assert.InRange(c.TokenCount, 1, 120));
        Assert.Equal(Enumerable.Range(0, chunks.Count), chunks.Select(c => c.Order));
    }

    [Fact]
    public void No_text_is_lost()
    {
        var blocks = Enumerable.Range(1, 300).Select(i => new ExtractedBlock($"Fact number {i} is unique-{i}.")).ToList();

        var all = string.Join("\n", _chunker.Chunk(new ExtractedDocument(blocks), 60, 10).Select(c => c.Content));

        Assert.All(Enumerable.Range(1, 300), i => Assert.Contains($"unique-{i}.", all));
    }

    [Fact]
    public void Consecutive_chunks_overlap()
    {
        var blocks = Enumerable.Range(1, 40).Select(i => new ExtractedBlock($"Sentence number {i} talks about topic {i}.")).ToList();

        var chunks = _chunker.Chunk(new ExtractedDocument(blocks), 60, 20);

        var first = chunks[0].Content.Split("\n\n");
        var second = chunks[1].Content.Split("\n\n");
        Assert.Contains(second[0], first);
        Assert.Contains(first[^1], second);
        Assert.DoesNotContain(second[^1], first);
    }

    [Fact]
    public void A_chunk_never_crosses_a_heading_and_keeps_its_section_reference()
    {
        var document = new ExtractedDocument(
        [
            Heading("5 Pay runs"),
            Heading("5.2 Approvals", 2),
            new ExtractedBlock("Each pay run is approved by the finance controller.") { Page = 3 },
            Heading("5.3 Pay codes", 2),
            new ExtractedBlock("OT15 is overtime at 1.5.") { Page = 4 },
        ]);

        var chunks = _chunker.Chunk(document, 500, 50);

        Assert.Equal(2, chunks.Count);
        Assert.Equal(("5.2", "5 Pay runs > 5.2 Approvals", 3), (chunks[0].Section, chunks[0].Heading, chunks[0].PageStart));
        Assert.Equal(("5.3", "5 Pay runs > 5.3 Pay codes", 4), (chunks[1].Section, chunks[1].Heading, chunks[1].PageStart));
        Assert.DoesNotContain("OT15", chunks[0].Content);
        Assert.StartsWith("5.3 Pay codes", chunks[1].Content);
    }

    [Fact]
    public void A_section_number_is_never_invented()
    {
        var chunks = _chunker.Chunk(new ExtractedDocument([Heading("Overtime rules in 2024"), new ExtractedBlock("Text.")]), 500, 0);

        Assert.Null(chunks[0].Section);
        Assert.Equal("Overtime rules in 2024", chunks[0].Heading);
    }

    [Fact]
    public void Automatic_word_numbering_is_used_as_the_section()
    {
        var heading = new ExtractedBlock("Pay codes", BlockKind.Heading) { HeadingLevel = 2, SectionNumber = "5.3" };

        var chunk = Assert.Single(_chunker.Chunk(new ExtractedDocument([heading, new ExtractedBlock("Text.")]), 500, 0));

        Assert.Equal("5.3", chunk.Section);
        Assert.StartsWith("5.3 Pay codes", chunk.Content);
    }

    [Fact]
    public void Table_rows_stay_whole_and_worksheets_are_kept_apart()
    {
        var rows = Enumerable.Range(1, 30).Select(i => new ExtractedBlock($"Code: C{i} | Description: Item {i} | Multiplier: {i}.5", BlockKind.TableRow) { Worksheet = i <= 15 ? "Rates" : "Archive" }).ToList();

        var chunks = _chunker.Chunk(new ExtractedDocument(rows), 80, 20);

        Assert.All(chunks, c => Assert.All(c.Content.Split('\n'), line => Assert.Matches(@"^Code: C\d+ \| Description: Item \d+ \| Multiplier: \d+\.5$", line)));
        Assert.All(chunks, c => Assert.NotNull(c.Worksheet));
        Assert.DoesNotContain(chunks, c => c.Worksheet == "Rates" && c.Content.Contains("C16 "));
    }

    [Fact]
    public void Page_range_covers_all_pages_in_the_chunk()
    {
        var blocks = new[] { new ExtractedBlock("End of page one.") { Page = 1 }, new ExtractedBlock("Start of page two.") { Page = 2 } };

        var chunk = Assert.Single(_chunker.Chunk(new ExtractedDocument(blocks), 500, 0));

        Assert.Equal((1, 2), (chunk.PageStart, chunk.PageEnd));
    }

    [Fact]
    public void Text_without_spaces_or_sentences_is_still_split()
    {
        var text = string.Concat(Enumerable.Repeat("数据处理", 800)) + new string('x', 5000) + string.Concat(Enumerable.Repeat("😀", 500));

        var chunks = _chunker.Chunk(new ExtractedDocument([new ExtractedBlock(text)]), 100, 10);

        Assert.All(chunks, c => Assert.InRange(c.TokenCount, 1, 100));
        Assert.All(chunks, c => Assert.DoesNotContain('\uFFFD', c.Content));
        Assert.All(chunks, c => Assert.False(char.IsLowSurrogate(c.Content[0]) || char.IsHighSurrogate(c.Content[^1])));
    }

    [Fact]
    public void Empty_and_whitespace_documents_produce_no_chunks()
    {
        Assert.Empty(_chunker.Chunk(new ExtractedDocument([new ExtractedBlock("  \n\t "), new ExtractedBlock("\0\u0001")]), 100, 10));
        Assert.Equal("Only a heading", Assert.Single(_chunker.Chunk(new ExtractedDocument([Heading("Only a heading")]), 100, 10)).Content);
    }

    [Fact]
    public void Normalization_fixes_ligatures_control_characters_and_spacing()
    {
        Assert.Equal("official file\n\nNext", Chunker.Normalize("o\uFB03cial \u0000\uFB01le  \r\n\r\n\r\n\r\n Next\u00AD"));
    }

    [Fact]
    public void A_large_document_is_chunked_quickly()
    {
        var blocks = Enumerable.Range(1, 20_000).Select(i => new ExtractedBlock($"Clause {i}: the supplier shall deliver item {i} within {i % 30 + 1} days of the order date.") { Page = i / 40 + 1 }).ToList();

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var chunks = _chunker.Chunk(new ExtractedDocument(blocks), 500, 75);

        Assert.True(chunks.Count > 500);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"Chunking took {watch.Elapsed}");
    }
}
