namespace DocuMind.Application.Abstractions;

public enum BlockKind
{
    Paragraph,
    Heading,

    /// <summary>One self-describing table row: "Header: value | Header: value".</summary>
    TableRow,
}

/// <summary>A unit of extracted text with its position in the source.</summary>
public sealed record ExtractedBlock(string Text, BlockKind Kind = BlockKind.Paragraph)
{
    public int? Page { get; init; }

    /// <summary>1 is the top level. Only meaningful for headings.</summary>
    public int HeadingLevel { get; init; } = 1;

    /// <summary>A section number displayed by the source application but absent from the text (Word automatic numbering).</summary>
    public string? SectionNumber { get; init; }
    public string? Worksheet { get; init; }
}

public sealed record ExtractedDocument(IReadOnlyList<ExtractedBlock> Blocks, int? PageCount = null, string? Warning = null);

/// <summary>Everything the application needs to know about one file format. Add a format by registering another handler.</summary>
public interface IDocumentFormatHandler
{
    string Format { get; }
    string ContentType { get; }
    IReadOnlyCollection<string> Extensions { get; }

    /// <summary>Checks the actual bytes, not the name.</summary>
    Task<bool> MatchesContentAsync(Stream content, CancellationToken cancellationToken = default);

    /// <exception cref="Common.DocumentUnreadableException">The content is corrupt, encrypted or has no text.</exception>
    Task<ExtractedDocument> ExtractAsync(Stream content, CancellationToken cancellationToken = default);
}

/// <summary>
/// Extension point for OCR. No implementation ships in this version; when one is registered, the PDF handler uses it for pages
/// without a text layer.
/// </summary>
public interface IOcrEngine
{
    Task<string?> RecognizePdfPageAsync(Stream pdf, int pageNumber, CancellationToken cancellationToken = default);
}
