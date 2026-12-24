using DocuMind.Application.Abstractions;
using DocuMind.Application.Common;
using DocuMind.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DocuMind.Application.Ingestion;

/// <summary>Wakes the worker early when work is enqueued in the same process. The database remains the source of truth.</summary>
public sealed class JobSignal
{
    private readonly SemaphoreSlim _signal = new(0, 1);

    public void Notify()
    {
        try
        {
            _signal.Release();
        }
        catch (SemaphoreFullException)
        {
            // A wake-up is already pending.
        }
    }

    public Task WaitAsync(TimeSpan timeout, CancellationToken ct) => _signal.WaitAsync(timeout, ct);
}

public sealed record JobLease(Guid JobId, Guid OwnerId, Guid DocumentId, int VersionNumber, int Attempt, int MaxAttempts, string LeaseOwner, string? CorrelationId);

/// <summary>The lease was lost, the job was cancelled, or its document is being deleted.</summary>
public sealed class JobInterruptedException() : Exception("The processing job was interrupted.");

/// <summary>Database-backed queue. Claims are time-limited leases, so work held by a crashed process becomes available again.</summary>
public sealed class JobQueue(IAppDbContextFactory contexts, IOptions<ProcessingOptions> options, TimeProvider time)
{
    private DateTime Now => time.GetUtcNow().UtcDateTime;
    private TimeSpan LeaseDuration => TimeSpan.FromSeconds(options.Value.LeaseSeconds);

    /// <summary>Supersedes any active job for the document and adds a new one. The caller saves and commits.</summary>
    public async Task EnqueueAsync(IAppDbContext db, Document document, string? correlationId, CancellationToken ct)
    {
        await CancelActiveAsync(db, document.OwnerId, document.Id, ct);
        document.Status = DocumentStatus.Queued;
        document.StatusMessage = null;
        db.DocumentProcessingJobs.Add(new DocumentProcessingJob
        {
            OwnerId = document.OwnerId,
            DocumentId = document.Id,
            VersionNumber = document.CurrentVersionNumber,
            MaxAttempts = options.Value.MaxAttempts,
            NextAttemptAtUtc = Now,
            CorrelationId = correlationId,
        });
    }

    /// <returns>True if any job was active.</returns>
    public async Task<bool> CancelActiveAsync(IAppDbContext db, Guid ownerId, Guid documentId, CancellationToken ct)
    {
        var now = Now;
        var waiting = await db.DocumentProcessingJobs
            .Where(j => j.OwnerId == ownerId && j.DocumentId == documentId && j.Status == JobStatus.Queued)
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.Status, JobStatus.Cancelled)
                .SetProperty(j => j.CancelRequested, true)
                .SetProperty(j => j.FinishedAtUtc, now), ct);
        var running = await db.DocumentProcessingJobs
            .Where(j => j.OwnerId == ownerId && j.DocumentId == documentId && j.Status == JobStatus.Processing)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.CancelRequested, true), ct);
        return waiting + running > 0;
    }

    public async Task<JobLease?> ClaimNextAsync(string leaseOwner, CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        var now = Now;
        var candidates = await db.DocumentProcessingJobs.AsNoTracking()
            .Where(j => (j.Status == JobStatus.Queued && j.NextAttemptAtUtc <= now)
                || (j.Status == JobStatus.Processing && j.LeaseExpiresAtUtc < now))
            .OrderBy(j => j.NextAttemptAtUtc).ThenBy(j => j.CreatedAtUtc)
            .Take(5).ToListAsync(ct);

        foreach (var job in candidates)
        {
            var expires = now + LeaseDuration;
            // Repeating the condition in the UPDATE means only one of several competing workers can match the row.
            var claimed = await db.DocumentProcessingJobs
                .Where(j => j.Id == job.Id && j.Attempt == job.Attempt
                    && ((j.Status == JobStatus.Queued && j.NextAttemptAtUtc <= now)
                        || (j.Status == JobStatus.Processing && j.LeaseExpiresAtUtc < now)))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(j => j.Status, JobStatus.Processing)
                    .SetProperty(j => j.Attempt, j => j.Attempt + 1)
                    .SetProperty(j => j.LeaseOwner, leaseOwner)
                    .SetProperty(j => j.LeaseExpiresAtUtc, expires)
                    .SetProperty(j => j.StartedAtUtc, now)
                    .SetProperty(j => j.Stage, "Starting")
                    .SetProperty(j => j.ProgressPercent, 0)
                    .SetProperty(j => j.ChunksProcessed, 0)
                    .SetProperty(j => j.Error, (string?)null), ct);
            if (claimed == 1)
            {
                return new JobLease(job.Id, job.OwnerId, job.DocumentId, job.VersionNumber, job.Attempt + 1, job.MaxAttempts, leaseOwner, job.CorrelationId);
            }
        }
        return null;
    }

    /// <summary>
    /// Extends the lease and records progress. Call it first in every write transaction: if the worker no longer owns the job,
    /// no row matches and the transaction must be abandoned.
    /// </summary>
    public async Task RenewAsync(IAppDbContext db, JobLease lease, JobProgress? progress, CancellationToken ct)
    {
        var expires = Now + LeaseDuration;
        var owned = Owned(db, lease).Where(j => !j.CancelRequested);
        var rows = progress is null
            ? await owned.ExecuteUpdateAsync(s => s.SetProperty(j => j.LeaseExpiresAtUtc, expires), ct)
            : await owned.ExecuteUpdateAsync(s => s
                .SetProperty(j => j.LeaseExpiresAtUtc, expires)
                .SetProperty(j => j.Stage, progress.Stage)
                .SetProperty(j => j.ProgressPercent, progress.Percent)
                .SetProperty(j => j.ChunksProcessed, progress.Done)
                .SetProperty(j => j.ChunksTotal, progress.Total), ct);
        if (rows == 0)
        {
            throw new JobInterruptedException();
        }
    }

    /// <summary>Ends the job if this worker still holds it.</summary>
    public async Task<bool> FinishAsync(IAppDbContext db, JobLease lease, JobStatus status, string? error, CancellationToken ct)
    {
        var now = Now;
        return await Owned(db, lease).ExecuteUpdateAsync(s => s
            .SetProperty(j => j.Status, status)
            .SetProperty(j => j.Error, error)
            .SetProperty(j => j.Stage, status.ToString())
            .SetProperty(j => j.ProgressPercent, j => status == JobStatus.Completed ? 100 : j.ProgressPercent)
            .SetProperty(j => j.FinishedAtUtc, now)
            .SetProperty(j => j.LeaseOwner, (string?)null)
            .SetProperty(j => j.LeaseExpiresAtUtc, (DateTime?)null), ct) == 1;
    }

    /// <summary>Returns the job to the queue. A shutdown is not a failure, so it does not use up an attempt.</summary>
    public async Task<bool> RequeueAsync(IAppDbContext db, JobLease lease, TimeSpan delay, string? error, bool countAttempt, CancellationToken ct)
    {
        var next = Now + delay;
        var attempt = countAttempt ? lease.Attempt : lease.Attempt - 1;
        return await Owned(db, lease).ExecuteUpdateAsync(s => s
            .SetProperty(j => j.Status, JobStatus.Queued)
            .SetProperty(j => j.Attempt, attempt)
            .SetProperty(j => j.NextAttemptAtUtc, next)
            .SetProperty(j => j.Error, error)
            .SetProperty(j => j.Stage, "Waiting to retry")
            .SetProperty(j => j.LeaseOwner, (string?)null)
            .SetProperty(j => j.LeaseExpiresAtUtc, (DateTime?)null), ct) == 1;
    }

    private static IQueryable<DocumentProcessingJob> Owned(IAppDbContext db, JobLease lease) =>
        db.DocumentProcessingJobs.Where(j => j.Id == lease.JobId && j.Status == JobStatus.Processing && j.LeaseOwner == lease.LeaseOwner);
}

public sealed record JobProgress(string Stage, int Percent, int Done = 0, int Total = 0);
