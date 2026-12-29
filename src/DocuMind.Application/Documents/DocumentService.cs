using System.Diagnostics;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Common;
using DocuMind.Application.Ingestion;
using DocuMind.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DocuMind.Application.Documents;

public sealed record DocumentView(
    Guid Id, Guid KnowledgeBaseId, string Name, string Format, string ContentType, long SizeBytes, DateTime UploadedAtUtc,
    DocumentStatus Status, string? StatusMessage, int ChunkCount, int VersionNumber, int? PageCount, string? EmbeddingModel,
    bool IsSearchable, string? Stage, int ProgressPercent)
{
    public bool IsBusy => Status is DocumentStatus.Uploaded or DocumentStatus.Queued or DocumentStatus.Processing;
}

public sealed record VersionView(int VersionNumber, string FileName, long SizeBytes, DateTime UploadedAtUtc);

public sealed record ChunkView(Guid Id, int Order, string Content, int? PageStart, int? PageEnd, string? Section, string? Heading, string? Worksheet);

public sealed record DocumentContent(Stream Stream, string FileName, string ContentType, string Format);

/// <summary>The cloud file or web address a document was imported from.</summary>
public sealed record DocumentSource(string Provider, string FileId, string? Revision);

public sealed class DocumentService(
    IAppDbContextFactory contexts,
    IFileStorage files,
    IVectorStore vectors,
    IEnumerable<IDocumentFormatHandler> formats,
    JobQueue queue,
    JobSignal signal,
    IAuditLog audit,
    IOptions<UploadOptions> uploadOptions,
    TimeProvider time,
    ILogger<DocumentService> logger)
{
    public IReadOnlyList<string> SupportedExtensions { get; } = formats.SelectMany(f => f.Extensions).Order().ToList();

    /// <summary>Validates and stores a file, then queues it. Text extraction happens later, in the background.</summary>
    /// <param name="replaceDocumentId">Adds a new version to this document instead of creating one.</param>
    /// <param name="source">Where the file came from, or null for a file from the user's computer.</param>
    public async Task<DocumentView> UploadAsync(Guid ownerId, Guid knowledgeBaseId, string? fileName, Stream content, Guid? replaceDocumentId = null,
        DocumentSource? source = null, CancellationToken ct = default)
    {
        var name = Text.SafeFileName(fileName);
        var extension = Path.GetExtension(name).ToLowerInvariant();
        var handler = formats.FirstOrDefault(f => f.Extensions.Contains(extension))
            ?? throw new ValidationException($"\"{name}\" is not a supported type. Use {string.Join(", ", SupportedExtensions)}.");

        // Check access before accepting the bytes.
        await using (var db = await contexts.CreateAsync(ct))
        {
            await FindTargetAsync(db, ownerId, knowledgeBaseId, replaceDocumentId, ct);
        }

        await using var staged = await files.StageAsync(content, uploadOptions.Value.MaxFileSizeBytes, ct);
        if (staged.SizeBytes == 0)
        {
            throw new ValidationException($"\"{name}\" is empty.");
        }
        await using (var stream = staged.OpenRead())
        {
            if (!await handler.MatchesContentAsync(stream, ct))
            {
                throw new ValidationException($"The content of \"{name}\" is not a valid {handler.Format} file.");
            }
        }
        return await StoreAsync(ownerId, knowledgeBaseId, replaceDocumentId, name, handler, staged, source, ct);
    }

    private async Task<DocumentView> StoreAsync(Guid ownerId, Guid knowledgeBaseId, Guid? replaceDocumentId, string name,
        IDocumentFormatHandler handler, IStagedFile staged, DocumentSource? source, CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // Changes nothing, but locks the row, so that simultaneous uploads to one knowledge base wait for each other's duplicate check.
        await db.KnowledgeBases.Where(k => k.Id == knowledgeBaseId && k.OwnerId == ownerId)
            .ExecuteUpdateAsync(s => s.SetProperty(k => k.UpdatedAtUtc, k => k.UpdatedAtUtc), ct);
        var document = await FindTargetAsync(db, ownerId, knowledgeBaseId, replaceDocumentId, ct);

        var duplicate = await db.Documents
            .Where(d => d.OwnerId == ownerId && d.KnowledgeBaseId == knowledgeBaseId && d.ContentHash == staged.Sha256 && d.Status != DocumentStatus.Deleting)
            .Select(d => d.Name).FirstOrDefaultAsync(ct);
        if (duplicate != null)
        {
            throw new ConflictException($"\"{name}\" is identical to \"{duplicate}\", which is already in this knowledge base.");
        }

        if (document is null)
        {
            document = new Document { OwnerId = ownerId, KnowledgeBaseId = knowledgeBaseId, Name = name, Format = handler.Format, ContentType = handler.ContentType };
            db.Documents.Add(document);
        }
        else
        {
            document.CurrentVersionNumber++;
            document.Name = name;
            document.Format = handler.Format;
            document.ContentType = handler.ContentType;
        }
        document.ContentHash = staged.Sha256;
        document.SizeBytes = staged.SizeBytes;
        document.Status = DocumentStatus.Uploaded;
        // Describes the current version, so replacing an imported file with one from the computer ends the link to the cloud.
        document.SourceProvider = source?.Provider;
        document.SourceFileId = source?.FileId;
        document.SourceRevision = source?.Revision;

        var storageKey = await staged.CommitAsync(ownerId, document.Id, document.CurrentVersionNumber, ct);
        try
        {
            db.DocumentVersions.Add(new DocumentVersion
            {
                OwnerId = ownerId,
                DocumentId = document.Id,
                VersionNumber = document.CurrentVersionNumber,
                OriginalFileName = name,
                Format = handler.Format,
                ContentType = handler.ContentType,
                StorageKey = storageKey,
                ContentHash = staged.Sha256,
                SizeBytes = staged.SizeBytes,
            });
            await db.SaveChangesAsync(ct);
            await queue.EnqueueAsync(db, document, CorrelationId(), ct);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }
        catch
        {
            await files.DeleteAsync(storageKey, CancellationToken.None);
            throw;
        }
        signal.Notify();
        audit.Record(source != null ? "document.imported" : replaceDocumentId is null ? "document.uploaded" : "document.replaced", ownerId, document.Id.ToString());
        return ToView(document, null);
    }

    private static async Task<Document?> FindTargetAsync(IAppDbContext db, Guid ownerId, Guid knowledgeBaseId, Guid? documentId, CancellationToken ct)
    {
        if (!await db.KnowledgeBases.AnyAsync(k => k.Id == knowledgeBaseId && k.OwnerId == ownerId, ct))
        {
            throw new NotFoundException("The knowledge base");
        }
        return documentId is null
            ? null
            : await Visible(db, ownerId).FirstOrDefaultAsync(d => d.Id == documentId && d.KnowledgeBaseId == knowledgeBaseId, ct)
                ?? throw new NotFoundException("The document");
    }

    public async Task<IReadOnlyList<DocumentView>> ListAsync(Guid ownerId, Guid knowledgeBaseId, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        var documents = await Visible(db, ownerId).AsNoTracking().Where(d => d.KnowledgeBaseId == knowledgeBaseId).OrderBy(d => d.Name).ToListAsync(ct);
        var jobs = await db.DocumentProcessingJobs.AsNoTracking()
            .Where(j => j.OwnerId == ownerId && j.Document!.KnowledgeBaseId == knowledgeBaseId && (j.Status == JobStatus.Queued || j.Status == JobStatus.Processing))
            .ToListAsync(ct);
        return documents.Select(d => ToView(d, jobs.Where(j => j.DocumentId == d.Id).MaxBy(j => j.CreatedAtUtc))).ToList();
    }

    public async Task<DocumentView> GetAsync(Guid ownerId, Guid documentId, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        var document = await Visible(db, ownerId).AsNoTracking().FirstOrDefaultAsync(d => d.Id == documentId, ct) ?? throw new NotFoundException("The document");
        var job = await db.DocumentProcessingJobs.AsNoTracking()
            .Where(j => j.DocumentId == documentId && (j.Status == JobStatus.Queued || j.Status == JobStatus.Processing))
            .OrderByDescending(j => j.CreatedAtUtc).FirstOrDefaultAsync(ct);
        return ToView(document, job);
    }

    public async Task<IReadOnlyList<VersionView>> ListVersionsAsync(Guid ownerId, Guid documentId, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        return await db.DocumentVersions.AsNoTracking()
            .Where(v => v.DocumentId == documentId && v.OwnerId == ownerId && v.Document!.Status != DocumentStatus.Deleting)
            .OrderByDescending(v => v.VersionNumber)
            .Select(v => new VersionView(v.VersionNumber, v.OriginalFileName, v.SizeBytes, v.CreatedAtUtc)).ToListAsync(ct);
    }

    /// <summary>Returns a page of the extracted text, or the page containing <paramref name="aroundChunkId"/>.</summary>
    public async Task<(IReadOnlyList<ChunkView> Chunks, int Page)> ListChunksAsync(Guid ownerId, Guid documentId, int page, int pageSize, Guid? aroundChunkId = null, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        var active = db.DocumentChunks.AsNoTracking().Where(c => c.OwnerId == ownerId && c.DocumentId == documentId
            && c.Document!.Status != DocumentStatus.Deleting && c.IndexRunId == c.Document.ActiveIndexRunId);
        if (aroundChunkId is { } id && await active.Where(c => c.Id == id).Select(c => (int?)c.Order).FirstOrDefaultAsync(ct) is { } order)
        {
            page = order / pageSize;
        }
        page = Math.Max(page, 0);
        var chunks = await active.OrderBy(c => c.Order).Skip(page * pageSize).Take(pageSize)
            .Select(c => new ChunkView(c.Id, c.Order, c.Content, c.PageStart, c.PageEnd, c.Section, c.Heading, c.Worksheet)).ToListAsync(ct);
        return (chunks, page);
    }

    public async Task<DocumentContent> OpenAsync(Guid ownerId, Guid documentId, int? versionNumber = null, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        var version = await db.DocumentVersions.AsNoTracking()
            .Where(v => v.DocumentId == documentId && v.OwnerId == ownerId && v.Document!.Status != DocumentStatus.Deleting
                && v.VersionNumber == (versionNumber ?? v.Document.CurrentVersionNumber))
            .FirstOrDefaultAsync(ct) ?? throw new NotFoundException("The document");
        return new DocumentContent(await files.OpenReadAsync(version.StorageKey, ct), version.OriginalFileName, version.ContentType, version.Format);
    }

    public async Task ReprocessAsync(Guid ownerId, Guid documentId, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var document = await Visible(db, ownerId).FirstOrDefaultAsync(d => d.Id == documentId, ct) ?? throw new NotFoundException("The document");
        await queue.EnqueueAsync(db, document, CorrelationId(), ct);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        signal.Notify();
        audit.Record("document.reprocessed", ownerId, documentId.ToString());
    }

    public async Task CancelProcessingAsync(Guid ownerId, Guid documentId, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (!await Visible(db, ownerId).AnyAsync(d => d.Id == documentId, ct))
        {
            throw new NotFoundException("The document");
        }
        if (await queue.CancelActiveAsync(db, ownerId, documentId, ct))
        {
            var now = time.GetUtcNow().UtcDateTime;
            await Visible(db, ownerId).Where(d => d.Id == documentId).ExecuteUpdateAsync(s => s
                .SetProperty(d => d.Status, DocumentStatus.Cancelled)
                .SetProperty(d => d.StatusMessage, "Processing was cancelled.")
                .SetProperty(d => d.UpdatedAtUtc, now), ct);
        }
        await transaction.CommitAsync(ct);
    }

    /// <summary>
    /// Removes files, chunks, vectors and stored excerpts. If interrupted, <see cref="ResumeDeletionsAsync"/> completes the work.
    /// </summary>
    public async Task DeleteAsync(Guid ownerId, Guid documentId, CancellationToken ct = default)
    {
        await using (var db = await contexts.CreateAsync(ct))
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            if (await Visible(db, ownerId).Where(d => d.Id == documentId).ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, DocumentStatus.Deleting), ct) == 0)
            {
                throw new NotFoundException("The document");
            }
            await queue.CancelActiveAsync(db, ownerId, documentId, ct);
            await transaction.CommitAsync(ct);
        }
        audit.Record("document.deleted", ownerId, documentId.ToString());

        // From here on the outcome is already decided, so the caller going away must not stop it.
        await PurgeAsync(ownerId, documentId, CancellationToken.None);
    }

    public async Task ResumeDeletionsAsync(CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        var pending = await db.Documents.AsNoTracking().Where(d => d.Status == DocumentStatus.Deleting).OrderBy(d => d.Id).Select(d => new { d.OwnerId, d.Id }).Take(100).ToListAsync(ct);
        foreach (var item in pending)
        {
            try
            {
                await PurgeAsync(item.OwnerId, item.Id, ct);
                logger.LogInformation("Completed the interrupted deletion of document {DocumentId}", item.Id);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Could not finish deleting document {DocumentId}; will try again", item.Id);
            }
        }
    }

    private async Task PurgeAsync(Guid ownerId, Guid documentId, CancellationToken ct)
    {
        // Files go first: once the row is gone, nothing would remember that they still exist.
        await files.DeleteDocumentAsync(ownerId, documentId, ct);

        await using var db = await contexts.CreateAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await vectors.DeleteByDocumentAsync(ownerId, documentId, IndexRunScope.All, transaction.GetDbTransaction(), ct);
        await db.MessageCitations.Where(c => c.OwnerId == ownerId && c.DocumentId == documentId).ExecuteUpdateAsync(s => s
            .SetProperty(c => c.Excerpt, (string?)null)
            .SetProperty(c => c.DocumentId, (Guid?)null)
            .SetProperty(c => c.ChunkId, (Guid?)null), ct);
        await db.DocumentChunks.Where(c => c.DocumentId == documentId).ExecuteDeleteAsync(ct);
        await db.DocumentProcessingJobs.Where(j => j.DocumentId == documentId).ExecuteDeleteAsync(ct);
        await db.DocumentVersions.Where(v => v.DocumentId == documentId).ExecuteDeleteAsync(ct);
        await db.Documents.Where(d => d.Id == documentId && d.OwnerId == ownerId).ExecuteDeleteAsync(ct);
        await transaction.CommitAsync(ct);
    }

    private static string CorrelationId() => Activity.Current?.TraceId.ToString() ?? Guid.NewGuid().ToString("N");

    private static IQueryable<Document> Visible(IAppDbContext db, Guid ownerId) =>
        db.Documents.Where(d => d.OwnerId == ownerId && d.Status != DocumentStatus.Deleting);

    private static DocumentView ToView(Document d, DocumentProcessingJob? job) => new(
        d.Id, d.KnowledgeBaseId, d.Name, d.Format, d.ContentType, d.SizeBytes, d.CreatedAtUtc, d.Status, d.StatusMessage, d.ChunkCount,
        d.CurrentVersionNumber, d.PageCount, d.EmbeddingModel, d.ActiveIndexRunId != null, job?.Stage, job?.ProgressPercent ?? 0);
}
