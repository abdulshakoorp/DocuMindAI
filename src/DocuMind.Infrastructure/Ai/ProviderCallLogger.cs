using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace DocuMind.Infrastructure.Ai;

/// <summary>
/// Records why the AI provider keeps users waiting. The SDK repeats failed requests by itself and reports only the last failure.
/// Never logs the address, headers or body, which can contain keys and document text.
/// </summary>
internal sealed class ProviderCallLogger(HttpMessageHandler inner, ILogger logger) : DelegatingHandler(inner)
{
    private static readonly TimeSpan Slow = TimeSpan.FromSeconds(10);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        var host = request.RequestUri?.Host;
        HttpResponseMessage response;
        try
        {
            response = await base.SendAsync(request, cancellationToken);
        }
        catch (Exception ex)
        {
            // Includes users pressing Stop, so this is not a warning. The error itself is handled and reported by the caller.
            logger.LogInformation("No response from AI provider {Host} after {ElapsedMs} ms ({Reason})", host, clock.ElapsedMilliseconds, ex.GetType().Name);
            throw;
        }
        if (!response.IsSuccessStatusCode)
        {
            var retry = response.Headers.RetryAfter;
            logger.LogWarning("AI provider {Host} answered HTTP {Status} after {ElapsedMs} ms and asked to wait {RetryAfter}. Temporary errors are retried",
                host, (int)response.StatusCode, clock.ElapsedMilliseconds, retry?.ToString() ?? "(not stated)");
        }
        else if (clock.Elapsed > Slow)
        {
            logger.LogWarning("AI provider {Host} took {ElapsedMs} ms to start its response", host, clock.ElapsedMilliseconds);
        }
        return response;
    }
}
