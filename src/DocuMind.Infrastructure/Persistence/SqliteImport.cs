using System.Data;
using DocuMind.Application.Abstractions;
using DocuMind.Infrastructure.Vectors;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DocuMind.Infrastructure.Persistence;

/// <summary>
/// Copies everything from the SQLite database in the storage root into an empty SQL Server database, in one transaction.
/// Files and encryption keys stay where they are. Vectors are copied, not recomputed. The SQLite data is only read.
/// </summary>
public static class SqliteImport
{
    /// <returns>The number of rows copied into each table.</returns>
    public static async Task<IReadOnlyList<(string Table, long Rows)>> ImportSqliteAsync(this IServiceProvider services, CancellationToken cancellationToken = default)
    {
        if (services.GetRequiredService<IVectorStore>() is not SqlServerVectorStore vectors)
        {
            throw new InvalidOperationException("The import needs Database:Provider \"SqlServer\".");
        }
        var file = services.GetRequiredService<DataPaths>().Database;
        if (!File.Exists(file))
        {
            throw new InvalidOperationException($"There is no SQLite database at {file}.");
        }

        await using var target = await services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync(cancellationToken);
        await target.Database.MigrateAsync(cancellationToken);
        var health = await vectors.CheckHealthAsync(cancellationToken);
        if (!health.IsHealthy)
        {
            throw new InvalidOperationException($"The vector store is not available: {health.Description}");
        }
        if (health.VectorCount > 0 || await target.Users.AnyAsync(cancellationToken))
        {
            throw new InvalidOperationException("The SQL Server database already contains data. The import only fills an empty database.");
        }

        var settings = new SqliteConnectionSettings($"Data Source={file}");
        await using var source = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseSqlite(settings.ConnectionString).AddInterceptors(new SqliteConnectionSetup()).Options,
            services.GetRequiredService<TimeProvider>());
        if ((await source.Database.GetPendingMigrationsAsync(cancellationToken)).Any())
        {
            throw new InvalidOperationException("The SQLite database is from an older version. Start the app once with Database:Provider \"Sqlite\" to update it, then import.");
        }

        // Keeps other processes from changing the source while it is copied. Nothing is written, so it is never committed.
        await using var frozen = await source.Database.BeginTransactionAsync(cancellationToken);
        await using var transaction = await target.Database.BeginTransactionAsync(cancellationToken);
        var sqlTransaction = (SqlTransaction)transaction.GetDbTransaction();
        var copied = new List<(string, long)>();
        foreach (var entity in ParentsFirst(target.Model))
        {
            var table = await ReadAsync(source, entity, cancellationToken);
            using var bulk = new SqlBulkCopy(sqlTransaction.Connection!, SqlBulkCopyOptions.KeepIdentity | SqlBulkCopyOptions.CheckConstraints, sqlTransaction)
            {
                DestinationTableName = $"[{table.TableName}]",
                BulkCopyTimeout = 0,
            };
            foreach (DataColumn column in table.Columns)
            {
                bulk.ColumnMappings.Add(column.ColumnName, column.ColumnName);
            }
            await bulk.WriteToServerAsync(table, cancellationToken);
            copied.Add((table.TableName, table.Rows.Count));
        }

        var oldStore = new SqliteVecVectorStore(settings, services.GetRequiredService<IOptions<VectorStoreOptions>>(), NullLogger<SqliteVecVectorStore>.Instance);
        long vectorCount = 0;
        var batch = new List<VectorRecord>();
        await foreach (var record in oldStore.ReadAllAsync(cancellationToken))
        {
            if (batch.Count == 100 || (batch.Count > 0 && batch[0].Embedding.Length != record.Embedding.Length))
            {
                await vectors.UpsertAsync(batch, sqlTransaction, cancellationToken);
                batch.Clear();
            }
            batch.Add(record);
            vectorCount++;
        }
        await vectors.UpsertAsync(batch, sqlTransaction, cancellationToken);
        copied.Add(("Vectors", vectorCount));

        await transaction.CommitAsync(cancellationToken);
        return copied;
    }

    private static List<IEntityType> ParentsFirst(IModel model)
    {
        var waiting = model.GetEntityTypes().OrderBy(e => e.GetTableName(), StringComparer.Ordinal).ToList();
        var ordered = new List<IEntityType>();
        while (waiting.Count > 0)
        {
            var next = waiting.First(e => e.GetForeignKeys().All(fk => fk.PrincipalEntityType == e || ordered.Contains(fk.PrincipalEntityType)));
            ordered.Add(next);
            waiting.Remove(next);
        }
        return ordered;
    }

    private static Task<DataTable> ReadAsync(AppDbContext source, IEntityType entity, CancellationToken ct) =>
        (Task<DataTable>)typeof(SqliteImport).GetMethod(nameof(ReadRowsAsync), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .MakeGenericMethod(entity.ClrType).Invoke(null, [source, entity, ct])!;

    /// <summary>Reads through the SQLite model and converts each value to what the SQL Server column stores.</summary>
    private static async Task<DataTable> ReadRowsAsync<T>(AppDbContext source, IEntityType entity, CancellationToken ct) where T : class
    {
        var columns = entity.GetProperties().Select(p => (
            Name: p.GetColumnName(),
            Property: p.PropertyInfo ?? throw new InvalidOperationException($"{entity.DisplayName()}.{p.Name} cannot be copied."),
            p.GetTypeMapping().Converter)).ToList();

        var table = new DataTable(entity.GetTableName());
        foreach (var (name, property, converter) in columns)
        {
            var type = converter?.ProviderClrType ?? property.PropertyType;
            table.Columns.Add(name, Nullable.GetUnderlyingType(type) ?? type);
        }
        foreach (var row in await source.Set<T>().AsNoTracking().ToListAsync(ct))
        {
            table.Rows.Add(columns.Select(c =>
            {
                var value = c.Property.GetValue(row);
                return (value is null || c.Converter is null ? value : c.Converter.ConvertToProvider(value)) ?? DBNull.Value;
            }).ToArray());
        }
        return table;
    }
}
