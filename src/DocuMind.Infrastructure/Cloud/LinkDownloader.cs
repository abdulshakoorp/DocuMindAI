using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Net.Sockets;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Common;
using DocuMind.Infrastructure.Ai;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ValidationException = DocuMind.Application.Common.ValidationException;

namespace DocuMind.Infrastructure.Cloud;

public sealed class LinkImportOptions
{
    public const string Section = "LinkImport";

    public bool Enabled { get; set; } = true;

    /// <summary>Websites that files may come from ("host" or "*.host"). Empty means every public website.</summary>
    public List<string> AllowedHosts { get; set; } = [];

    /// <summary>"host:port" entries that may be private addresses and plain HTTP, such as a file server on the local network.</summary>
    public List<string> TrustedPrivateHosts { get; set; } = [];

    /// <summary>Longest wait for an answer, and for the next piece of a file while it is downloading.</summary>
    [Range(1, 600)]
    public int TimeoutSeconds { get; set; } = 60;
}

/// <summary>
/// Users choose the address, so this must not become a way into the server's own network: only HTTPS on the standard port, only public
/// addresses, checked when the connection is made and again for every redirect. Addresses are never logged, because they can contain keys.
/// </summary>
internal sealed class LinkDownloader : ILinkDownloader, IDisposable
{
    private const int MaxRedirects = 5;

    /// <summary>Links from these open a page with a sign-in or a preview, never the file.</summary>
    private static readonly string[] SharingHosts = ["1drv.ms", "onedrive.live.com", "*.sharepoint.com", "drive.google.com", "docs.google.com"];

    private static readonly Dictionary<string, string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["application/pdf"] = ".pdf",
        ["application/vnd.openxmlformats-officedocument.wordprocessingml.document"] = ".docx",
        ["text/markdown"] = ".md",
        ["text/plain"] = ".txt",
    };

    private readonly LinkImportOptions _options;
    private readonly ILogger<LinkDownloader> _logger;
    private readonly HttpClient _http;

    public LinkDownloader(IOptions<LinkImportOptions> options, ILogger<LinkDownloader> logger)
    {
        _options = options.Value;
        _logger = logger;
        _http = new HttpClient(new SocketsHttpHandler
        {
            ConnectCallback = (context, ct) => EndpointPolicy.ConnectPublicAsync(context.DnsEndPoint, _options.TrustedPrivateHosts, ct),
            AllowAutoRedirect = false, // followed below, after checking the target
            UseProxy = false, // a proxy would resolve the host itself and bypass the address check
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(1),
        })
        {
            Timeout = Timeout.InfiniteTimeSpan, // applied per step, because a large file may take long as a whole
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("DocuMind"); // some websites refuse requests without one
    }

    public bool IsEnabled => _options.Enabled;

    private TimeSpan Patience => TimeSpan.FromSeconds(_options.TimeoutSeconds);

    public async Task<LinkedFile> OpenAsync(Uri address, IProgress<long>? progress = null, CancellationToken cancellationToken = default)
    {
        if (!IsEnabled)
        {
            throw new CloudStorageException(CloudFailure.NotConfigured, "Importing from links is switched off on this server.");
        }
        if (EndpointPolicy.Matches(SharingHosts, address.IdnHost, 443))
        {
            throw new ValidationException("This is a sharing link, which opens a page and not the file. Use \"Import from cloud\", or download the file and upload it here.");
        }

        var (response, final) = await FollowAsync(address, cancellationToken);
        try
        {
            if (!response.IsSuccessStatusCode)
            {
                throw Refused(response.StatusCode);
            }
            var type = response.Content.Headers.ContentType?.MediaType;
            if (type is "text/html" or "application/xhtml+xml")
            {
                throw new ValidationException("This link opens a web page, not a file. Use the address of the file itself.");
            }
            var content = new CloudReadStream(await response.Content.ReadAsStreamAsync(cancellationToken), response, Patience, progress, Translate);
            return new LinkedFile(content, FileName(response, address, final, type), response.Content.Headers.ContentLength);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private async Task<(HttpResponseMessage Response, Uri Address)> FollowAsync(Uri address, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Patience);
        try
        {
            for (var hop = 0; hop <= MaxRedirects; hop++)
            {
                CheckAllowed(address);
                using var request = new HttpRequestMessage(HttpMethod.Get, address);
                var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
                if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) || response.Headers.Location is not { } location)
                {
                    return (response, address);
                }
                response.Dispose();
                address = new Uri(address, location);
            }
            throw new CloudStorageException(CloudFailure.Rejected, "The link redirects too many times.");
        }
        catch (Exception ex) when (Translate(ex, ct) is { } translated)
        {
            throw translated;
        }
    }

    private void CheckAllowed(Uri address)
    {
        if (EndpointPolicy.IsTrustedPrivate(_options.TrustedPrivateHosts, address.IdnHost, address.Port) && address.Scheme is "http" or "https")
        {
            return;
        }
        if (address.Scheme != Uri.UriSchemeHttps || address.Port != 443 || address.UserInfo.Length > 0
            || (_options.AllowedHosts.Count > 0 && !EndpointPolicy.Matches(_options.AllowedHosts, address.IdnHost, 443)))
        {
            throw new EndpointBlockedException(address.Host);
        }
    }

    private CloudStorageException? Translate(Exception ex, CancellationToken ct)
    {
        for (var inner = ex; inner != null; inner = inner.InnerException)
        {
            if (inner is EndpointBlockedException)
            {
                // The same words for every reason, so that the answer says nothing about the server's network.
                _logger.LogWarning("A link import was refused because its address is not allowed");
                return new CloudStorageException(CloudFailure.Rejected, "This address cannot be used. Links must start with https:// and lead to a website this server allows.");
            }
        }
        return ex switch
        {
            CloudStorageException => null,
            OperationCanceledException when ct.IsCancellationRequested => null,
            OperationCanceledException or TimeoutException => new(CloudFailure.Timeout, "The website took too long to respond. Try again."),
            HttpRequestException or IOException or SocketException => new(CloudFailure.Unavailable, "The connection to the website failed or was interrupted. Check the link and try again."),
            _ => null,
        };
    }

    private static CloudStorageException Refused(HttpStatusCode status) => (int)status switch
    {
        401 or 403 => new(CloudFailure.NotPermitted, "The website does not allow this download without signing in. Download the file yourself and upload it here."),
        404 or 410 => new(CloudFailure.NotFound, "There is no file at this address."),
        429 => new(CloudFailure.RateLimited, "The website is limiting requests right now. Try again later."),
        >= 500 => new(CloudFailure.Unavailable, $"The website is having problems (HTTP {(int)status}). Try again later."),
        _ => new(CloudFailure.Rejected, $"The website refused the download (HTTP {(int)status})."),
    };

    /// <summary>The name the website gives, or else the last part of an address, with an extension that fits the content.</summary>
    private static string FileName(HttpResponseMessage response, Uri address, Uri final, string? type)
    {
        var given = response.Content.Headers.ContentDisposition is { } disposition ? disposition.FileNameStar ?? disposition.FileName?.Trim('"') : null;
        var names = new[] { given, LastPart(address), LastPart(final) }.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n!).ToList();
        var expected = type is null ? null : Extensions.GetValueOrDefault(type);
        // Text types are vague: a Markdown file is often sent as plain text, so any existing extension wins.
        return names.FirstOrDefault(n => Path.GetExtension(n).Length > 1 && (expected is null or ".txt" or ".md" || Path.GetExtension(n).Equals(expected, StringComparison.OrdinalIgnoreCase)))
            ?? (names.FirstOrDefault() ?? "document") + expected;
    }

    private static string LastPart(Uri address) => Uri.UnescapeDataString(address.Segments[^1].Trim('/'));

    public void Dispose() => _http.Dispose();
}
