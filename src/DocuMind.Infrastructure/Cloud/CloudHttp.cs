using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;
using DocuMind.Application.Common;
using DocuMind.Infrastructure.Ai;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DocuMind.Infrastructure.Cloud;

/// <summary>An unsuccessful answer: its status and the error code from the body, without any other content.</summary>
internal sealed record CloudError(HttpStatusCode Status, string Code);

/// <summary>
/// Sends requests to cloud storage services. Only allowed hosts are contacted, redirects never carry the access token, and
/// failures become messages without addresses, tokens or file names.
/// </summary>
internal sealed class CloudHttp : IDisposable
{
    private const int MaxRedirects = 5;
    private const int MaxRetries = 2;
    private static readonly TimeSpan LongestRetryWait = TimeSpan.FromSeconds(10);

    private readonly CloudStorageOptions _options;
    private readonly ILogger<CloudHttp> _logger;
    private readonly HttpClient _http;
    private readonly Uri? _testServer;
    private readonly string[] _trusted;

    public CloudHttp(IOptions<CloudStorageOptions> options, ILogger<CloudHttp> logger)
    {
        _options = options.Value;
        _logger = logger;
        _testServer = string.IsNullOrEmpty(_options.TestServer) ? null : new Uri(_options.TestServer);
        _trusted = _testServer is null ? [] : [$"{_testServer.Host}:{_testServer.Port}"];
        _http = new HttpClient(new SocketsHttpHandler
        {
            ConnectCallback = (context, ct) => EndpointPolicy.ConnectAsync(context.DnsEndPoint, _options.EffectiveAllowedHosts, _trusted, ct),
            AllowAutoRedirect = false, // followed below, after checking the target
            UseProxy = false, // a proxy would resolve the host itself and bypass the address check
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        })
        {
            Timeout = Timeout.InfiniteTimeSpan, // applied per step, because a large file may take long as a whole
        };
    }

    private TimeSpan Patience => TimeSpan.FromSeconds(_options.TimeoutSeconds);

    /// <summary>The address to use for a real one, which differs only when a test server is configured.</summary>
    public string Address(string url) => _testServer is null ? url : $"{_testServer.AbsoluteUri.TrimEnd('/')}/{url[(url.IndexOf("://", StringComparison.Ordinal) + 3)..]}";

    /// <summary>Sends a request and reads the JSON answer. Requests that change nothing may be retried.</summary>
    public async Task<JsonElement> SendAsync(string service, Func<HttpRequestMessage> create, Func<CloudError, CloudStorageException?> translate, bool retry, CancellationToken ct)
    {
        using var response = await SendCheckedAsync(service, create, translate, retry, ct);
        return await GuardAsync(service, async token =>
        {
            var body = await response.Content.ReadAsByteArrayAsync(token);
            if (body.Length == 0)
            {
                return default; // some calls, such as revoking a token, have nothing to say
            }
            using var json = JsonDocument.Parse(body);
            return json.RootElement.Clone();
        }, ct);
    }

    /// <summary>Opens a file. The stream reports interruptions as readable failures.</summary>
    public async Task<Stream> OpenAsync(string service, Func<HttpRequestMessage> create, Func<CloudError, CloudStorageException?> translate, IProgress<long>? progress, CancellationToken ct)
    {
        var response = await SendCheckedAsync(service, create, translate, retry: true, ct);
        try
        {
            return new CloudReadStream(await response.Content.ReadAsStreamAsync(ct), response, Patience, progress, (ex, token) => Translate(service, ex, token));
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private async Task<HttpResponseMessage> SendCheckedAsync(string service, Func<HttpRequestMessage> create, Func<CloudError, CloudStorageException?> translate, bool retry, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var response = await GuardAsync(service, token => FollowAsync(create(), token), ct);
            if (response.IsSuccessStatusCode)
            {
                return response;
            }
            using (response)
            {
                var error = new CloudError(response.StatusCode, await ReadErrorCodeAsync(response, ct));
                var failure = translate(error) ?? Default(service, error);
                var wait = RetryAfter(response) ?? TimeSpan.FromSeconds(0.5 * Math.Pow(2, attempt));
                if (retry && attempt < MaxRetries && failure.Failure is CloudFailure.RateLimited or CloudFailure.Unavailable && wait <= LongestRetryWait)
                {
                    await Task.Delay(wait, ct);
                    continue;
                }
                _logger.LogWarning("Cloud storage service {Service} answered {Status} {Code}", service, (int)error.Status, error.Code);
                throw failure.Failure == CloudFailure.RateLimited && RetryAfter(response) is { } later
                    ? new CloudStorageException(CloudFailure.RateLimited, $"{service} is limiting requests right now. Try again in {Math.Max(1, Math.Ceiling(later.TotalMinutes)):0} min.")
                    : failure;
            }
        }
    }

    private async Task<HttpResponseMessage> FollowAsync(HttpRequestMessage request, CancellationToken ct)
    {
        for (var hop = 0; ; hop++)
        {
            CheckAllowed(request.RequestUri!);
            HttpResponseMessage response;
            using (request)
            {
                response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            }
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) || response.Headers.Location is not { } location)
            {
                return response;
            }
            var target = new Uri(request.RequestUri!, location);
            response.Dispose();
            if (hop == MaxRedirects)
            {
                throw new HttpRequestException("Too many redirects.");
            }
            // A new request: the target is pre-authenticated and must not see the access token.
            request = new HttpRequestMessage(HttpMethod.Get, target);
        }
    }

    private void CheckAllowed(Uri uri)
    {
        var trusted = EndpointPolicy.Matches(_trusted, uri.IdnHost, uri.Port);
        if (!trusted && (uri.Scheme != Uri.UriSchemeHttps || !EndpointPolicy.Matches(_options.EffectiveAllowedHosts, uri.IdnHost, uri.Port)))
        {
            throw new EndpointBlockedException(uri.Host);
        }
    }

    private async Task<T> GuardAsync<T>(string service, Func<CancellationToken, Task<T>> action, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Patience);
        try
        {
            return await action(limit.Token);
        }
        catch (Exception ex) when (Translate(service, ex, ct) is { } translated)
        {
            throw translated;
        }
    }

    private CloudStorageException? Translate(string service, Exception ex, CancellationToken ct)
    {
        for (var inner = ex; inner != null; inner = inner.InnerException)
        {
            if (inner is EndpointBlockedException)
            {
                // The host only, never the address: the path of a download address is a secret.
                _logger.LogWarning("Cloud storage service {Service}: {Reason} Add the host to CloudStorage:AllowedHosts if it is legitimate.", service, inner.Message);
                return new CloudStorageException(CloudFailure.Rejected, $"{service} sent the download to an address that is not allowed on this server.");
            }
        }
        return ex switch
        {
            CloudStorageException => null,
            OperationCanceledException when ct.IsCancellationRequested => null,
            OperationCanceledException or TimeoutException => new(CloudFailure.Timeout, $"{service} took too long to respond. Try again."),
            HttpRequestException or IOException or SocketException => new(CloudFailure.Unavailable, $"The connection to {service} failed or was interrupted. Try again."),
            JsonException => new(CloudFailure.Unavailable, $"{service} sent an answer that could not be read. Try again."),
            _ => null,
        };
    }

    private static CloudStorageException Default(string service, CloudError error) => (int)error.Status switch
    {
        401 => new(CloudFailure.ReconnectNeeded, $"{service} no longer accepts this connection. Connect it again in Settings."),
        403 => new(CloudFailure.NotPermitted, $"{service} does not permit access to this file or folder."),
        404 or 410 => new(CloudFailure.NotFound, $"The file or folder was not found in {service}. It may have been moved or deleted."),
        408 => new(CloudFailure.Timeout, $"{service} took too long to respond. Try again."),
        429 => new(CloudFailure.RateLimited, $"{service} is limiting requests right now. Wait a minute and try again."),
        >= 500 => new(CloudFailure.Unavailable, $"{service} is having problems (HTTP {(int)error.Status}). Try again later."),
        _ => new(CloudFailure.Rejected, $"{service} rejected the request (HTTP {(int)error.Status})."),
    };

    private static TimeSpan? RetryAfter(HttpResponseMessage response) => response.Headers.RetryAfter switch
    {
        { Delta: { } delta } => delta,
        { Date: { } date } => date - DateTimeOffset.UtcNow is { Ticks: > 0 } wait ? wait : TimeSpan.Zero,
        _ => null,
    };

    /// <summary>Finds the short error code. The rest of the body is dropped, because it can repeat what was sent.</summary>
    private static async Task<string> ReadErrorCodeAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(10));
            await response.Content.LoadIntoBufferAsync(64 * 1024, limit.Token);
            using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(limit.Token), cancellationToken: limit.Token);
            var root = json.RootElement;
            var code = root.Text("error_summary") // Dropbox
                ?? root.Child("error")?.Child("errors")?.First()?.Text("reason") // Google Drive
                ?? root.Child("error")?.Text("code") // Microsoft Graph
                ?? root.Text("error"); // every token endpoint
            return new string((code ?? "").Where(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '/' or '-').Take(80).ToArray());
        }
        catch (Exception ex) when (ex is JsonException or HttpRequestException or IOException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return "";
        }
    }

    public static HttpRequestMessage Get(string url, string accessToken) => Authorized(new HttpRequestMessage(HttpMethod.Get, url), accessToken);

    public static HttpRequestMessage Authorized(HttpRequestMessage request, string accessToken)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return request;
    }

    public void Dispose() => _http.Dispose();
}

/// <summary>Reads optional JSON values without exceptions, because services leave out what does not apply.</summary>
internal static class JsonReading
{
    public static JsonElement? Child(this JsonElement json, string name) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value : null;

    public static JsonElement? First(this JsonElement json) => json.ValueKind == JsonValueKind.Array && json.GetArrayLength() > 0 ? json[0] : null;

    public static string? Text(this JsonElement json, string name) => json.Child(name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    /// <summary>Google sends 64-bit numbers as text.</summary>
    public static long? Number(this JsonElement json, string name) => json.Child(name) switch
    {
        { ValueKind: JsonValueKind.Number } value when value.TryGetInt64(out var number) => number,
        { ValueKind: JsonValueKind.String } value when long.TryParse(value.GetString(), System.Globalization.CultureInfo.InvariantCulture, out var number) => number,
        _ => null,
    };

    public static IEnumerable<JsonElement> Items(this JsonElement json, string name) => json.Child(name) is { ValueKind: JsonValueKind.Array } list ? list.EnumerateArray() : [];
}

/// <summary>A download in progress. Gives up when the service stops sending, and turns network errors into readable failures.</summary>
internal sealed class CloudReadStream(Stream inner, HttpResponseMessage response, TimeSpan patience, IProgress<long>? progress,
    Func<Exception, CancellationToken, CloudStorageException?> translate) : Stream
{
    private long _total;

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(patience);
        try
        {
            var read = await inner.ReadAsync(buffer, limit.Token);
            if (read > 0)
            {
                _total += read;
                progress?.Report(_total);
            }
            return read;
        }
        catch (Exception ex) when (translate(ex, cancellationToken) is { } translated)
        {
            throw translated;
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("Read asynchronously.");

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
            response.Dispose();
        }
        base.Dispose(disposing);
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
