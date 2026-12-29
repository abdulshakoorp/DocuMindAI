using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Common;
using DocuMind.Domain;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenAI;

namespace DocuMind.Infrastructure.Ai;

/// <summary>
/// Serves OpenAI, Azure OpenAI and OpenAI-compatible endpoints with one SDK. To add a provider with another protocol, return its
/// Microsoft.Extensions.AI client from here.
/// </summary>
internal sealed class OpenAiClientFactory : IAiClientFactory, IDisposable
{
    private readonly EndpointPolicy _policy;
    private readonly AiOptions _options;
    private readonly HttpClient _http;

    public OpenAiClientFactory(EndpointPolicy policy, IOptions<AiOptions> options, ILogger<OpenAiClientFactory> logger)
    {
        _policy = policy;
        _options = options.Value;
        _http = new HttpClient(new ProviderCallLogger(new SocketsHttpHandler
        {
            ConnectCallback = policy.ConnectAsync,
            AllowAutoRedirect = false, // a redirect could leave the allowed host
            UseProxy = false, // a proxy would resolve the host itself and bypass the address check
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        }, logger))
        {
            Timeout = Timeout.InfiniteTimeSpan, // the SDK applies NetworkTimeout, which suits streaming
        };
    }

    public string? ValidateEndpoint(AiProviderKind provider, string? endpoint) => _policy.Validate(provider, endpoint);

    public IChatClient CreateChatClient(AiConnection connection, string model) =>
        new TranslatingChatClient(CreateClient(connection).GetChatClient(model).AsIChatClient());

    public IEmbeddingGenerator<string, Embedding<float>> CreateEmbeddingGenerator(AiConnection connection, string model) =>
        new TranslatingEmbeddingGenerator(CreateClient(connection).GetEmbeddingClient(model).AsIEmbeddingGenerator());

    public async Task<IReadOnlyList<string>> ListModelsAsync(AiConnection connection, CancellationToken cancellationToken = default)
    {
        try
        {
            var models = await CreateClient(connection).GetOpenAIModelClient().GetModelsAsync(cancellationToken);
            return models.Value.Select(m => m.Id).Order(StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exception ex) when (ProviderErrors.Translate(ex, cancellationToken) is { } translated)
        {
            throw translated;
        }
    }

    private OpenAIClient CreateClient(AiConnection connection)
    {
        // Validated again on use: the allow-list may have been tightened since the endpoint was saved.
        var endpoint = _policy.Validate(connection.Provider, connection.Endpoint);
        var options = new OpenAIClientOptions
        {
            Transport = new HttpClientPipelineTransport(_http),
            NetworkTimeout = TimeSpan.FromSeconds(_options.TimeoutSeconds),
            RetryPolicy = new ClientRetryPolicy(_options.MaxRetries),
        };
        if (endpoint != null)
        {
            options.Endpoint = new Uri(endpoint);
        }
        return new OpenAIClient(new ApiKeyCredential(connection.ApiKey), options);
    }

    public void Dispose() => _http.Dispose();
}

internal static class ProviderErrors
{
    /// <summary>Maps SDK and network errors to safe messages. Returns null for errors that should pass through unchanged.</summary>
    /// <remarks>Response bodies are dropped on purpose: providers can echo parts of the API key or the prompt, which must not reach logs.</remarks>
    public static AiProviderException? Translate(Exception ex, CancellationToken ct)
    {
        for (var inner = ex; inner != null; inner = inner.InnerException)
        {
            if (inner is EndpointBlockedException)
            {
                return new AiProviderException(AiFailure.BlockedEndpoint, "The connection was blocked because this endpoint is not allowed or resolves to a private address.");
            }
        }
        return ex switch
        {
            AiProviderException => null,
            OperationCanceledException when ct.IsCancellationRequested => null,
            OperationCanceledException or TimeoutException => new AiProviderException(AiFailure.Timeout, "The AI provider took too long to respond."),
            AggregateException { InnerExceptions: [.., var last] } => Translate(last, ct) ?? new AiProviderException(AiFailure.Unavailable, "The AI provider could not be reached."),
            ClientResultException result => FromStatus(result),
            HttpRequestException or IOException or SocketException => new AiProviderException(AiFailure.Unavailable, "The AI provider could not be reached."),
            _ => null,
        };
    }

    private static AiProviderException FromStatus(ClientResultException ex) => ex.Status switch
    {
        401 or 403 => new(AiFailure.Authentication, $"The AI provider rejected the API key, or the key has no access to this model (HTTP {ex.Status})."),
        404 => new(AiFailure.ModelUnavailable, "The AI provider does not offer this model to your key, or the endpoint is wrong (HTTP 404)."),
        429 when ex.Message.Contains("insufficient_quota", StringComparison.OrdinalIgnoreCase) => new(AiFailure.QuotaExceeded, "Your quota or credit with the AI provider is used up."),
        429 => new(AiFailure.RateLimited, "The AI provider is limiting requests right now."),
        408 => new(AiFailure.Timeout, "The AI provider took too long to respond."),
        0 or >= 500 => new(AiFailure.Unavailable, $"The AI provider is having problems{(ex.Status > 0 ? $" (HTTP {ex.Status})" : "")}."),
        >= 300 and < 400 => new(AiFailure.BlockedEndpoint, "The endpoint redirected to another address, which is not allowed."),
        _ => new(AiFailure.InvalidRequest, $"The AI provider rejected the request (HTTP {ex.Status}). Check the model name, max tokens and temperature."),
    };
}

internal sealed class TranslatingChatClient(IChatClient inner) : DelegatingChatClient(inner)
{
    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        try
        {
            return await base.GetResponseAsync(messages, options, cancellationToken);
        }
        catch (Exception ex) when (ProviderErrors.Translate(ex, cancellationToken) is { } translated)
        {
            throw translated;
        }
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await using var updates = base.GetStreamingResponseAsync(messages, options, cancellationToken).GetAsyncEnumerator(cancellationToken);
        while (true)
        {
            try
            {
                if (!await updates.MoveNextAsync())
                {
                    break;
                }
            }
            catch (Exception ex) when (ProviderErrors.Translate(ex, cancellationToken) is { } translated)
            {
                throw translated;
            }
            yield return updates.Current;
        }
    }
}

internal sealed class TranslatingEmbeddingGenerator(IEmbeddingGenerator<string, Embedding<float>> inner) : DelegatingEmbeddingGenerator<string, Embedding<float>>(inner)
{
    public override async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        try
        {
            return await base.GenerateAsync(values, options, cancellationToken);
        }
        catch (Exception ex) when (ProviderErrors.Translate(ex, cancellationToken) is { } translated)
        {
            throw translated;
        }
    }
}
