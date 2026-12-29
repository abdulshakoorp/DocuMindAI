namespace DocuMind.Domain;

/// <summary>An isolated retrieval boundary.</summary>
public class KnowledgeBase : OwnedEntity
{
    public required string Name { get; set; }
    public string? Description { get; set; }
    public ICollection<Document> Documents { get; } = [];
}

public class Document : OwnedEntity
{
    public Guid KnowledgeBaseId { get; set; }
    public KnowledgeBase? KnowledgeBase { get; set; }

    /// <summary>Display name only; never used to build a file system path.</summary>
    public required string Name { get; set; }
    public required string Format { get; set; }
    public required string ContentType { get; set; }

    /// <summary>State of the most recent processing request. An older index can still be active while this is Processing or Failed.</summary>
    public DocumentStatus Status { get; set; }
    public string? StatusMessage { get; set; }

    public int CurrentVersionNumber { get; set; } = 1;
    public string ContentHash { get; set; } = "";
    public long SizeBytes { get; set; }

    /// <summary>The processing run whose chunks are searchable. Null until the document is first indexed.</summary>
    public Guid? ActiveIndexRunId { get; set; }
    public int ChunkCount { get; set; }
    public int? PageCount { get; set; }
    public string? EmbeddingModel { get; set; }
    public DateTime? IndexedAtUtc { get; set; }

    /// <summary>The cloud storage service the current version was imported from, "link" for a web address, or null if it was uploaded.</summary>
    public string? SourceProvider { get; set; }
    public string? SourceFileId { get; set; }

    /// <summary>The state of the cloud file at the time of the import, used to tell whether it has changed since.</summary>
    public string? SourceRevision { get; set; }

    public ICollection<DocumentVersion> Versions { get; } = [];
}

public class DocumentVersion : OwnedEntity
{
    public Guid DocumentId { get; set; }
    public Document? Document { get; set; }
    public int VersionNumber { get; set; }
    public required string OriginalFileName { get; set; }
    public required string Format { get; set; }
    public required string ContentType { get; set; }

    /// <summary>Opaque key understood by the file storage adapter.</summary>
    public required string StorageKey { get; set; }
    public required string ContentHash { get; set; }
    public long SizeBytes { get; set; }
}

public class DocumentChunk : OwnedEntity
{
    public Guid DocumentId { get; set; }
    public Document? Document { get; set; }
    public Guid KnowledgeBaseId { get; set; }

    /// <summary>The processing run that produced this chunk. Searchable only while it equals <see cref="Document.ActiveIndexRunId"/>.</summary>
    public Guid IndexRunId { get; set; }
    public int VersionNumber { get; set; }
    public int Order { get; set; }
    public required string Content { get; set; }
    public int TokenCount { get; set; }

    public int? PageStart { get; set; }
    public int? PageEnd { get; set; }

    /// <summary>Section number exactly as it appears in the source (for example "5.3"). Never synthesised.</summary>
    public string? Section { get; set; }

    /// <summary>Heading path, for example "Payroll &gt; Overtime".</summary>
    public string? Heading { get; set; }
    public string? Worksheet { get; set; }
}

/// <summary>The persistent processing queue.</summary>
public class DocumentProcessingJob : OwnedEntity
{
    public Guid DocumentId { get; set; }
    public Document? Document { get; set; }
    public int VersionNumber { get; set; }
    public JobStatus Status { get; set; }
    public string? Stage { get; set; }
    public int ProgressPercent { get; set; }
    public int ChunksProcessed { get; set; }
    public int ChunksTotal { get; set; }
    public int Attempt { get; set; }
    public int MaxAttempts { get; set; } = 4;
    public DateTime NextAttemptAtUtc { get; set; }
    public string? LeaseOwner { get; set; }
    public DateTime? LeaseExpiresAtUtc { get; set; }
    public bool CancelRequested { get; set; }
    public string? Error { get; set; }
    public string? CorrelationId { get; set; }
    public DateTime? StartedAtUtc { get; set; }
    public DateTime? FinishedAtUtc { get; set; }
}
