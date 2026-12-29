using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace DocuMind.Infrastructure.Persistence;

/// <summary>The same model as <see cref="AppDbContext"/>. A separate type lets each provider keep its own migrations.</summary>
internal sealed class SqlServerAppDbContext(DbContextOptions<SqlServerAppDbContext> options, TimeProvider time) : AppDbContext(options, time)
{
    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        // Fixed here so that search and uniqueness do not depend on how the server was installed. Older collations treat
        // characters they do not know, such as emoji, as equal to nothing at all.
        builder.UseCollation("Latin1_General_100_CI_AS_SC");
    }
}

internal sealed class SqlServerContextFactory(IDbContextFactory<SqlServerAppDbContext> factory) : IDbContextFactory<AppDbContext>
{
    public AppDbContext CreateDbContext() => factory.CreateDbContext();

    public async Task<AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => await factory.CreateDbContextAsync(cancellationToken);
}

/// <summary>
/// SQL Server's driver reports a command that was cancelled while running as a <see cref="SqlException"/>. The rest of the app expects
/// <see cref="OperationCanceledException"/>, as from any other cancelled work, and would record the former as a failure.
/// </summary>
internal sealed class SqlServerCancellation : DbCommandInterceptor
{
    public override void CommandCanceled(DbCommand command, CommandEndEventData eventData) => throw new OperationCanceledException();

    public override Task CommandCanceledAsync(DbCommand command, CommandEndEventData eventData, CancellationToken cancellationToken = default) =>
        throw new OperationCanceledException(cancellationToken);

    /// <summary>The same for commands that do not go through EF Core.</summary>
    public static async Task<T> TranslateAsync<T>(Func<Task<T>> action, CancellationToken cancellationToken)
    {
        try
        {
            return await action();
        }
        catch (SqlException ex) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(ex.Message, ex, cancellationToken);
        }
    }
}

internal sealed class SqlServerConnectionSettings
{
    public SqlServerConnectionSettings(string? connectionString)
    {
        var builder = new SqlConnectionStringBuilder(connectionString);
        if (string.IsNullOrWhiteSpace(builder.DataSource) || string.IsNullOrWhiteSpace(builder.InitialCatalog))
        {
            // Without a database name the tables would be created in "master".
            throw new InvalidOperationException("Database:ConnectionString must name a SQL Server and a database, for example "
                + "\"Server=localhost;Database=DocuMind;Integrated Security=true;TrustServerCertificate=true\". To run without SQL Server, set Database:Provider to \"Sqlite\".");
        }
        if (!builder.ShouldSerialize("Application Name"))
        {
            builder.ApplicationName = "DocuMind";
        }
        ConnectionString = builder.ConnectionString;
    }

    public string ConnectionString { get; }
}
