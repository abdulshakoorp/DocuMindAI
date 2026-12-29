using System.Text;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Ai;
using DocuMind.Application.Chat;
using DocuMind.Application.Documents;
using DocuMind.Application.Ingestion;
using DocuMind.Application.KnowledgeBases;
using DocuMind.Domain;
using DocuMind.FakeOpenAI;
using DocuMind.Infrastructure;
using DocuMind.Infrastructure.Identity;
using DocuMind.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace DocuMind.IntegrationTests.Support;

public sealed class ManualTime : TimeProvider
{
    private DateTimeOffset _now = DateTimeOffset.UtcNow;

    /// <summary>Moves forward a little on every reading, as a real clock does, so that records get distinct timestamps.</summary>
    public override DateTimeOffset GetUtcNow()
    {
        lock (this)
        {
            return _now += TimeSpan.FromMilliseconds(1);
        }
    }

    public void Advance(TimeSpan by)
    {
        lock (this)
        {
            _now += by;
        }
    }
}

/// <summary>
/// The real application and infrastructure services on a throw-away database (see <see cref="TestDatabase"/>). Only the AI provider is
/// replaced. Background jobs run when a test calls <see cref="RunJobsAsync"/>, which keeps tests deterministic.
/// </summary>
public sealed class TestApp : IAsyncDisposable
{
    private readonly ServiceProvider _services;

    private readonly TestDatabase _database;

    private TestApp(ServiceProvider services, string root, TestDatabase database)
    {
        _services = services;
        _database = database;
        Root = root;
    }

    public string Root { get; }
    public FakeAiClientFactory Ai => (FakeAiClientFactory)Get<IAiClientFactory>();
    public ManualTime Time => (ManualTime)Get<TimeProvider>();
    public IVectorStore Vectors => Get<IVectorStore>();
    public DocumentService Documents => Get<DocumentService>();
    public KnowledgeBaseService KnowledgeBases => Get<KnowledgeBaseService>();
    public ChatService Chat => Get<ChatService>();
    public ConversationService Conversations => Get<ConversationService>();
    public ProviderSettingsService Providers => Get<ProviderSettingsService>();
    public JobQueue Queue => Get<JobQueue>();

    public T Get<T>() where T : notnull => _services.GetRequiredService<T>();

    public static Task<TestApp> CreateAsync(params (string Key, string Value)[] settings) => CreateAsync(fakeProvider: true, settings);

    /// <summary>With <paramref name="fakeProvider"/> false, the real OpenAI adapter and endpoint policy are used.</summary>
    public static async Task<TestApp> CreateAsync(bool fakeProvider, params (string Key, string Value)[] settings)
    {
        var root = Path.Combine(Path.GetTempPath(), "documind-tests", Guid.NewGuid().ToString("N"));
        var values = new Dictionary<string, string?>
        {
            ["Storage:RootPath"] = root,
            ["Processing:RetryBaseSeconds"] = "0",
            ["Processing:LeaseSeconds"] = "60",
            ["Uploads:MaxFileSizeMb"] = "5",
        };
        foreach (var (key, value) in settings)
        {
            values[key] = value;
        }
        var database = values.TryGetValue("Database:Provider", out var provider) && provider == "SqlServer" ? TestDatabase.SqlServer()
            : provider is null ? TestDatabase.Default() : TestDatabase.Sqlite;
        foreach (var (key, value) in database.Settings)
        {
            values[key] = value;
        }
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLogging();
        services.AddSingleton<IHostEnvironment>(new TestEnvironment(root));
        services.AddSingleton<TimeProvider>(new ManualTime());
        services.AddDocuMind(configuration);
        services.AddCloudStorage();
        if (fakeProvider)
        {
            services.RemoveAll<IAiClientFactory>();
            services.AddSingleton<IAiClientFactory>(new FakeAiClientFactory());
        }

        var built = services.BuildServiceProvider();
        foreach (var service in built.GetServices<IHostedService>().OfType<IHostedLifecycleService>())
        {
            await service.StartingAsync(CancellationToken.None); // applies migrations and checks the vector store
        }
        return new TestApp(built, root, database);
    }

    public async Task<Guid> CreateUserAsync(string name = "alice", bool withAi = true)
    {
        await using var db = await Get<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        var email = $"{name}-{Guid.NewGuid():N}@example.test";
        var user = new ApplicationUser { Id = Guid.NewGuid(), UserName = email, NormalizedUserName = email.ToUpperInvariant(), Email = email, SecurityStamp = Guid.NewGuid().ToString() };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        if (withAi)
        {
            await Providers.SaveAsync(user.Id, new ProviderInput { Name = "Test", ApiKey = "sk-test-1234567890abcd", ChatModel = FakeAi.ChatModel, EmbeddingModel = FakeAi.EmbeddingModel });
        }
        return user.Id;
    }

    public Task<Guid> CreateKnowledgeBaseAsync(Guid userId, string name = "Handbook") => KnowledgeBases.SaveAsync(userId, null, name, null);

    public Task<DocumentView> UploadAsync(Guid userId, Guid knowledgeBaseId, string fileName, string text, Guid? replace = null) =>
        UploadAsync(userId, knowledgeBaseId, fileName, Encoding.UTF8.GetBytes(text), replace);

    public Task<DocumentView> UploadAsync(Guid userId, Guid knowledgeBaseId, string fileName, byte[] content, Guid? replace = null) =>
        Documents.UploadAsync(userId, knowledgeBaseId, fileName, new MemoryStream(content), replace);

    /// <summary>Does what the background worker does, until the queue is empty.</summary>
    public async Task<int> RunJobsAsync(int max = 50)
    {
        var processed = 0;
        while (processed < max && await Queue.ClaimNextAsync($"test:{Guid.NewGuid():N}", CancellationToken.None) is { } lease)
        {
            await Get<DocumentProcessor>().ProcessAsync(lease, CancellationToken.None);
            processed++;
        }
        return processed;
    }

    /// <summary>Creates a user with one knowledge base that contains one processed document.</summary>
    public async Task<(Guid UserId, Guid KnowledgeBaseId, DocumentView Document)> SeedAsync(string fileName, string text, string user = "alice")
    {
        var userId = await CreateUserAsync(user);
        var knowledgeBaseId = await CreateKnowledgeBaseAsync(userId);
        var document = await UploadAsync(userId, knowledgeBaseId, fileName, text);
        await RunJobsAsync();
        return (userId, knowledgeBaseId, await Documents.GetAsync(userId, document.Id));
    }

    public async Task<(MessageView Answer, List<ChatEvent> Events)> AskAsync(Guid userId, Guid knowledgeBaseId, string question, Guid? conversationId = null,
        bool allowGeneralKnowledge = false, CancellationToken stop = default)
    {
        var events = new List<ChatEvent>();
        await foreach (var item in Chat.SendAsync(userId, new ChatRequest(conversationId, [knowledgeBaseId], allowGeneralKnowledge, question), stop))
        {
            events.Add(item);
        }
        return (events.OfType<ChatCompleted>().Single().Message, events);
    }

    public async Task<T> QueryAsync<T>(Func<AppDbContext, Task<T>> query)
    {
        await using var db = await Get<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        return await query(db);
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        await _database.ReleaseAsync();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
            // Left for the operating system's temp cleanup.
        }
    }

    private sealed class TestEnvironment(string root) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";
        public string ApplicationName { get; set; } = "DocuMind.Tests";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}

public static class Sample
{
    public const string Handbook = """
        # Employee Handbook

        ## 2 Overtime

        Overtime is paid at 1.5 times the normal hourly rate for hours beyond 40 in a week. Overtime must be approved by the line manager.

        ## 3 Public holidays

        Employees who work on a public holiday are paid at 2.5 times the normal hourly rate and receive a day off in lieu.

        ## 4 Annual leave

        Full-time employees receive 25 days of paid annual leave per calendar year.
        """;
}
