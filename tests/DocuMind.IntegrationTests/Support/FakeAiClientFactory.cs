using System.Runtime.CompilerServices;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Common;
using DocuMind.Domain;
using DocuMind.FakeOpenAI;
using Microsoft.Extensions.AI;

namespace DocuMind.IntegrationTests.Support;

/// <summary>An AI provider that runs in memory. Tests can script its replies and failures, and inspect what it was sent.</summary>
public sealed class FakeAiClientFactory : IAiClientFactory
{
    public const string InvalidKey = "sk-invalid-0000000000";

    private int _embeddingCalls;

    /// <summary>Every prompt sent to the chat model.</summary>
    public List<IReadOnlyList<ChatMessage>> ChatRequests { get; } = [];

    /// <summary>Overrides the chat reply. Receives the system and the last user message.</summary>
    public Func<string, string, string>? Reply { get; set; }

    /// <summary>Called before each embedding request with its 1-based number. Return an exception to fail that request.</summary>
    public Func<int, Exception?>? EmbeddingFailure { get; set; }

    /// <summary>Awaited before each chat reply. Receives the system message. Lets a test hold an answer back.</summary>
    public Func<string, Task>? BeforeReply { get; set; }

    public Exception? ChatFailure { get; set; }
    public TimeSpan TokenDelay { get; set; }
    public bool ReportUsage { get; set; } = true;
    public int EmbeddingCalls => _embeddingCalls;
    public int EmbeddedTexts { get; private set; }

    public string? ValidateEndpoint(AiProviderKind provider, string? endpoint) => endpoint;

    public IChatClient CreateChatClient(AiConnection connection, string model) => new ChatClient(this, connection);

    public IEmbeddingGenerator<string, Embedding<float>> CreateEmbeddingGenerator(AiConnection connection, string model) => new EmbeddingGenerator(this, connection);

    public Task<IReadOnlyList<string>> ListModelsAsync(AiConnection connection, CancellationToken cancellationToken = default)
    {
        CheckKey(connection);
        return Task.FromResult<IReadOnlyList<string>>([FakeAi.ChatModel, FakeAi.EmbeddingModel]);
    }

    private static void CheckKey(AiConnection connection)
    {
        if (connection.ApiKey == InvalidKey)
        {
            throw new AiProviderException(AiFailure.Authentication, "The AI provider rejected the API key, or the key has no access to this model (HTTP 401).");
        }
    }

    private sealed class ChatClient(FakeAiClientFactory owner, AiConnection connection) : IChatClient
    {
        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var text = "";
            await foreach (var update in GetStreamingResponseAsync(messages, options, cancellationToken))
            {
                text += update.Text;
            }
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, text));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            CheckKey(connection);
            var list = messages.ToList();
            lock (owner.ChatRequests)
            {
                owner.ChatRequests.Add(list);
            }
            if (owner.ChatFailure is { } failure)
            {
                throw failure;
            }
            if (owner.BeforeReply is { } wait)
            {
                await wait(list[0].Text).WaitAsync(cancellationToken);
            }
            var reply = (owner.Reply ?? FakeAi.Reply)(list[0].Text, list[^1].Text);
            foreach (var word in reply.Split(' '))
            {
                if (owner.TokenDelay > TimeSpan.Zero)
                {
                    await Task.Delay(owner.TokenDelay, cancellationToken);
                }
                cancellationToken.ThrowIfCancellationRequested();
                yield return new ChatResponseUpdate(ChatRole.Assistant, word + " ");
            }
            if (owner.ReportUsage)
            {
                yield return new ChatResponseUpdate { Contents = [new UsageContent(new UsageDetails { InputTokenCount = 120, OutputTokenCount = 30 })] };
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class EmbeddingGenerator(FakeAiClientFactory owner, AiConnection connection) : IEmbeddingGenerator<string, Embedding<float>>
    {
        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
        {
            CheckKey(connection);
            cancellationToken.ThrowIfCancellationRequested();
            var call = Interlocked.Increment(ref owner._embeddingCalls);
            if (owner.EmbeddingFailure?.Invoke(call) is { } failure)
            {
                throw failure;
            }
            var inputs = values.ToList();
            lock (owner.ChatRequests)
            {
                owner.EmbeddedTexts += inputs.Count;
            }
            var result = new GeneratedEmbeddings<Embedding<float>>(inputs.Select(v => new Embedding<float>(FakeAi.Embed(v))));
            if (owner.ReportUsage)
            {
                result.Usage = new UsageDetails { InputTokenCount = inputs.Sum(v => v.Length / 4 + 1) };
            }
            return Task.FromResult(result);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
