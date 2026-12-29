using DocuMind.Application.Abstractions;
using DocuMind.Domain;
using DocuMind.Infrastructure.Persistence;
using DocuMind.IntegrationTests.Support;
using Microsoft.EntityFrameworkCore;

namespace DocuMind.IntegrationTests;

public class SqliteImportTests
{
    [Fact]
    public async Task Everything_is_copied_and_keeps_working()
    {
        await using var old = await TestApp.CreateAsync(("Database:Provider", "Sqlite"));
        var (user, kb, document) = await old.SeedAsync("handbook.md", Sample.Handbook);
        var (before, _) = await old.AskAsync(user, kb, "How is overtime paid?");
        var stored = await old.QueryAsync(db => db.Documents.AsNoTracking().SingleAsync());
        await old.QueryAsync(async db =>
        {
            db.CloudConnections.Add(new CloudConnection
            {
                OwnerId = user, Provider = "onedrive", AccountName = "alice@cloud.example",
                EncryptedRefreshToken = old.Get<ISecretProtector>().Protect(user, "refresh", SecretKind.CloudToken), ConnectedAtUtc = old.Time.GetUtcNow().UtcDateTime,
            });
            return await db.SaveChangesAsync();
        });

        await using var app = await TestApp.CreateAsync(("Database:Provider", "SqlServer"), ("Storage:RootPath", old.Root));
        var copied = await app.Get<IServiceProvider>().ImportSqliteAsync(TestContext.Current.CancellationToken);

        Assert.Contains(("Vectors", (long)document.ChunkCount), copied);
        var moved = await app.QueryAsync(db => db.Documents.AsNoTracking().SingleAsync());
        Assert.Equivalent(stored, moved); // timestamps and concurrency stamps included
        Assert.Equal(document.ChunkCount, await app.Vectors.CountByDocumentAsync(user, document.Id));
        Assert.Equal(before.Content, (await app.Conversations.GetAsync(user, await app.QueryAsync(db => db.Conversations.Select(c => c.Id).SingleAsync()))).Messages[^1].Content);

        var connection = await app.QueryAsync(db => db.CloudConnections.AsNoTracking().SingleAsync());
        Assert.Equal("refresh", app.Get<ISecretProtector>().Unprotect(user, connection.EncryptedRefreshToken, SecretKind.CloudToken));

        // The provider key still decrypts, search still finds the passage, and the original is intact.
        var (after, _) = await app.AskAsync(user, kb, "How is overtime paid?");
        Assert.NotEmpty(after.Citations);
        Assert.Equal(1, await old.QueryAsync(db => db.Documents.CountAsync()));
    }

    [Fact]
    public async Task A_database_that_is_in_use_is_never_imported_into()
    {
        await using var old = await TestApp.CreateAsync(("Database:Provider", "Sqlite"));
        await old.CreateUserAsync();
        await using var app = await TestApp.CreateAsync(("Database:Provider", "SqlServer"), ("Storage:RootPath", old.Root));
        await app.CreateUserAsync("bob");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => app.Get<IServiceProvider>().ImportSqliteAsync(TestContext.Current.CancellationToken));

        Assert.Contains("already contains data", error.Message);
        Assert.Equal(1, await app.QueryAsync(db => db.Users.CountAsync()));
    }
}
