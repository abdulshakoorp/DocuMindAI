using System.Net;
using System.Net.Sockets;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Ai;
using DocuMind.Application.Common;
using DocuMind.Application.Usage;
using DocuMind.Domain;
using DocuMind.FakeOpenAI;
using DocuMind.IntegrationTests.Support;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace DocuMind.IntegrationTests;

/// <summary>
/// The production OpenAI adapter, talking HTTP to a local server that implements the parts of the OpenAI API DocuMind uses.
/// Nothing here calls a real provider.
/// </summary>
public sealed class OpenAiAdapterTests : IAsyncLifetime
{
    private WebApplication _server = default!;
    private TestApp _app = default!;
    private string _endpoint = "";

    public async ValueTask InitializeAsync()
    {
        _server = FakeOpenAiApp.Build([], "http://127.0.0.1:0");
        await _server.StartAsync();
        var port = new Uri(_server.Urls.Single()).Port;
        _endpoint = $"http://127.0.0.1:{port}/v1";
        _app = await TestApp.CreateAsync(fakeProvider: false,
            ("Ai:TrustedPrivateHosts:0", $"127.0.0.1:{port}"), ("Ai:AllowedHosts:0", "api.openai.com"), ("Ai:AllowedHosts:1", $"localhost:{port}"),
            ("Ai:TimeoutSeconds", "5"), ("Ai:MaxRetries", "0"));
    }

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        await _server.DisposeAsync();
    }

    private ProviderInput Input(string key = "sk-test-1234567890abcd", string chat = FakeAi.ChatModel) => new()
    {
        Name = "Local", Provider = AiProviderKind.OpenAICompatible, Endpoint = _endpoint, ApiKey = key, ChatModel = chat, EmbeddingModel = FakeAi.EmbeddingModel,
    };

    [Fact]
    public async Task A_document_is_indexed_and_a_question_answered_over_http()
    {
        var userId = await _app.CreateUserAsync(withAi: false);
        await _app.Providers.SaveAsync(userId, Input());
        var kb = await _app.CreateKnowledgeBaseAsync(userId);
        await _app.UploadAsync(userId, kb, "handbook.md", Sample.Handbook);
        await _app.RunJobsAsync();

        var (answer, events) = await _app.AskAsync(userId, kb, "How is overtime paid?");

        Assert.Equal(DocumentStatus.Completed, (await _app.Documents.ListAsync(userId, kb)).Single().Status);
        Assert.StartsWith("Overtime is paid at 1.5 times", answer.Content);
        Assert.Single(answer.Citations);
        Assert.True(events.OfType<DocuMind.Application.Chat.ChatToken>().Count() > 5, "server-sent events arrive one by one");

        // Token counts come from the provider's own usage report.
        var report = await _app.Get<UsageService>().GetReportAsync(userId, 1);
        Assert.False(report.HasEstimates);
        Assert.All(report.Rows, r => Assert.True(r.InputTokens > 0 && r.FailedCalls == 0));
        Assert.True(report.Rows.Single(r => r.Operation == AiOperation.Chat).OutputTokens > 0);
    }

    [Fact]
    public async Task Test_connection_checks_chat_and_embeddings_and_lists_models()
    {
        var userId = await _app.CreateUserAsync(withAi: false);
        var saved = await _app.Providers.SaveAsync(userId, Input());

        var tested = await _app.Providers.TestAsync(userId, saved.Id);

        Assert.Equal((CapabilityStatus.Working, CapabilityStatus.Working), (tested.ChatStatus, tested.EmbeddingStatus));
        Assert.Equal([FakeAi.ChatModel, FakeAi.EmbeddingModel], await _app.Providers.ListModelsAsync(userId, saved.Id));
    }

    [Fact]
    public async Task A_rejected_key_and_an_unknown_model_are_reported_in_plain_words()
    {
        var userId = await _app.CreateUserAsync(withAi: false);
        var badKey = await _app.Providers.SaveAsync(userId, Input(key: FakeOpenAiApp.InvalidKey));
        var badModel = await _app.Providers.SaveAsync(userId, Input(chat: "no-such-model"));

        var keyResult = await _app.Providers.TestAsync(userId, badKey.Id);
        var modelResult = await _app.Providers.TestAsync(userId, badModel.Id);

        Assert.Equal((CapabilityStatus.Failed, CapabilityStatus.Failed), (keyResult.ChatStatus, keyResult.EmbeddingStatus));
        Assert.Contains("API key", keyResult.LastTestMessage);
        Assert.DoesNotContain("sk-invalid", keyResult.LastTestMessage);
        Assert.Equal((CapabilityStatus.Failed, CapabilityStatus.Working), (modelResult.ChatStatus, modelResult.EmbeddingStatus));
        Assert.Contains("model", modelResult.LastTestMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Provider_errors_are_classified()
    {
        var factory = _app.Get<IAiClientFactory>();

        var rejected = await Assert.ThrowsAsync<AiProviderException>(() =>
            factory.CreateEmbeddingGenerator(new AiConnection(AiProviderKind.OpenAICompatible, _endpoint, FakeOpenAiApp.InvalidKey), FakeAi.EmbeddingModel).GenerateAsync(["text"]));
        var missing = await Assert.ThrowsAsync<AiProviderException>(() =>
            factory.CreateChatClient(new AiConnection(AiProviderKind.OpenAICompatible, _endpoint, "sk-test-1234567890abcd"), "no-such-model").GetResponseAsync("Hello"));

        Assert.Equal((AiFailure.Authentication, false), (rejected.Failure, rejected.IsTransient));
        Assert.Equal(AiFailure.ModelUnavailable, missing.Failure);
    }

    [Theory]
    [InlineData("http://127.0.0.1:1/v1", "HTTPS")]                       // loopback that was not explicitly trusted
    [InlineData("https://169.254.169.254/latest/meta-data", "not on the list")] // cloud metadata service
    [InlineData("https://10.0.0.5/v1", "not on the list")]
    [InlineData("https://[::1]/v1", "not on the list")]
    [InlineData("https://internal.example/v1", "not on the list")]
    [InlineData("https://api.openai.com.evil.example/v1", "not on the list")]
    [InlineData("https://user:pass@api.openai.com/v1", "credentials")]
    [InlineData("file:///etc/passwd", "full URL")]
    public async Task Endpoints_that_could_reach_internal_systems_cannot_be_saved(string endpoint, string expected)
    {
        var userId = await _app.CreateUserAsync(withAi: false);
        var input = Input();
        input.Endpoint = endpoint;

        var error = await Assert.ThrowsAsync<ValidationException>(() => _app.Providers.SaveAsync(userId, input));

        Assert.Contains(expected, error.Message);
        Assert.Empty(await _app.Providers.ListAsync(userId));
    }

    [Fact]
    public async Task An_allowed_host_name_that_resolves_to_a_private_address_is_blocked_when_connecting()
    {
        // "localhost" is on the allow-list in this test, as a stand-in for a public name whose DNS record points inwards.
        var connection = new AiConnection(AiProviderKind.OpenAICompatible, _endpoint.Replace("http://127.0.0.1", "https://localhost"), "sk-test-1234567890abcd");

        var error = await Assert.ThrowsAsync<AiProviderException>(() =>
            _app.Get<IAiClientFactory>().CreateEmbeddingGenerator(connection, FakeAi.EmbeddingModel).GenerateAsync(["text"]));

        Assert.Equal(AiFailure.BlockedEndpoint, error.Failure);
    }

    [Fact]
    public async Task Waits_demanded_by_the_provider_are_logged_without_keys_or_text()
    {
        await using var busy = WebApplication.CreateSlimBuilder().Build();
        busy.Urls.Add("http://127.0.0.1:0");
        busy.Run(context =>
        {
            context.Response.StatusCode = 429;
            context.Response.Headers.RetryAfter = "1";
            return context.Response.WriteAsync("limit reached for sk-test-1234567890abcd");
        });
        await busy.StartAsync(TestContext.Current.CancellationToken);
        var port = new Uri(busy.Urls.Single()).Port;
        await using var app = await TestApp.CreateAsync(fakeProvider: false, ("Ai:TrustedPrivateHosts:0", $"127.0.0.1:{port}"), ("Ai:MaxRetries", "1"));
        using var log = new LogCollector();
        app.Get<ILoggerFactory>().AddProvider(log);
        var connection = new AiConnection(AiProviderKind.OpenAICompatible, $"http://127.0.0.1:{port}/v1", "sk-test-1234567890abcd");

        var error = await Assert.ThrowsAsync<AiProviderException>(() =>
            app.Get<IAiClientFactory>().CreateChatClient(connection, FakeAi.ChatModel).GetResponseAsync("private words"));

        Assert.Equal(AiFailure.RateLimited, error.Failure);
        var waits = log.Lines.Where(l => l.Contains("HTTP 429", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, waits.Count); // the request and its automatic repetition
        Assert.All(waits, l => Assert.Contains("asked to wait 1", l));
        Assert.DoesNotContain(log.Lines, l => l.Contains("sk-test", StringComparison.Ordinal) || l.Contains("private words", StringComparison.Ordinal));
    }

    private sealed class LogCollector : ILoggerProvider, ILogger
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Enqueue(formatter(state, exception) + exception);

        public void Dispose()
        {
        }
    }

    [Fact]
    public async Task A_provider_that_never_answers_times_out()
    {
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        var port = ((IPEndPoint)silent.LocalEndpoint).Port;
        await using var app = await TestApp.CreateAsync(fakeProvider: false, ("Ai:TrustedPrivateHosts:0", $"127.0.0.1:{port}"), ("Ai:TimeoutSeconds", "5"), ("Ai:MaxRetries", "0"));
        var connection = new AiConnection(AiProviderKind.OpenAICompatible, $"http://127.0.0.1:{port}/v1", "sk-test-1234567890abcd");

        var error = await Assert.ThrowsAsync<AiProviderException>(() =>
            app.Get<IAiClientFactory>().CreateEmbeddingGenerator(connection, FakeAi.EmbeddingModel).GenerateAsync(["text"]));

        Assert.Equal((AiFailure.Timeout, true), (error.Failure, error.IsTransient));
    }
}
