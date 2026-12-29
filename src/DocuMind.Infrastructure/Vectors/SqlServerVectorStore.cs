using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using DocuMind.Application.Abstractions;
using DocuMind.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlTypes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DocuMind.Infrastructure.Vectors;

/// <summary>Stores vectors in the application database with the vector type of SQL Server 2025. The only class that contains SQL Server vector SQL.</summary>
/// <remarks>
/// A vector column has a fixed length, so there is one table per embedding dimension: VectorChunks_1536, VectorChunks_3072 and so on.
/// The type holds at most 1998 numbers, so longer vectors are split over several columns. Vectors are scaled to length 1 when
/// stored; cosine similarity is then the dot product, and the dot product of a split vector is the sum over its parts. The
/// result is exact, not an approximation.
/// </remarks>
internal sealed class SqlServerVectorStore(SqlServerConnectionSettings settings, IOptions<VectorStoreOptions> options, ILogger<SqlServerVectorStore> logger) : IVectorStore
{
    private const string TablePrefix = "VectorChunks_";
    private const int MaxDimensions = 8192;
    private const int PartLength = 1998; // the longest vector(n) of 4-byte numbers
    private readonly VectorCountWarning _warning = new(options, logger);

    public Task UpsertAsync(IReadOnlyList<VectorRecord> records, DbTransaction? transaction = null, CancellationToken cancellationToken = default) =>
        SqlServerCancellation.TranslateAsync(() => WriteAsync(records, transaction, cancellationToken), cancellationToken);

    public Task<int> DeleteByDocumentAsync(Guid ownerId, Guid documentId, IndexRunScope scope = default, DbTransaction? transaction = null, CancellationToken cancellationToken = default) =>
        SqlServerCancellation.TranslateAsync(() => DeleteAsync(ownerId, documentId, scope, transaction, cancellationToken), cancellationToken);

    public Task<IReadOnlyList<VectorSearchHit>> SearchAsync(VectorQuery query, CancellationToken cancellationToken = default) =>
        SqlServerCancellation.TranslateAsync(() => FindClosestAsync(query, cancellationToken), cancellationToken);

    public Task<long> CountByDocumentAsync(Guid ownerId, Guid documentId, CancellationToken cancellationToken = default) =>
        SqlServerCancellation.TranslateAsync(() => CountAsync(ownerId, documentId, cancellationToken), cancellationToken);

    /// <returns>The number of vectors written.</returns>
    private async Task<int> WriteAsync(IReadOnlyList<VectorRecord> records, DbTransaction? transaction, CancellationToken cancellationToken)
    {
        if (records.Count == 0)
        {
            return 0;
        }
        var dimensions = records[0].Embedding.Length;
        if (dimensions is 0 or > MaxDimensions || records.Any(r => r.Embedding.Length != dimensions))
        {
            throw new ArgumentException($"All vectors in a batch need the same length, between 1 and {MaxDimensions}.", nameof(records));
        }

        var table = TableName(dimensions);
        await using var session = await OpenAsync(transaction, write: true, cancellationToken);
        var tables = await ListTablesAsync(session, cancellationToken);
        if (!tables.Contains(table))
        {
            await CreateTableAsync(table, dimensions, cancellationToken);
            tables.Add(table);
        }

        var ids = JsonSerializer.Serialize(records.Select(r => r.ChunkId));
        foreach (var existing in tables)
        {
            await using var delete = session.Command($"DELETE FROM {existing} WHERE ChunkId IN (SELECT CAST(value AS uniqueidentifier) FROM OPENJSON(@ids))");
            delete.Parameters.Add("@ids", SqlDbType.NVarChar, -1).Value = ids;
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }

        var parts = PartLengths(dimensions);
        var columns = string.Join(", ", parts.Select((_, i) => $"Embedding{i}"));
        var values = string.Join(", ", parts.Select((_, i) => $"@e{i}"));
        foreach (var record in records)
        {
            await using var insert = session.Command($"""
                INSERT INTO {table} (ChunkId, OwnerId, KnowledgeBaseId, DocumentId, IndexRunId, EmbeddingModel, {columns})
                VALUES (@id, @owner, @kb, @document, @run, @model, {values})
                """);
            insert.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = record.ChunkId;
            insert.Parameters.Add("@owner", SqlDbType.UniqueIdentifier).Value = record.OwnerId;
            insert.Parameters.Add("@kb", SqlDbType.UniqueIdentifier).Value = record.KnowledgeBaseId;
            insert.Parameters.Add("@document", SqlDbType.UniqueIdentifier).Value = record.DocumentId;
            insert.Parameters.Add("@run", SqlDbType.UniqueIdentifier).Value = record.IndexRunId;
            insert.Parameters.Add("@model", SqlDbType.NVarChar, 200).Value = record.EmbeddingModel;
            AddVector(insert, record.Embedding);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        _warning.Check(await CountAllAsync(session, tables, cancellationToken));
        await session.CommitAsync(cancellationToken);
        return records.Count;
    }

    private async Task<int> DeleteAsync(Guid ownerId, Guid documentId, IndexRunScope scope, DbTransaction? transaction, CancellationToken cancellationToken)
    {
        await using var session = await OpenAsync(transaction, write: true, cancellationToken);
        var deleted = 0;
        foreach (var table in await ListTablesAsync(session, cancellationToken))
        {
            var run = scope.OnlyRunId != null ? " AND IndexRunId = @run" : scope.ExceptRunId != null ? " AND IndexRunId <> @run" : "";
            await using var command = session.Command($"DELETE FROM {table} WHERE OwnerId = @owner AND DocumentId = @document{run}");
            command.Parameters.Add("@owner", SqlDbType.UniqueIdentifier).Value = ownerId;
            command.Parameters.Add("@document", SqlDbType.UniqueIdentifier).Value = documentId;
            if ((scope.OnlyRunId ?? scope.ExceptRunId) is { } runId)
            {
                command.Parameters.Add("@run", SqlDbType.UniqueIdentifier).Value = runId;
            }
            deleted += await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await session.CommitAsync(cancellationToken);
        return deleted;
    }

    private async Task<IReadOnlyList<VectorSearchHit>> FindClosestAsync(VectorQuery query, CancellationToken cancellationToken)
    {
        if (query.KnowledgeBaseIds.Count == 0 || query.TopK <= 0 || query.Embedding.IsEmpty)
        {
            return [];
        }
        await using var session = await OpenAsync(null, write: false, cancellationToken);
        var table = TableName(query.Embedding.Length);
        if (!(await ListTablesAsync(session, cancellationToken)).Contains(table))
        {
            return [];
        }

        // The "dot" distance is the negative dot product, so that a smaller value is closer.
        var distance = string.Join(" + ", PartLengths(query.Embedding.Length).Select((_, i) => $"VECTOR_DISTANCE('dot', Embedding{i}, @e{i})"));
        await using var command = session.Command($"""
            SELECT TOP (@k) ChunkId, -({distance}) AS Score, KnowledgeBaseId, DocumentId, IndexRunId
            FROM {table}
            WHERE OwnerId = @owner AND EmbeddingModel = @model
              AND KnowledgeBaseId IN (SELECT CAST(value AS uniqueidentifier) FROM OPENJSON(@kbs))
            ORDER BY Score DESC
            """);
        command.Parameters.Add("@k", SqlDbType.Int).Value = query.TopK;
        command.Parameters.Add("@owner", SqlDbType.UniqueIdentifier).Value = query.OwnerId;
        command.Parameters.Add("@model", SqlDbType.NVarChar, 200).Value = query.EmbeddingModel;
        command.Parameters.Add("@kbs", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(query.KnowledgeBaseIds.Distinct());
        AddVector(command, query.Embedding);

        var hits = new List<VectorSearchHit>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            hits.Add(new VectorSearchHit(reader.GetGuid(0), reader.GetDouble(1), reader.GetGuid(2), reader.GetGuid(3), reader.GetGuid(4)));
        }
        return hits;
    }

    private async Task<long> CountAsync(Guid ownerId, Guid documentId, CancellationToken cancellationToken)
    {
        await using var session = await OpenAsync(null, write: false, cancellationToken);
        long count = 0;
        foreach (var table in await ListTablesAsync(session, cancellationToken))
        {
            await using var command = session.Command($"SELECT COUNT_BIG(*) FROM {table} WHERE OwnerId = @owner AND DocumentId = @document");
            command.Parameters.Add("@owner", SqlDbType.UniqueIdentifier).Value = ownerId;
            command.Parameters.Add("@document", SqlDbType.UniqueIdentifier).Value = documentId;
            count += (long)(await command.ExecuteScalarAsync(cancellationToken))!;
        }
        return count;
    }

    public async Task<VectorStoreHealth> CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await using var session = await OpenAsync(null, write: false, cancellationToken);
            await using var versionQuery = session.Command("SELECT CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(50)), CAST(SERVERPROPERTY('EngineEdition') AS int)");
            string version;
            int engine;
            await using (var reader = await versionQuery.ExecuteReaderAsync(cancellationToken))
            {
                await reader.ReadAsync(cancellationToken);
                (version, engine) = (reader.GetString(0), reader.GetInt32(1));
            }
            // Azure SQL (5: database, 8: managed instance) keeps an old version number but has the vector type.
            if (engine is not (5 or 8) && int.Parse(version.Split('.')[0], CultureInfo.InvariantCulture) < 17)
            {
                return new VectorStoreHealth(false, $"SQL Server 2025 (version 17) or later is needed for vectors; this server is version {version}.", 0);
            }

            await using var probe = session.Command("SELECT VECTOR_DISTANCE('dot', CAST('[0.6, 0.8]' AS vector(2)), CAST('[0.6, 0.8]' AS vector(2)))");
            var works = Math.Abs(Convert.ToDouble(await probe.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) + 1) < 0.001;
            var count = await CountAllAsync(session, await ListTablesAsync(session, cancellationToken), cancellationToken);
            return new VectorStoreHealth(works, $"SQL Server {version}, {count} vectors", count);
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException)
        {
            return new VectorStoreHealth(false, ex.Message, 0);
        }
    }

    private static string TableName(int dimensions) => TablePrefix + dimensions.ToString(CultureInfo.InvariantCulture);

    private static int[] PartLengths(int dimensions) =>
        Enumerable.Range(0, (dimensions + PartLength - 1) / PartLength).Select(i => Math.Min(PartLength, dimensions - i * PartLength)).ToArray();

    private static void AddVector(SqlCommand command, ReadOnlyMemory<float> vector)
    {
        var unit = ToUnitLength(vector.Span);
        var start = 0;
        foreach (var (length, i) in PartLengths(unit.Length).Select((length, i) => (length, i)))
        {
            command.Parameters.AddWithValue($"@e{i}", new SqlVector<float>(unit.AsMemory(start, length)));
            start += length;
        }
    }

    private static float[] ToUnitLength(ReadOnlySpan<float> vector)
    {
        var sum = 0d;
        foreach (var value in vector)
        {
            sum += (double)value * value;
        }
        var unit = vector.ToArray();
        if (sum > 0)
        {
            var length = Math.Sqrt(sum);
            for (var i = 0; i < unit.Length; i++)
            {
                unit[i] = (float)(unit[i] / length);
            }
        }
        return unit;
    }

    /// <summary>Uses its own connection, so that a long-running caller does not keep the new table locked.</summary>
    private async Task CreateTableAsync(string table, int dimensions, CancellationToken ct)
    {
        await using var session = await OpenAsync(null, write: true, ct);
        var columns = string.Join(",\n    ", PartLengths(dimensions).Select((length, i) => $"Embedding{i} vector({length}) NOT NULL"));
        // The lock lets several processes create the same table at once.
        await using var command = session.Command($"""
            EXEC sp_getapplock @Resource = N'DocuMind.VectorTables', @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 30000;
            IF OBJECT_ID(N'{table}') IS NULL
            CREATE TABLE {table} (
                ChunkId uniqueidentifier NOT NULL CONSTRAINT PK_{table} PRIMARY KEY NONCLUSTERED,
                OwnerId uniqueidentifier NOT NULL,
                KnowledgeBaseId uniqueidentifier NOT NULL,
                DocumentId uniqueidentifier NOT NULL,
                IndexRunId uniqueidentifier NOT NULL,
                EmbeddingModel nvarchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL,
                {columns},
                INDEX CIX_{table} UNIQUE CLUSTERED (OwnerId, KnowledgeBaseId, DocumentId, ChunkId)
            );
            """);
        await command.ExecuteNonQueryAsync(ct);
        await session.CommitAsync(ct);
    }

    private static async Task<long> CountAllAsync(Session session, List<string> tables, CancellationToken ct)
    {
        long total = 0;
        foreach (var table in tables)
        {
            await using var command = session.Command($"SELECT COUNT_BIG(*) FROM {table}");
            total += (long)(await command.ExecuteScalarAsync(ct))!;
        }
        return total;
    }

    private static async Task<List<string>> ListTablesAsync(Session session, CancellationToken ct)
    {
        await using var command = session.Command("SELECT name FROM sys.tables WHERE schema_id = SCHEMA_ID()");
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

    private async Task<Session> OpenAsync(DbTransaction? transaction, bool write, CancellationToken ct)
    {
        if (transaction is SqlTransaction { Connection: { } shared } current)
        {
            return new Session(shared, current, ownsConnection: false);
        }
        var connection = new SqlConnection(settings.ConnectionString);
        try
        {
            await connection.OpenAsync(ct);
            return new Session(connection, write ? (SqlTransaction)await connection.BeginTransactionAsync(ct) : null, ownsConnection: true);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    /// <summary>A connection that is either borrowed from the caller's transaction or owned, with its own transaction.</summary>
    private sealed class Session(SqlConnection connection, SqlTransaction? transaction, bool ownsConnection) : IAsyncDisposable
    {
        public SqlCommand Command(string sql) => new(sql, connection, transaction);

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
