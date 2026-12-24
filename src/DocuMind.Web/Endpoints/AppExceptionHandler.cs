using DocuMind.Application.Common;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;

namespace DocuMind.Web.Endpoints;

/// <summary>Turns exceptions from API endpoints into problem responses. Only messages written for users are passed on.</summary>
internal sealed class AppExceptionHandler(IProblemDetailsService problems) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken cancellationToken)
    {
        // By now the request path has been rewritten to the error page, so the original one is read from the feature.
        var path = context.Features.Get<IExceptionHandlerPathFeature>()?.Path ?? context.Request.Path.Value;
        if (path?.StartsWith("/api/", StringComparison.OrdinalIgnoreCase) != true)
        {
            return false; // pages use the error page
        }
        var (status, detail) = exception switch
        {
            NotFoundException e => (StatusCodes.Status404NotFound, e.Message),
            ValidationException e => (StatusCodes.Status400BadRequest, e.Message),
            ConflictException e => (StatusCodes.Status409Conflict, e.Message),
            RateLimitedException e => (StatusCodes.Status429TooManyRequests, e.Message),
            AppException e => (StatusCodes.Status400BadRequest, e.Message),
            AntiforgeryValidationException => (StatusCodes.Status400BadRequest, "Your session has expired. Reload the page and try again."),
            BadHttpRequestException e => (e.StatusCode, e.StatusCode == StatusCodes.Status413PayloadTooLarge ? "The file is too large." : "The request could not be read."),
            UnauthorizedAccessException => (StatusCodes.Status401Unauthorized, "Sign in to continue."),
            _ => (StatusCodes.Status500InternalServerError, "Something went wrong. Try again."),
        };
        context.Response.StatusCode = status;
        return await problems.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = context,
            ProblemDetails = new ProblemDetails { Status = status, Detail = detail },
        });
    }
}
