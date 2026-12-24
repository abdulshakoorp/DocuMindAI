using DocuMind.Application.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DocuMind.Infrastructure.Persistence;

/// <summary>Applies migrations and confirms that vector search works before the app accepts requests.</summary>
internal sealed class DatabaseInitializer(IDbContextFactory<AppDbContext> factory, IVectorStore vectors, ILogger<DatabaseInitializer> logger) : IHostedLifecycleService
{
    public async Task StartingAsync(CancellationToken cancellationToken)
    {
        await using (var db = await factory.CreateDbContextAsync(cancellationToken))
        {
            // EF Core enables WAL when it creates a SQLite database, and takes a lock so that two hosts can start together.
            await db.Database.MigrateAsync(cancellationToken);
        }
        var health = await vectors.CheckHealthAsync(cancellationToken);
        if (!health.IsHealthy)
        {
            throw new InvalidOperationException($"The vector store is not available: {health.Description}");
        }
        logger.LogInformation("Database ready. {VectorStore}", health.Description);
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
