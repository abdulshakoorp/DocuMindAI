using System.Net;
using System.Net.Sockets;
using DocuMind.Application.Common;
using DocuMind.Domain;
using Microsoft.Extensions.Options;

namespace DocuMind.Infrastructure.Ai;

internal sealed class EndpointBlockedException(string host) : IOException($"Connections to {host} are blocked by the endpoint policy.");

/// <summary>
/// Prevents server-side request forgery. Endpoints are checked when saved, and the resolved address is checked again when the
/// socket connects, because DNS can return a different answer by then.
/// </summary>
internal sealed class EndpointPolicy(IOptionsMonitor<AiOptions> options)
{
    /// <returns>The normalised endpoint, or null for the provider's default.</returns>
    public string? Validate(AiProviderKind provider, string? endpoint)
    {
        if (endpoint is null)
        {
            return provider == AiProviderKind.OpenAI ? null : throw new ValidationException("Enter the endpoint URL of this provider.");
        }
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
        {
            throw new ValidationException("The endpoint must be a full URL, such as https://api.example.com/v1.");
        }
        if (uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
        {
            throw new ValidationException("The endpoint must not contain credentials, a query string or a fragment.");
        }
        if (!IsTrustedPrivate(uri.IdnHost, uri.Port))
        {
            if (uri.Scheme != "https")
            {
                throw new ValidationException("The endpoint must use HTTPS.");
            }
            if (uri.HostNameType is not UriHostNameType.Dns || !IsAllowed(uri.IdnHost, uri.Port))
            {
                throw new ValidationException($"The host {uri.Host} is not on the list of allowed AI providers. An administrator can add it to Ai:AllowedHosts.");
            }
        }
        // Azure serves its OpenAI-compatible API below this fixed path.
        return provider == AiProviderKind.AzureOpenAI ? $"{uri.GetLeftPart(UriPartial.Authority)}/openai/v1" : uri.AbsoluteUri.TrimEnd('/');
    }

    public ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken) =>
        ConnectAsync(context.DnsEndPoint, options.CurrentValue.EffectiveAllowedHosts, options.CurrentValue.TrustedPrivateHosts, cancellationToken);

    /// <summary>Connects to an allowed host at a public address, or to a trusted one at any address.</summary>
    internal static async ValueTask<Stream> ConnectAsync(DnsEndPoint endpoint, IEnumerable<string> allowedHosts, IEnumerable<string> trustedPrivateHosts, CancellationToken cancellationToken)
    {
        var (host, port) = (endpoint.Host, endpoint.Port);
        var trusted = IsTrustedPrivate(trustedPrivateHosts, host, port);
        if (!trusted && !Matches(allowedHosts, host, port))
        {
            throw new EndpointBlockedException(host);
        }
        return await ConnectAsync(host, port, trusted, cancellationToken);
    }

    /// <summary>Connects to any host at a public address, or to a trusted one at any address.</summary>
    internal static ValueTask<Stream> ConnectPublicAsync(DnsEndPoint endpoint, IEnumerable<string> trustedPrivateHosts, CancellationToken cancellationToken) =>
        ConnectAsync(endpoint.Host, endpoint.Port, IsTrustedPrivate(trustedPrivateHosts, endpoint.Host, endpoint.Port), cancellationToken);

    private static async ValueTask<Stream> ConnectAsync(string host, int port, bool trusted, CancellationToken cancellationToken)
    {
        var addresses = await Dns.GetHostAddressesAsync(host, cancellationToken);
        var usable = trusted ? addresses : addresses.Where(a => !IsPrivate(a)).ToArray();
        if (usable.Length == 0)
        {
            throw new EndpointBlockedException(host);
        }
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(usable, port, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private bool IsAllowed(string host, int port) => Matches(options.CurrentValue.EffectiveAllowedHosts, host, port);

    /// <summary>Whether one of the rules ("host", "*.host" or either with ":port") covers the host.</summary>
    internal static bool Matches(IEnumerable<string> rules, string host, int port) => rules.Any(rule =>
    {
        var separator = rule.LastIndexOf(':');
        var (ruleHost, rulePort) = separator > 0 && int.TryParse(rule[(separator + 1)..], out var p) ? (rule[..separator], p) : (rule, 443);
        return rulePort == port && (ruleHost.StartsWith("*.", StringComparison.Ordinal)
            ? host.EndsWith(ruleHost[1..], StringComparison.OrdinalIgnoreCase)
            : host.Equals(ruleHost, StringComparison.OrdinalIgnoreCase));
    });

    private bool IsTrustedPrivate(string host, int port) => IsTrustedPrivate(options.CurrentValue.TrustedPrivateHosts, host, port);

    internal static bool IsTrustedPrivate(IEnumerable<string> trusted, string host, int port) => trusted.Contains($"{host}:{port}", StringComparer.OrdinalIgnoreCase);

    internal static bool IsPrivate(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }
        var b = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            return b[0] is 0 or 10 or 127 or >= 224
                || (b[0] == 100 && b[1] is >= 64 and <= 127) // carrier-grade NAT, used by some metadata services
                || (b[0] == 169 && b[1] == 254) // link-local, including cloud metadata
                || (b[0] == 172 && b[1] is >= 16 and <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 192 && b[1] == 0 && b[2] is 0 or 2)
                || (b[0] == 198 && b[1] is 18 or 19);
        }
        // Only global unicast (2000::/3) is acceptable, minus the ranges that embed an IPv4 address.
        return (b[0] & 0xE0) != 0x20 || (b[0] == 0x20 && b[1] == 0x02) || (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0 && b[3] == 0);
    }
}
