using DocuMind.Application.Cloud;
using DocuMind.Application.Common;
using DocuMind.Infrastructure.Cloud;
using DocuMind.Web.Services;
using Microsoft.Extensions.Options;

namespace DocuMind.Web.Endpoints;

/// <summary>Signing in at a cloud storage service. These are ordinary requests, because the browser leaves the app and comes back.</summary>
internal static class CloudStorageEndpoints
{
    public static void MapCloudStorageEndpoints(this IEndpointRouteBuilder app)
    {
        // A link rather than a form: the "form-action 'self'" policy would block a form that ends up at the service.
        app.MapGet("/cloud-storage/{service}/connect", Connect).RequireRateLimiting("cloud-sign-in");
        app.MapGet("/cloud-storage/{service}/callback", CompleteAsync).RequireRateLimiting("cloud-sign-in");
    }

    private static IResult Connect(string service, HttpContext context, CloudConnectionService connections, IOptions<CloudStorageOptions> options)
    {
        var publicUrl = options.Value.PublicUrl;
        var origin = string.IsNullOrEmpty(publicUrl) ? $"{context.Request.Scheme}://{context.Request.Host}" : publicUrl.TrimEnd('/');
        try
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Redirect(connections.Start(context.User.GetUserId(), service, $"{origin}/cloud-storage/{service}/callback"));
        }
        catch (AppException ex)
        {
            return BackToSettings(service, ex);
        }
    }

    private static async Task<IResult> CompleteAsync(string service, string? state, string? code, string? error, HttpContext context, CloudConnectionService connections, CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            await connections.CompleteAsync(context.User.GetUserId(), service, state, code, error, ct);
            return Results.LocalRedirect($"/settings?cloud={Uri.EscapeDataString(service)}&result=Connected");
        }
        catch (AppException ex)
        {
            return BackToSettings(service, ex);
        }
    }

    /// <summary>Only the kind of failure goes into the address. The page has its own words for it, so a crafted link cannot show a message.</summary>
    private static IResult BackToSettings(string service, AppException ex) =>
        Results.LocalRedirect($"/settings?cloud={Uri.EscapeDataString(service)}&result={(ex as CloudStorageException)?.Failure ?? CloudFailure.Rejected}");
}
