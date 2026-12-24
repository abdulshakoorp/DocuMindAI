using DocuMind.Application.Common;
using DocuMind.Application.Documents;
using DocuMind.Application.Ingestion;
using DocuMind.Infrastructure.Storage;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DocuMind.Infrastructure.Processing;

/// <summary>Claims jobs from the persistent queue. Safe to run in several processes at once.</summary>
internal sealed class DocumentProcessingWorker(JobQueue queue, JobSignal signal, DocumentProcessor processor, IOptions<ProcessingOptions> options, ILogger<DocumentProcessingWorker> logger)
    : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(Enumerable.Range(1, options.Value.MaxConcurrency).Select(slot => RunSlotAsync($"{Environment.MachineName}:{Environment.ProcessId}:{slot}", stoppingToken)));

    private async Task RunSlotAsync(string slot, CancellationToken stoppingToken)
    {
        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // A unique owner per claim: a lease this slot held earlier must not count as its current one.
                var lease = await queue.ClaimNextAsync($"{slot}:{Guid.NewGuid():N}", stoppingToken);
                if (lease is null)
                {
                    await signal.WaitAsync(TimeSpan.FromSeconds(options.Value.PollSeconds), stoppingToken);
                    continue;
                }
                signal.Notify(); // There may be more work for the other slots.
                using (logger.BeginScope(new Dictionary<string, object?> { ["JobId"] = lease.JobId, ["CorrelationId"] = lease.CorrelationId }))
                {
                    await processor.ProcessAsync(lease, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "The document worker hit an unexpected error and will continue");
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }
}

/// <summary>Finishes interrupted deletions and removes abandoned uploads.</summary>
internal sealed class MaintenanceWorker(DocumentService documents, LocalFileStorage files, ILogger<MaintenanceWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        do
        {
            try
            {
                await documents.ResumeDeletionsAsync(stoppingToken);
                files.DeleteStaleStagedFiles(TimeSpan.FromDays(1));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Maintenance failed and will be retried");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
