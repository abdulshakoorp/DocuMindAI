using DocuMind.Application.Abstractions;
using DocuMind.IntegrationTests.Support;
using DocuMind.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace DocuMind.IntegrationTests;

/// <summary>
/// The behaviour every vector store must have. To test a new store, add a subclass that
/// returns it from <see cref="CreateStoreAsync"/>; all of these tests then run against it.
/// </summary>
public abstract class VectorStoreContractTests : IAsyncLifetime
{
    protected const string Model = "model-a";
    protected readonly Guid Owner = Guid.NewGuid();
    protected readonly Guid Kb = Guid.NewGuid();
    protected readonly Guid Doc = Guid.NewGuid();
    protected readonly Guid Run = Guid.NewGuid();

    protected IVectorStore Store { get; private set; } = default!;

    protected abstract Task<IVectorStore> CreateStoreAsync();

    public async ValueTask InitializeAsync() => Store = await CreateStoreAsync();

    public virtual ValueTask DisposeAsync() => ValueTask.CompletedTask;

    protected static float[] Vector(params float[] values) => values;

    protected VectorRecord Record(float[] vector, Guid? id = null, Guid? owner = null, Guid? kb = null, Guid? doc = null, Guid? run = null, string model = Model) =>
        new(id ?? Guid.NewGuid(), owner ?? Owner, kb ?? Kb, doc ?? Doc, run ?? Run, model, vector);

    protected Task<IReadOnlyList<VectorSearchHit>> SearchAsync(float[] vector, int topK = 10, Guid? owner = null, Guid[]? kbs = null, string model = Model) =>
        Store.SearchAsync(new VectorQuery(owner ?? Owner, kbs ?? [Kb], model, vector, topK));

    [Fact]
    public async Task Search_returns_the_closest_vectors_first_with_their_metadata()
    {
        var (near, middle, far) = (Record(Vector(1, 0, 0)), Record(Vector(0.7f, 0.7f, 0)), Record(Vector(0, 0, 1)));
        await Store.UpsertAsync([far, near, middle]);

        var hits = await SearchAsync(Vector(1, 0.1f, 0));

        Assert.Equal([near.ChunkId, middle.ChunkId, far.ChunkId], hits.Select(h => h.ChunkId));
        Assert.True(hits[0].Score > 0.99 && hits[0].Score > hits[1].Score && hits[1].Score > hits[2].Score);
        Assert.InRange(hits[2].Score, -0.01, 0.01);
        Assert.Equal((Kb, Doc, Run), (hits[0].KnowledgeBaseId, hits[0].DocumentId, hits[0].IndexRunId));
    }

    [Fact]
    public async Task Search_honours_top_k()
    {
        await Store.UpsertAsync(Enumerable.Range(1, 20).Select(i => Record(Vector(1, i, 0))).ToList());

        Assert.Equal(5, (await SearchAsync(Vector(1, 1, 0), topK: 5)).Count);
    }

    [Fact]
    public async Task Search_never_returns_another_owners_vectors()
    {
        var mine = Record(Vector(1, 0, 0));
        var theirs = Record(Vector(1, 0, 0), owner: Guid.NewGuid());
        await Store.UpsertAsync([mine, theirs]);

        Assert.Equal([mine.ChunkId], (await SearchAsync(Vector(1, 0, 0))).Select(h => h.ChunkId));
        // Even when the other owner's knowledge base id is known.
        Assert.Empty(await SearchAsync(Vector(1, 0, 0), owner: Guid.NewGuid()));
    }

    [Fact]
    public async Task Search_is_limited_to_the_requested_knowledge_bases()
    {
        var (kb2, kb3) = (Guid.NewGuid(), Guid.NewGuid());
        var (a, b, c) = (Record(Vector(1, 0, 0)), Record(Vector(1, 0, 0), kb: kb2), Record(Vector(1, 0, 0), kb: kb3));
        await Store.UpsertAsync([a, b, c]);

        Assert.Equal([a.ChunkId], (await SearchAsync(Vector(1, 0, 0))).Select(h => h.ChunkId));
        Assert.Equal(new[] { a.ChunkId, c.ChunkId }.Order(), (await SearchAsync(Vector(1, 0, 0), kbs: [Kb, kb3])).Select(h => h.ChunkId).Order());
        Assert.Empty(await SearchAsync(Vector(1, 0, 0), kbs: []));
    }

    [Fact]
    public async Task Vectors_from_different_models_or_sizes_are_never_compared()
    {
        var a = Record(Vector(1, 0, 0));
        var otherModel = Record(Vector(1, 0, 0), model: "model-b");
        var otherSize = Record(Vector(1, 0, 0, 0, 0), model: "model-c");
        await Store.UpsertAsync([a, otherModel]);
        await Store.UpsertAsync([otherSize]);

        Assert.Equal([a.ChunkId], (await SearchAsync(Vector(1, 0, 0))).Select(h => h.ChunkId));
        Assert.Equal([otherSize.ChunkId], (await SearchAsync(Vector(1, 0, 0, 0, 0), model: "model-c")).Select(h => h.ChunkId));
        Assert.Empty(await SearchAsync(Vector(1, 0), model: "model-d"));
    }

    [Fact]
    public async Task Upsert_replaces_a_vector_with_the_same_chunk_id()
    {
        var id = Guid.NewGuid();
        await Store.UpsertAsync([Record(Vector(1, 0, 0), id)]);
        await Store.UpsertAsync([Record(Vector(0, 1, 0), id)]);
        await Store.UpsertAsync([Record(Vector(0, 1, 0, 0), id, model: "model-c")]);

        Assert.Empty(await SearchAsync(Vector(0, 1, 0)));
        Assert.Equal(1, await Store.CountByDocumentAsync(Owner, Doc));
        Assert.True(Assert.Single(await SearchAsync(Vector(0, 1, 0, 0), model: "model-c")).Score > 0.99);
    }

    [Fact]
    public async Task Delete_by_document_removes_only_that_document_of_that_owner()
    {
        var otherDoc = Guid.NewGuid();
        var otherOwner = Guid.NewGuid();
        await Store.UpsertAsync([Record(Vector(1, 0, 0)), Record(Vector(0, 1, 0)), Record(Vector(1, 0, 0), doc: otherDoc), Record(Vector(1, 0, 0), owner: otherOwner)]);

        Assert.Equal(0, await Store.DeleteByDocumentAsync(otherOwner, otherDoc));
        Assert.Equal(2, await Store.DeleteByDocumentAsync(Owner, Doc));
        Assert.Equal(0, await Store.DeleteByDocumentAsync(Owner, Doc));

        Assert.Equal(0, await Store.CountByDocumentAsync(Owner, Doc));
        Assert.Equal(1, await Store.CountByDocumentAsync(Owner, otherDoc));
        Assert.Equal(1, await Store.CountByDocumentAsync(otherOwner, Doc));
        Assert.Equal(otherDoc, Assert.Single(await SearchAsync(Vector(1, 0, 0))).DocumentId);
    }

    [Fact]
    public async Task Delete_can_be_limited_to_or_exclude_one_index_run()
    {
        var (oldRun, newRun) = (Guid.NewGuid(), Guid.NewGuid());
        await Store.UpsertAsync([Record(Vector(1, 0, 0), run: oldRun), Record(Vector(1, 0, 0), run: oldRun), Record(Vector(1, 0, 0), run: newRun)]);

        Assert.Equal(2, await Store.DeleteByDocumentAsync(Owner, Doc, IndexRunScope.Except(newRun)));
        Assert.Equal(newRun, Assert.Single(await SearchAsync(Vector(1, 0, 0))).IndexRunId);
        Assert.Equal(1, await Store.DeleteByDocumentAsync(Owner, Doc, IndexRunScope.Only(newRun)));
        Assert.Empty(await SearchAsync(Vector(1, 0, 0)));
    }

    [Fact]
    public async Task Health_reports_that_search_works_and_how_many_vectors_exist()
    {
        await Store.UpsertAsync([Record(Vector(1, 0, 0)), Record(Vector(0, 1, 0))]);

        var health = await Store.CheckHealthAsync();

        Assert.True(health.IsHealthy, health.Description);
        Assert.Equal(2, health.VectorCount);
    }

    [Theory]
    [InlineData(1536)]
    [InlineData(1998)]
    [InlineData(1999)]
    [InlineData(3072)]
    [InlineData(8192)]
    public async Task Scores_are_exact_cosine_similarity_at_every_length(int dimensions)
    {
        var random = new Random(dimensions);
        float[] Next() => Enumerable.Range(0, dimensions).Select(_ => (float)(random.NextDouble() * 4 - 1)).ToArray();
        static double Cosine(float[] a, float[] b) => a.Zip(b, (x, y) => (double)x * y).Sum() / Math.Sqrt(a.Sum(x => (double)x * x) * b.Sum(x => (double)x * x));
        var question = Next();
        var vectors = Enumerable.Range(0, 5).ToDictionary(_ => Guid.NewGuid(), _ => Next());
        await Store.UpsertAsync(vectors.Select(v => Record(v.Value, v.Key)).ToList());

        var hits = await SearchAsync(question);

        Assert.Equal(vectors.OrderByDescending(v => Cosine(v.Value, question)).Select(v => v.Key), hits.Select(h => h.ChunkId));
        Assert.All(hits, h => Assert.Equal(Cosine(vectors[h.ChunkId], question), h.Score, 0.00001));
    }

    [Fact]
    public async Task Empty_and_invalid_input_is_handled()
    {
        await Store.UpsertAsync([]);
        Assert.Empty(await SearchAsync(Vector(1, 0, 0)));
        Assert.Empty(await SearchAsync(Vector(1, 0, 0), topK: 0));
        await Assert.ThrowsAsync<ArgumentException>(() => Store.UpsertAsync([Record(Vector(1, 0, 0)), Record(Vector(1, 0))]));
    }

    [Fact]
    public async Task A_large_batch_can_be_stored_and_searched()
    {
        var random = new Random(7);
        var records = Enumerable.Range(0, 2000).Select(_ => Record(Enumerable.Range(0, 256).Select(_ => (float)random.NextDouble() - 0.5f).ToArray())).ToList();
        foreach (var batch in records.Chunk(100))
        {
            await Store.UpsertAsync(batch);
        }

        var target = records[1234];
        var hits = await SearchAsync(target.Embedding.ToArray(), topK: 3);

        Assert.Equal(target.ChunkId, hits[0].ChunkId);
        Assert.Equal(2000, await Store.CountByDocumentAsync(Owner, Doc));
    }
}

/// <summary>Adds what a store inside the application database must do: its writes join the caller's transaction.</summary>
public abstract class SharedDatabaseVectorStoreTests(string provider) : VectorStoreContractTests
{
    private TestApp? _app;

    protected TestApp App => _app!;

    protected override async Task<IVectorStore> CreateStoreAsync()
    {
        _app = await TestApp.CreateAsync(("Database:Provider", provider));
        return _app.Vectors;
    }

    public override ValueTask DisposeAsync() => _app?.DisposeAsync() ?? ValueTask.CompletedTask;

    [Fact]
    public async Task Writes_join_the_callers_transaction_and_roll_back_with_it()
    {
        var kept = Record(Vector(1, 0, 0));
        await Store.UpsertAsync([kept]);

        await using (var db = await App.Get<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            await Store.UpsertAsync([Record(Vector(0, 1, 0))], transaction.GetDbTransaction());
            await Store.DeleteByDocumentAsync(Owner, Doc, IndexRunScope.Only(Guid.NewGuid()), transaction.GetDbTransaction());
            Assert.Equal(2, await Store.CountByDocumentAsync(Owner, Doc) + 1); // not visible outside the transaction yet
            await transaction.RollbackAsync();
        }

        Assert.Equal([kept.ChunkId], (await SearchAsync(Vector(1, 1, 0))).Select(h => h.ChunkId));
    }
}

public sealed class SqliteVecVectorStoreTests() : SharedDatabaseVectorStoreTests("Sqlite")
{
    [Fact]
    public async Task The_database_runs_in_wal_mode_with_the_extension_loaded_on_every_connection()
    {
        await using var db = await App.Get<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();

        Assert.Equal("wal", await db.Database.SqlQueryRaw<string>("PRAGMA journal_mode").ToListAsync().ContinueWith(t => t.Result.Single()));
        Assert.StartsWith("v", (await db.Database.SqlQueryRaw<string>("SELECT vec_version() AS Value").ToListAsync()).Single());
    }
}

public sealed class SqlServerVectorStoreTests() : SharedDatabaseVectorStoreTests("SqlServer")
{
    [Fact]
    public async Task Several_writers_can_create_the_table_for_a_new_vector_length_at_once()
    {
        var records = Enumerable.Range(1, 8).Select(i => Record(Vector(1, i))).ToList();

        await Task.WhenAll(records.Select(r => Store.UpsertAsync([r])));

        Assert.Equal(8, (await SearchAsync(Vector(1, 1))).Count);
    }

    [Fact]
    public async Task Cancelled_work_is_reported_as_cancelled_and_not_as_a_database_failure()
    {
        await Store.UpsertAsync([Record(Vector(1, 0, 0))]);
        await using var db = await App.Get<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        static CancellationToken Soon() => new CancellationTokenSource(TimeSpan.FromSeconds(0.5)).Token;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => db.Database.ExecuteSqlRawAsync("WAITFOR DELAY '00:00:20'", Soon()));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => db.Database.SqlQueryRaw<int>("WAITFOR DELAY '00:00:20'; SELECT 1 AS Value").ToListAsync(Soon()));

        // The first delete is not committed, so the second has to wait for it.
        await using var transaction = await db.Database.BeginTransactionAsync();
        await Store.DeleteByDocumentAsync(Owner, Doc, transaction: transaction.GetDbTransaction());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Store.DeleteByDocumentAsync(Owner, Doc, cancellationToken: Soon()));
    }

    [Fact]
    public async Task Readers_do_not_wait_for_a_document_that_is_being_indexed()
    {
        await using var db = await App.Get<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();

        Assert.True((await db.Database.SqlQueryRaw<bool>("SELECT is_read_committed_snapshot_on AS Value FROM sys.databases WHERE database_id = DB_ID()").ToListAsync()).Single());
    }
}
