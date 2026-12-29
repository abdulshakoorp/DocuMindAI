using DocuMind.Application.Common;
using DocuMind.Application.Documents;
using DocuMind.Web.Services;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace DocuMind.Web.Endpoints;

internal static class DocumentEndpoints
{
    public const string CsrfHeader = "X-CSRF-TOKEN";

    public static void MapDocumentEndpoints(this IEndpointRouteBuilder app)
    {
        // Antiforgery is validated inside the handler, from the header, so the framework never buffers the form.
        app.MapPost("/api/knowledge-bases/{knowledgeBaseId:guid}/documents", UploadAsync).DisableAntiforgery().RequireRateLimiting("upload");
        app.MapGet("/api/documents/{documentId:guid}/content", DownloadAsync);
    }

    /// <summary>Receives one file per request and streams it to storage without holding it in memory.</summary>
    private static async Task<IResult> UploadAsync(Guid knowledgeBaseId, Guid? replace, HttpContext context, DocumentService documents, IAntiforgery antiforgery,
        IOptions<UploadOptions> options, CancellationToken ct)
    {
        if (!context.Request.Headers.ContainsKey(CsrfHeader))
        {
            throw new AntiforgeryValidationException("The antiforgery header is missing.");
        }
        await antiforgery.ValidateRequestAsync(context);

        if (!MediaTypeHeaderValue.TryParse(context.Request.ContentType, out var contentType)
            || !contentType.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase)
            || HeaderUtilities.RemoveQuotes(contentType.Boundary).Value is not { Length: > 0 and <= 100 } boundary)
        {
            return Results.Problem("Send the file as multipart/form-data.", statusCode: StatusCodes.Status415UnsupportedMediaType);
        }
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        {
            limit.MaxRequestBodySize = options.Value.MaxFileSizeBytes + 64 * 1024;
        }

        var reader = new MultipartReader(boundary, context.Request.Body);
        while (await reader.ReadNextSectionAsync(ct) is { } section)
        {
            if (ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition) && disposition.IsFileDisposition())
            {
                var fileName = disposition.FileNameStar.HasValue ? disposition.FileNameStar.Value : disposition.FileName.Value;
                var document = await documents.UploadAsync(context.User.GetUserId(), knowledgeBaseId, fileName, section.Body, replace, ct: ct);
                return Results.Ok(new { document.Id, document.Name });
            }
        }
        throw new ValidationException("No file was received.");
    }

    private static async Task<IResult> DownloadAsync(Guid documentId, int? version, bool? download, HttpContext context, DocumentService documents, CancellationToken ct)
    {
        var content = await documents.OpenAsync(context.User.GetUserId(), documentId, version, ct);

        // Only PDFs are shown in the browser. Everything else is downloaded, so uploaded content can never run in this site's origin.
        var inline = download != true && content.Format == "PDF";
        context.Response.Headers.CacheControl = "private, no-store";
        context.Response.Headers.ContentSecurityPolicy = inline ? "frame-ancestors 'none'" : "sandbox; default-src 'none'";
        context.Response.Headers.ContentDisposition = new ContentDispositionHeaderValue(inline ? "inline" : "attachment") { FileNameStar = content.FileName }.ToString();
        return Results.Stream(content.Stream, content.ContentType, enableRangeProcessing: true);
    }
}
