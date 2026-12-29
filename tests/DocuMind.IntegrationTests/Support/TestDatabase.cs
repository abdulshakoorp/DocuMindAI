using System.Collections.Concurrent;
using DocuMind.Infrastructure.Persistence;
using DocuMind.IntegrationTests.Support;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

[assembly: AssemblyFixture(typeof(TestDatabaseCleanup))]

namespace DocuMind.IntegrationTests.Support;

/// <summary>
/// An empty database for one test. SQLite by default. Set DOCUMIND_TEST_SQLSERVER to a connection string without a database
/// name to include the SQL Server tests, and DOCUMIND_TEST_PROVIDER to "SqlServer" to run the whole suite there.
/// </summary>
public sealed class TestDatabase
{
    private static readonly string? Server = Environment.GetEnvironmentVariable("DOCUMIND_TEST_SQLSERVER");

    // Creating a SQL Server database is slow, so a finished test empties its database and the next one uses it again.
    private static readonly ConcurrentBag<string> Free = [];
    private static readonly ConcurrentBag<string> Created = [];
    private readonly string? _connectionString;

    private TestDatabase(string? connectionString) => _connectionString = connectionString;

    public static TestDatabase Sqlite { get; } = new(null);

    public IEnumerable<(string Key, string Value)> Settings => _connectionString is null
        ? [("Database:Provider", "Sqlite"), ("Database:ConnectionString", "")]
        : [("Database:Provider", "SqlServer"), ("Database:ConnectionString", _connectionString)];

    public static TestDatabase Default() => Environment.GetEnvironmentVariable("DOCUMIND_TEST_PROVIDER") == "SqlServer" ? SqlServer() : Sqlite;

    public static TestDatabase SqlServer()
    {
        Assert.SkipWhen(string.IsNullOrEmpty(Server), "DOCUMIND_TEST_SQLSERVER is not set.");
        return new TestDatabase(Free.TryTake(out var free) ? free : Create());
    }

    public async Task ReleaseAsync()
    {
        if (_connectionString is null)
        {
            return;
        }
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            DECLARE @sql nvarchar(max) = N'';
            SELECT @sql += N'DROP TABLE ' + QUOTENAME(name) + N';' FROM sys.tables WHERE name LIKE N'VectorChunks[_]%';
            SELECT @sql += N'ALTER TABLE ' + QUOTENAME(name) + N' NOCHECK CONSTRAINT ALL;' FROM sys.tables WHERE name NOT LIKE N'VectorChunks[_]%';
            SELECT @sql += N'DELETE FROM ' + QUOTENAME(name) + N';' FROM sys.tables WHERE name NOT LIKE N'VectorChunks[_]%' AND name <> N'__EFMigrationsHistory';
            SELECT @sql += N'ALTER TABLE ' + QUOTENAME(name) + N' WITH CHECK CHECK CONSTRAINT ALL;' FROM sys.tables WHERE name NOT LIKE N'VectorChunks[_]%';
            EXEC (@sql);
            """, connection) { CommandTimeout = 120 };
        await command.ExecuteNonQueryAsync();
        Free.Add(_connectionString);
    }

    internal static async Task DropAllAsync()
    {
        while (Created.TryTake(out var name))
        {
            await using var connection = OpenMaster();
            await using var command = new SqlCommand($"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}];", connection) { CommandTimeout = 180 };
            await command.ExecuteNonQueryAsync();
        }
    }

    private static string Create()
    {
        var name = $"DocuMindTest_{Guid.NewGuid():N}";
        var connectionString = new SqlConnectionStringBuilder(Server) { InitialCatalog = name }.ConnectionString;

        // SQL Server creates one database at a time and fails if others wait too long, so test processes take turns.
        using var turn = OpenMaster();
        using var wait = new SqlCommand("EXEC sp_getapplock @Resource = N'DocuMindTest', @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = -1", turn) { CommandTimeout = 180 };
        wait.ExecuteNonQuery();
        using var db = new SqlServerAppDbContext(new DbContextOptionsBuilder<SqlServerAppDbContext>().UseSqlServer(connectionString).Options, TimeProvider.System);
        Created.Add(name);
        db.Database.Migrate();
        return connectionString;
    }

    /// <summary>Not pooled, so that closing it also releases its lock.</summary>
    private static SqlConnection OpenMaster()
    {
        var connection = new SqlConnection(new SqlConnectionStringBuilder(Server) { InitialCatalog = "master", Pooling = false }.ConnectionString);
        connection.Open();
        return connection;
    }
}

/// <summary>Drops the SQL Server databases after the last test.</summary>
public sealed class TestDatabaseCleanup : IAsyncDisposable
{
    public async ValueTask DisposeAsync() => await TestDatabase.DropAllAsync();
}
