using DocuMind.Application.Abstractions;
using DocuMind.IntegrationTests.Support;
using DocuMind.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace DocuMind.IntegrationTests;

/// <summary>
/// The behaviour every vector store must have. To test a new store, such as PgVectorVectorStore, add a subclass that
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

public sealed class SqliteVecVectorStoreTests : VectorStoreContractTests
{
    private TestApp _app = default!;

    protected override async Task<IVectorStore> CreateStoreAsync()
    {
        _app = await TestApp.CreateAsync();
        return _app.Vectors;
    }

    public override ValueTask DisposeAsync() => _app.DisposeAsync();

    /// <summary>Specific to a store that shares the application database: its writes join the caller's transaction.</summary>
    [Fact]
    public async Task Writes_join_the_callers_transaction_and_roll_back_with_it()
    {
        var kept = Record(Vector(1, 0, 0));
        await Store.UpsertAsync([kept]);

        await using (var db = await _app.Get<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            await Store.UpsertAsync([Record(Vector(0, 1, 0))], transaction.GetDbTransaction());
            await Store.DeleteByDocumentAsync(Owner, Doc, IndexRunScope.Only(Guid.NewGuid()), transaction.GetDbTransaction());
            Assert.Equal(2, await Store.CountByDocumentAsync(Owner, Doc) + 1); // not visible outside the transaction yet
            await transaction.RollbackAsync();
        }

        Assert.Equal([kept.ChunkId], (await SearchAsync(Vector(1, 1, 0))).Select(h => h.ChunkId));
    }

    [Fact]
    public async Task The_database_runs_in_wal_mode_with_the_extension_loaded_on_every_connection()
    {
        await using var db = await _app.Get<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();

        Assert.Equal("wal", await db.Database.SqlQueryRaw<string>("PRAGMA journal_mode").ToListAsync().ContinueWith(t => t.Result.Single()));
        Assert.StartsWith("v", (await db.Database.SqlQueryRaw<string>("SELECT vec_version() AS Value").ToListAsync()).Single());
    }
}
