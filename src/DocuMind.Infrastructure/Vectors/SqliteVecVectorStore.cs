using System.Data.Common;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using DocuMind.Application.Abstractions;
using DocuMind.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DocuMind.Infrastructure.Vectors;

/// <summary>
/// Stores vectors in sqlite-vec virtual tables inside the application database. The only class that contains sqlite-vec SQL.
/// </summary>
/// <remarks>A vec0 column has a fixed length, so there is one table per embedding dimension: vec_chunks_1536, vec_chunks_3072 and so on.</remarks>
internal sealed class SqliteVecVectorStore(SqliteConnectionSettings settings, IOptions<VectorStoreOptions> options, ILogger<SqliteVecVectorStore> logger) : IVectorStore
{
    private const string TablePrefix = "vec_chunks_";
    private const int MaxDimensions = 8192; // sqlite-vec limit
    private const int MaxTopK = 4096; // sqlite-vec limit
    private readonly VectorCountWarning _warning = new(options, logger);

    public async Task UpsertAsync(IReadOnlyList<VectorRecord> records, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
    {
        if (records.Count == 0)
        {
            return;
        }
        var dimensions = records[0].Embedding.Length;
        if (dimensions is 0 or > MaxDimensions || records.Any(r => r.Embedding.Length != dimensions))
        {
            throw new ArgumentException($"All vectors in a batch need the same length, between 1 and {MaxDimensions}.", nameof(records));
        }

        await using var session = await OpenAsync(transaction, write: true, cancellationToken);
        var table = TablePrefix + dimensions.ToString(CultureInfo.InvariantCulture);
        await session.ExecuteAsync($"""
            CREATE VIRTUAL TABLE IF NOT EXISTS {table} USING vec0(
                chunk_id TEXT PRIMARY KEY,
                owner_id TEXT PARTITION KEY,
                embedding FLOAT[{dimensions}] DISTANCE_METRIC=cosine,
                knowledge_base_id TEXT,
                document_id TEXT,
                index_run_id TEXT,
                embedding_model TEXT
            )
            """, cancellationToken);

        // vec0 has no "INSERT OR REPLACE", so an existing row is deleted first.
        foreach (var existing in await ListTablesAsync(session, cancellationToken))
        {
            await using var delete = session.Command($"DELETE FROM {existing} WHERE chunk_id = $id");
            var id = delete.Parameters.Add("$id", SqliteType.Text);
            foreach (var record in records)
            {
                id.Value = Key(record.ChunkId);
                await delete.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        await using (var insert = session.Command($"""
            INSERT INTO {table} (chunk_id, owner_id, embedding, knowledge_base_id, document_id, index_run_id, embedding_model)
            VALUES ($id, $owner, $embedding, $kb, $document, $run, $model)
            """))
        {
            var id = insert.Parameters.Add("$id", SqliteType.Text);
            var owner = insert.Parameters.Add("$owner", SqliteType.Text);
            var embedding = insert.Parameters.Add("$embedding", SqliteType.Blob);
            var kb = insert.Parameters.Add("$kb", SqliteType.Text);
            var document = insert.Parameters.Add("$document", SqliteType.Text);
            var run = insert.Parameters.Add("$run", SqliteType.Text);
            var model = insert.Parameters.Add("$model", SqliteType.Text);
            foreach (var record in records)
            {
                id.Value = Key(record.ChunkId);
                owner.Value = Key(record.OwnerId);
                embedding.Value = ToBlob(record.Embedding);
                kb.Value = Key(record.KnowledgeBaseId);
                document.Value = Key(record.DocumentId);
                run.Value = Key(record.IndexRunId);
                model.Value = record.EmbeddingModel;
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }
        }
        _warning.Check(await CountAllAsync(session, cancellationToken));
        await session.CommitAsync(cancellationToken);
    }

    public async Task<int> DeleteByDocumentAsync(Guid ownerId, Guid documentId, IndexRunScope scope = default, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
    {
        await using var session = await OpenAsync(transaction, write: true, cancellationToken);
        var deleted = 0;
        foreach (var table in await ListTablesAsync(session, cancellationToken))
        {
            var run = scope.OnlyRunId != null ? " AND index_run_id = $run" : scope.ExceptRunId != null ? " AND index_run_id <> $run" : "";
            await using var command = session.Command($"DELETE FROM {table} WHERE owner_id = $owner AND document_id = $document{run}");
            command.Parameters.AddWithValue("$owner", Key(ownerId));
            command.Parameters.AddWithValue("$document", Key(documentId));
            if ((scope.OnlyRunId ?? scope.ExceptRunId) is { } runId)
            {
                command.Parameters.AddWithValue("$run", Key(runId));
            }
            deleted += await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await session.CommitAsync(cancellationToken);
        return deleted;
    }

    public async Task<IReadOnlyList<VectorSearchHit>> SearchAsync(VectorQuery query, CancellationToken cancellationToken = default)
    {
        if (query.KnowledgeBaseIds.Count == 0 || query.TopK <= 0 || query.Embedding.IsEmpty)
        {
            return [];
        }
        await using var session = await OpenAsync(null, write: false, cancellationToken);
        var table = TablePrefix + query.Embedding.Length.ToString(CultureInfo.InvariantCulture);
        if (!(await ListTablesAsync(session, cancellationToken)).Contains(table))
        {
            return [];
        }

        var knowledgeBases = query.KnowledgeBaseIds.Distinct().ToList();
        await using var command = session.Command($"""
            SELECT chunk_id, distance, knowledge_base_id, document_id, index_run_id
            FROM {table}
            WHERE embedding MATCH $embedding AND k = $k AND owner_id = $owner AND embedding_model = $model
              AND knowledge_base_id IN ({string.Join(", ", knowledgeBases.Select((_, i) => $"$kb{i}"))})
            ORDER BY distance
            """);
        command.Parameters.AddWithValue("$embedding", ToBlob(query.Embedding));
        command.Parameters.AddWithValue("$k", Math.Min(query.TopK, MaxTopK));
        command.Parameters.AddWithValue("$owner", Key(query.OwnerId));
        command.Parameters.AddWithValue("$model", query.EmbeddingModel);
        for (var i = 0; i < knowledgeBases.Count; i++)
        {
            command.Parameters.AddWithValue($"$kb{i}", Key(knowledgeBases[i]));
        }

        var hits = new List<VectorSearchHit>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            // The distance to an all-zero vector is undefined.
            if (!await reader.IsDBNullAsync(1, cancellationToken))
            {
                hits.Add(new VectorSearchHit(Guid.Parse(reader.GetString(0)), 1 - reader.GetDouble(1), Guid.Parse(reader.GetString(2)), Guid.Parse(reader.GetString(3)), Guid.Parse(reader.GetString(4))));
            }
        }
        return hits;
    }

    public async Task<long> CountByDocumentAsync(Guid ownerId, Guid documentId, CancellationToken cancellationToken = default)
    {
        await using var session = await OpenAsync(null, write: false, cancellationToken);
        long count = 0;
        foreach (var table in await ListTablesAsync(session, cancellationToken))
        {
            await using var command = session.Command($"SELECT count(*) FROM {table} WHERE owner_id = $owner AND document_id = $document");
            command.Parameters.AddWithValue("$owner", Key(ownerId));
            command.Parameters.AddWithValue("$document", Key(documentId));
            count += (long)(await command.ExecuteScalarAsync(cancellationToken))!;
        }
        return count;
    }

    public async Task<VectorStoreHealth> CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await using var session = await OpenAsync(null, write: false, cancellationToken);
            await using var version = session.Command("SELECT vec_version()");
            await using var probe = session.Command("SELECT vec_distance_cosine('[1, 0]', '[0, 1]')");
            var works = Math.Abs(Convert.ToDouble(await probe.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) - 1) < 0.001;
            var count = await CountAllAsync(session, cancellationToken);
            return new VectorStoreHealth(works, $"sqlite-vec {await version.ExecuteScalarAsync(cancellationToken)}, {count} vectors", count);
        }
        catch (Exception ex) when (ex is SqliteException or DllNotFoundException or InvalidOperationException)
        {
            return new VectorStoreHealth(false, ex.Message, 0);
        }
    }

    /// <summary>Reads every vector, for copying to another store.</summary>
    internal async IAsyncEnumerable<VectorRecord> ReadAllAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await using var session = await OpenAsync(null, write: false, cancellationToken);
        foreach (var table in await ListTablesAsync(session, cancellationToken))
        {
            await using var command = session.Command($"SELECT chunk_id, owner_id, knowledge_base_id, document_id, index_run_id, embedding_model, embedding FROM {table}");
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                yield return new VectorRecord(Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)), Guid.Parse(reader.GetString(2)), Guid.Parse(reader.GetString(3)),
                    Guid.Parse(reader.GetString(4)), reader.GetString(5), MemoryMarshal.Cast<byte, float>(reader.GetFieldValue<byte[]>(6)).ToArray());
            }
        }
    }

    private static async Task<long> CountAllAsync(Session session, CancellationToken ct)
    {
        long total = 0;
        foreach (var table in await ListTablesAsync(session, ct))
        {
            // The shadow table answers instantly; counting the virtual table would read every vector.
            await using var command = session.Command($"SELECT count(*) FROM {table}_rowids");
            total += (long)(await command.ExecuteScalarAsync(ct))!;
        }
        return total;
    }

    private static async Task<List<string>> ListTablesAsync(Session session, CancellationToken ct)
    {
        await using var command = session.Command("SELECT name FROM sqlite_master WHERE type = 'table' AND sql LIKE 'CREATE VIRTUAL TABLE%'");
        await using var reader = await command.ExecuteReaderAsync(ct);
        var tables = new List<string>();
        while (await reader.ReadAsync(ct))
        {
            var name = reader.GetString(0);
            if (name.StartsWith(TablePrefix, StringComparison.Ordinal) && name[TablePrefix.Length..].All(char.IsAsciiDigit))
            {
                tables.Add(name);
            }
        }
        return tables;
    }

    private static string Key(Guid id) => id.ToString("N");

    private static byte[] ToBlob(ReadOnlyMemory<float> vector) => MemoryMarshal.AsBytes(vector.Span).ToArray();

    private async Task<Session> OpenAsync(DbTransaction? transaction, bool write, CancellationToken ct)
    {
        if (transaction is SqliteTransaction { Connection: { } shared } sqlite)
        {
            return new Session(shared, sqlite, ownsConnection: false);
        }
        var connection = new SqliteConnection(settings.ConnectionString);
        try
        {
            await connection.OpenAsync(ct);
            SqliteConnectionSetup.Prepare(connection);
            return new Session(connection, write ? connection.BeginTransaction() : null, ownsConnection: true);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    /// <summary>A connection that is either borrowed from the caller's transaction or owned, with its own transaction.</summary>
    private sealed class Session(SqliteConnection connection, SqliteTransaction? transaction, bool ownsConnection) : IAsyncDisposable
    {
        public SqliteCommand Command(string sql) => new(sql, connection, transaction);

        public async Task ExecuteAsync(string sql, CancellationToken ct)
        {
            await using var command = Command(sql);
            await command.ExecuteNonQueryAsync(ct);
        }

        public Task CommitAsync(CancellationToken ct) => ownsConnection && transaction != null ? transaction.CommitAsync(ct) : Task.CompletedTask;

        public async ValueTask DisposeAsync()
        {
            if (ownsConnection)
            {
                if (transaction != null)
                {
                    await transaction.DisposeAsync();
                }
                await connection.DisposeAsync();
            }
        }
    }
}

/// <summary>Logs when a store grows past the size at which scanning every vector stays quick.</summary>
internal sealed class VectorCountWarning(IOptions<VectorStoreOptions> options, ILogger logger)
{
    private long _lastWarningAt;

    public void Check(long count)
    {
        // Warn when the limit is crossed, and again after each further 10% rather than on every batch.
        if (count > options.Value.WarnAtChunkCount && count > Interlocked.Read(ref _lastWarningAt) * 1.1)
        {
            Interlocked.Exchange(ref _lastWarningAt, count);
            logger.LogWarning("The vector store holds {VectorCount} vectors, above the recommended {Limit}. Search compares a question with all of a user's vectors, so answers will slow down", count, options.Value.WarnAtChunkCount);
        }
    }
}

internal sealed class VectorStoreHealthCheck(IVectorStore store) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var health = await store.CheckHealthAsync(cancellationToken);
        return health.IsHealthy ? HealthCheckResult.Healthy(health.Description) : HealthCheckResult.Unhealthy(health.Description);
    }
}
