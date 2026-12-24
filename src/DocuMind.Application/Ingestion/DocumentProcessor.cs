using DocuMind.Application.Abstractions;
using DocuMind.Application.Ai;
using DocuMind.Application.Common;
using DocuMind.Application.Preferences;
using DocuMind.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DocuMind.Application.Ingestion;

/// <summary>
/// Runs one job: extract, chunk, embed, index, publish. Output is tagged with the job id and becomes searchable only in the
/// final transaction, so a previous index stays available until the new one is complete.
/// </summary>
public sealed class DocumentProcessor(
    IAppDbContextFactory contexts,
    IVectorStore vectors,
    IFileStorage files,
    IEnumerable<IDocumentFormatHandler> formats,
    AiGateway ai,
    Chunker chunker,
    PreferencesService preferences,
    JobQueue queue,
    IOptions<ProcessingOptions> options,
    TimeProvider time,
    ILogger<DocumentProcessor> logger)
{
    /// <param name="stopping">Signals host shutdown. The job is returned to the queue.</param>
    public async Task ProcessAsync(JobLease lease, CancellationToken stopping)
    {
        using var interrupted = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        var heartbeat = KeepLeaseAsync(lease, interrupted);
        try
        {
            if (lease.Attempt > lease.MaxAttempts)
            {
                // The process died on every earlier attempt, so no exception was ever recorded.
                throw new DocumentUnreadableException("Processing stopped unexpectedly several times. The file may be too complex.");
            }
            await RunAsync(lease, interrupted.Token);
        }
        catch (Exception ex)
        {
            await HandleFailureAsync(lease, ex, stopping.IsCancellationRequested);
        }
        finally
        {
            await interrupted.CancelAsync();
            await heartbeat;
        }
    }

    private async Task RunAsync(JobLease lease, CancellationToken ct)
    {
        Document document;
        DocumentVersion version;
        await using (var db = await contexts.CreateAsync(ct))
        {
            document = await db.Documents.AsNoTracking().FirstOrDefaultAsync(d => d.Id == lease.DocumentId && d.OwnerId == lease.OwnerId && d.Status != DocumentStatus.Deleting, ct)
                ?? throw new JobInterruptedException();
            version = await db.DocumentVersions.AsNoTracking().FirstAsync(v => v.DocumentId == lease.DocumentId && v.VersionNumber == lease.VersionNumber, ct);
        }
        await DeleteRunOutputAsync(lease, ct);
        await ReportAsync(lease, new JobProgress("Extracting text", 5), DocumentStatus.Processing, ct);

        // Without an embedding model the document is indexed for keyword search only: chunks are stored, vectors are not.
        var model = await ai.FindEmbeddingModelAsync(lease.OwnerId, ct);
        var handler = formats.FirstOrDefault(f => f.Format == version.Format)
            ?? throw new DocumentUnreadableException($"{version.Format} files are not supported.");

        ExtractedDocument extracted;
        await using (var content = await files.OpenReadAsync(version.StorageKey, ct))
        {
            extracted = await handler.ExtractAsync(content, ct);
        }

        await ReportAsync(lease, new JobProgress("Splitting into chunks", 15), null, ct);
        var prefs = await preferences.GetAsync(lease.OwnerId, ct);
        var chunks = chunker.Chunk(extracted, prefs.ChunkSizeTokens, prefs.ChunkOverlapTokens);
        if (chunks.Count == 0)
        {
            throw new DocumentUnreadableException("No readable text was found in this file.");
        }

        var context = new UsageContext(AiOperation.DocumentEmbedding, DocumentId: document.Id);
        var done = 0;
        foreach (var batch in chunks.Chunk(options.Value.BatchSize))
        {
            // The network call stays outside the transaction so the database is not locked while waiting.
            var embeddings = model is null ? null : await ai.EmbedAsync(model, batch.Select(c => EmbeddingText(document.Name, c)).ToList(), context, ct);
            done += batch.Length;
            await WriteBatchAsync(lease, document, model?.Model, batch, embeddings,
                new JobProgress("Indexing", 15 + 80 * done / chunks.Count, done, chunks.Count), ct);
        }
        await PublishAsync(lease, model?.Model, chunks.Count, extracted, ct);
        logger.LogInformation("Indexed document {DocumentId} version {Version}: {ChunkCount} chunks, {Mode}", document.Id, lease.VersionNumber, chunks.Count,
            model is null ? "keyword search only" : "with embeddings");
    }

    /// <summary>Adds the title and section so that a chunk can be found by context it does not repeat in its own text.</summary>
    private static string EmbeddingText(string documentName, TextChunk chunk) =>
        chunk.Heading is null ? $"{documentName}\n\n{chunk.Content}" : $"{documentName} > {chunk.Heading}\n\n{chunk.Content}";

    private async Task WriteBatchAsync(JobLease lease, Document document, string? model, TextChunk[] batch,
        IReadOnlyList<ReadOnlyMemory<float>>? embeddings, JobProgress progress, CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await queue.RenewAsync(db, lease, progress, ct);

        var records = new List<VectorRecord>(batch.Length);
        for (var i = 0; i < batch.Length; i++)
        {
            var source = batch[i];
            var chunk = new DocumentChunk
            {
                OwnerId = lease.OwnerId,
                DocumentId = document.Id,
                KnowledgeBaseId = document.KnowledgeBaseId,
                IndexRunId = lease.JobId,
                VersionNumber = lease.VersionNumber,
                Order = source.Order,
                Content = source.Content,
                TokenCount = source.TokenCount,
                PageStart = source.PageStart,
                PageEnd = source.PageEnd,
                Section = source.Section,
                Heading = source.Heading is null ? null : Text.Truncate(source.Heading, 500),
                Worksheet = source.Worksheet is null ? null : Text.Truncate(source.Worksheet, 200),
            };
            db.DocumentChunks.Add(chunk);
            if (model != null && embeddings != null)
            {
                records.Add(new VectorRecord(chunk.Id, lease.OwnerId, document.KnowledgeBaseId, document.Id, lease.JobId, model, embeddings[i]));
            }
        }
        await db.SaveChangesAsync(ct);
        if (records.Count > 0)
        {
            await vectors.UpsertAsync(records, transaction.GetDbTransaction(), ct);
        }
        await transaction.CommitAsync(ct);
    }

    private async Task PublishAsync(JobLease lease, string? model, int chunkCount, ExtractedDocument extracted, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        await using var db = await contexts.CreateAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await queue.RenewAsync(db, lease, new JobProgress("Finishing", 98, chunkCount, chunkCount), ct);

        var published = await db.Documents
            .Where(d => d.Id == lease.DocumentId && d.OwnerId == lease.OwnerId && d.Status != DocumentStatus.Deleting)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.ActiveIndexRunId, lease.JobId)
                .SetProperty(d => d.Status, DocumentStatus.Completed)
                .SetProperty(d => d.StatusMessage, extracted.Warning)
                .SetProperty(d => d.ChunkCount, chunkCount)
                .SetProperty(d => d.PageCount, extracted.PageCount)
                .SetProperty(d => d.EmbeddingModel, model)
                .SetProperty(d => d.IndexedAtUtc, now)
                .SetProperty(d => d.UpdatedAtUtc, now), ct);
        if (published == 0)
        {
            throw new JobInterruptedException();
        }
        await db.DocumentChunks.Where(c => c.DocumentId == lease.DocumentId && c.IndexRunId != lease.JobId).ExecuteDeleteAsync(ct);
        await vectors.DeleteByDocumentAsync(lease.OwnerId, lease.DocumentId, IndexRunScope.Except(lease.JobId), transaction.GetDbTransaction(), ct);
        await queue.FinishAsync(db, lease, JobStatus.Completed, null, ct);
        await transaction.CommitAsync(ct);
    }

    private async Task HandleFailureAsync(JobLease lease, Exception ex, bool shuttingDown)
    {
        // Runs without the job's token, which is usually already cancelled here.
        var ct = CancellationToken.None;
        try
        {
            if (shuttingDown)
            {
                await using var db = await contexts.CreateAsync(ct);
                await queue.RequeueAsync(db, lease, TimeSpan.Zero, null, countAttempt: false, ct);
                logger.LogInformation("Returned job {JobId} to the queue because the host is stopping", lease.JobId);
            }
            else if (ex is JobInterruptedException or OperationCanceledException)
            {
                logger.LogInformation("Job {JobId} was cancelled or superseded", lease.JobId);
                await EndAsync(lease, JobStatus.Cancelled, DocumentStatus.Cancelled, "Processing was cancelled.", ct);
            }
            else if (IsTransient(ex) && lease.Attempt < lease.MaxAttempts)
            {
                var delay = TimeSpan.FromSeconds(options.Value.RetryBaseSeconds * Math.Pow(2, lease.Attempt - 1));
                var reason = UserMessage(ex);
                logger.LogWarning(ex, "Job {JobId} attempt {Attempt} of {MaxAttempts} failed; retrying in {Delay}", lease.JobId, lease.Attempt, lease.MaxAttempts, delay);
                await using var db = await contexts.CreateAsync(ct);
                if (await queue.RequeueAsync(db, lease, delay, reason, countAttempt: true, ct))
                {
                    await SetDocumentStatusAsync(db, lease, DocumentStatus.Queued, $"{reason} Retrying automatically.", ct);
                }
            }
            else
            {
                if (ex is AppException)
                {
                    // An expected outcome, such as an unreadable file. The reason is shown to the user.
                    logger.LogWarning("Job {JobId} failed on attempt {Attempt}: {Reason}", lease.JobId, lease.Attempt, ex.Message);
                }
                else
                {
                    logger.LogError(ex, "Job {JobId} failed on attempt {Attempt}", lease.JobId, lease.Attempt);
                }
                await EndAsync(lease, JobStatus.Failed, DocumentStatus.Failed, UserMessage(ex), ct);
            }
        }
        catch (Exception cleanup)
        {
            // The lease will expire and the job will be picked up again.
            logger.LogError(cleanup, "Could not record the outcome of job {JobId}", lease.JobId);
        }
    }

    private async Task EndAsync(JobLease lease, JobStatus jobStatus, DocumentStatus documentStatus, string message, CancellationToken ct)
    {
        await DeleteRunOutputAsync(lease, ct);
        await using var db = await contexts.CreateAsync(ct);
        var ended = await queue.FinishAsync(db, lease, jobStatus, message, ct);

        // If a newer job exists, even one that has already finished, the document's status belongs to that job.
        var createdAt = await db.DocumentProcessingJobs.Where(j => j.Id == lease.JobId).Select(j => (DateTime?)j.CreatedAtUtc).FirstOrDefaultAsync(ct);
        var superseded = await db.DocumentProcessingJobs.AnyAsync(j => j.DocumentId == lease.DocumentId && j.Id != lease.JobId && j.CreatedAtUtc >= createdAt, ct);
        if (ended && !superseded)
        {
            await SetDocumentStatusAsync(db, lease, documentStatus, message, ct);
        }
    }

    private async Task DeleteRunOutputAsync(JobLease lease, CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        // Never remove an index that has already been published.
        if (!await db.Documents.AnyAsync(d => d.Id == lease.DocumentId && d.ActiveIndexRunId == lease.JobId, ct))
        {
            await db.DocumentChunks.Where(c => c.DocumentId == lease.DocumentId && c.IndexRunId == lease.JobId).ExecuteDeleteAsync(ct);
            await vectors.DeleteByDocumentAsync(lease.OwnerId, lease.DocumentId, IndexRunScope.Only(lease.JobId), transaction.GetDbTransaction(), ct);
        }
        await transaction.CommitAsync(ct);
    }

    private async Task ReportAsync(JobLease lease, JobProgress progress, DocumentStatus? status, CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        await queue.RenewAsync(db, lease, progress, ct);
        if (status is { } value)
        {
            await SetDocumentStatusAsync(db, lease, value, null, ct);
        }
    }

    private async Task SetDocumentStatusAsync(IAppDbContext db, JobLease lease, DocumentStatus status, string? message, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        await db.Documents.Where(d => d.Id == lease.DocumentId && d.OwnerId == lease.OwnerId && d.Status != DocumentStatus.Deleting)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.Status, status)
                .SetProperty(d => d.StatusMessage, message)
                .SetProperty(d => d.UpdatedAtUtc, now), ct);
    }

    /// <summary>Renews the lease during long extractions and embedding calls, and stops the work once the lease is lost.</summary>
    private async Task KeepLeaseAsync(JobLease lease, CancellationTokenSource interrupted)
    {
        // Frequent enough that a cancellation takes effect within a couple of seconds.
        var interval = TimeSpan.FromSeconds(Math.Min(2, options.Value.LeaseSeconds / 3.0));
        try
        {
            while (true)
            {
                await Task.Delay(interval, interrupted.Token);
                await using var db = await contexts.CreateAsync(interrupted.Token);
                await queue.RenewAsync(db, lease, null, interrupted.Token);
            }
        }
        catch (JobInterruptedException)
        {
            await interrupted.CancelAsync();
        }
        catch (OperationCanceledException)
        {
            // The job ended.
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The lease heartbeat for job {JobId} stopped", lease.JobId);
        }
    }

    private static bool IsTransient(Exception ex) => ex switch
    {
        AiProviderException ai => ai.IsTransient,
        AppException => false,
        _ => true,
    };

    private static string UserMessage(Exception ex) => ex is AppException ? ex.Message : "An unexpected error occurred while processing this file.";
}
