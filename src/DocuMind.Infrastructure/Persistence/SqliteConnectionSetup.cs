using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace DocuMind.Infrastructure.Persistence;

/// <summary>Prepares every SQLite connection: loads sqlite-vec and applies per-connection settings.</summary>
internal sealed class SqliteConnectionSetup : DbConnectionInterceptor
{
    // A pooled native handle keeps its extensions and settings, so each handle is prepared only once.
    private static readonly ConditionalWeakTable<object, object> Prepared = [];

    public static void Prepare(SqliteConnection connection)
    {
        if (!Prepared.TryAdd(connection.Handle!, Prepared))
        {
            return;
        }
        connection.LoadExtension("vec0");
        using var command = connection.CreateCommand();
        // WAL lets readers continue while a document is being indexed. NORMAL is safe against corruption in WAL mode; a power cut can only lose the last commits.
        command.CommandText = "PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL;";
        command.ExecuteNonQuery();
    }

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData) => Prepare((SqliteConnection)connection);

    public override Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        Prepare((SqliteConnection)connection);
        return Task.CompletedTask;
    }
}

internal sealed class SqliteConnectionSettings(string connectionString)
{
    public string ConnectionString { get; } = new SqliteConnectionStringBuilder(connectionString)
    {
        ForeignKeys = true,
        Pooling = true,
        DefaultTimeout = 30, // how long a writer waits for another writer
    }.ConnectionString;
}
