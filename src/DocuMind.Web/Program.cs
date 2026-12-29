using System.Diagnostics;
using System.Threading.RateLimiting;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Common;
using DocuMind.Infrastructure;
using DocuMind.Infrastructure.Identity;
using DocuMind.Infrastructure.Persistence;
using DocuMind.Web.Components;
using DocuMind.Web.Endpoints;
using DocuMind.Web.Services;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Serilog;
using Serilog.Context;

if (args.Contains("--health-check"))
{
    // For the container health check: the runtime image has no curl. Asks the running instance and exits.
    var port = Environment.GetEnvironmentVariable("ASPNETCORE_HTTP_PORTS")?.Split(';')[0] ?? "8080";
    using var probe = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
    try
    {
        using var response = await probe.GetAsync($"http://127.0.0.1:{port}/health/ready");
        return response.IsSuccessStatusCode ? 0 : 1;
    }
    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
    {
        return 1;
    }
}

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDocuMind(builder.Configuration);
builder.Services.AddDocuMindLogging("web");
if (builder.Configuration.GetValue($"{ProcessingOptions.Section}:{nameof(ProcessingOptions.RunInWebProcess)}", true))
{
    builder.Services.AddDocumentProcessing();
}
builder.Services.AddEmail();
builder.Services.AddCloudStorage();
builder.Services.AddMemoryCache();
builder.Services.AddScoped<PasswordResetService>();
builder.Services.AddHostedService<DemoSeeder>();
builder.Services.AddOptions<RateLimitOptions>().BindConfiguration(RateLimitOptions.Section).ValidateDataAnnotations().ValidateOnStart();
builder.Services.AddOptions<AuthOptions>().BindConfiguration(AuthOptions.Section);

builder.Services.AddRazorComponents().AddInteractiveServerComponents(options => options.DetailedErrors = builder.Environment.IsDevelopment());
builder.Services.AddCascadingAuthenticationState();
builder.Services.AddScoped<AuthenticationStateProvider, RevalidatingAuthenticationStateProvider>();
builder.Services.AddScoped<UiState>();
builder.Services.AddSingleton<MarkdownRenderer>();

builder.Services.AddAuthentication(IdentityConstants.ApplicationScheme).AddIdentityCookies();
builder.Services.AddIdentityCore<ApplicationUser>(options =>
    {
        options.User.RequireUniqueEmail = true;
        // Length matters more than character classes.
        options.Password.RequiredLength = 12;
        options.Password.RequireNonAlphanumeric = false;
        options.Password.RequireUppercase = false;
        options.Password.RequireDigit = false;
        options.Lockout.MaxFailedAccessAttempts = 5;
        options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(10);
    })
    .AddEntityFrameworkStores<AppDbContext>()
    .AddSignInManager()
    .AddDefaultTokenProviders();
builder.Services.ConfigureApplicationCookie(options =>
{
    options.Cookie.Name = "documind.auth";
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.LoginPath = "/account/login";
    options.AccessDeniedPath = "/account/login";
    options.ExpireTimeSpan = TimeSpan.FromDays(14);
    options.SlidingExpiration = true;
    // API calls get a status code, not a redirect to an HTML page.
    options.Events.OnRedirectToLogin = context =>
    {
        if (context.Request.Path.StartsWithSegments("/api"))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        }
        else
        {
            context.Response.Redirect(context.RedirectUri);
        }
        return Task.CompletedTask;
    };
});
builder.Services.Configure<SecurityStampValidatorOptions>(options => options.ValidationInterval = TimeSpan.FromMinutes(5));
// Password reset links are the only tokens this app issues.
builder.Services.Configure<DataProtectionTokenProviderOptions>(options => options.TokenLifespan = PasswordResetService.LinkLifetime);

// Everything requires a signed-in user unless it explicitly allows anonymous access.
builder.Services.AddAuthorizationBuilder().SetFallbackPolicy(new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
builder.Services.AddAntiforgery(options =>
{
    options.HeaderName = DocumentEndpoints.CsrfHeader;
    options.Cookie.Name = "documind.csrf";
});
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<AppExceptionHandler>();

builder.Services.AddRateLimiter(limiter =>
{
    limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    static string Caller(HttpContext context) =>
        context.User.Identity?.IsAuthenticated == true ? context.User.GetUserId().ToString() : context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    static RateLimitOptions Limits(HttpContext context) => context.RequestServices.GetRequiredService<IOptions<RateLimitOptions>>().Value;

    limiter.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context => RateLimitPartition.GetFixedWindowLimiter(Caller(context),
        _ => new FixedWindowRateLimiterOptions { PermitLimit = Limits(context).RequestsPerMinute, Window = TimeSpan.FromMinutes(1) }));

    // Slows down password guessing. Identity's account lockout is the second line of defence.
    limiter.AddPolicy("auth", context => HttpMethods.IsPost(context.Request.Method)
        ? RateLimitPartition.GetFixedWindowLimiter($"auth:{context.Connection.RemoteIpAddress}",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = Limits(context).SignInAttemptsPerMinute, Window = TimeSpan.FromMinutes(1) })
        : RateLimitPartition.GetNoLimiter("auth:read"));
    limiter.AddPolicy("cloud-sign-in", context => RateLimitPartition.GetFixedWindowLimiter($"cloud:{Caller(context)}",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = Limits(context).SignInAttemptsPerMinute * 2, Window = TimeSpan.FromMinutes(1) }));
    limiter.AddPolicy("upload", context => RateLimitPartition.GetFixedWindowLimiter($"upload:{Caller(context)}",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = Limits(context).UploadsPerMinute, Window = TimeSpan.FromMinutes(1) }));
});

var app = builder.Build();

if (args.Contains("--import-sqlite"))
{
    // One-off move from SQLite to an empty SQL Server database. The web server is not started.
    try
    {
        foreach (var (table, rows) in await app.Services.ImportSqliteAsync())
        {
            Console.WriteLine($"{table,-30} {rows,8}");
        }
        Console.WriteLine("Import complete. The SQLite database was not changed.");
        return 0;
    }
    catch (InvalidOperationException ex)
    {
        Console.Error.WriteLine($"Nothing was imported. {ex.Message}");
        return 1;
    }
}

// First in line, so that every response carries the security headers, error responses included, and every log line the correlation id.
app.Use(async (context, next) =>
{
    var correlationId = Activity.Current?.TraceId.ToString() ?? context.TraceIdentifier;
    context.Response.OnStarting(() =>
    {
        // Set as the response starts: the error handler clears any header that was set earlier.
        var headers = context.Response.Headers;
        headers.XContentTypeOptions = "nosniff";
        headers.XFrameOptions = "DENY";
        headers["Referrer-Policy"] = "no-referrer";
        headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
        headers["Cross-Origin-Opener-Policy"] = "same-origin";
        headers["X-Correlation-ID"] = correlationId;
        if (headers.ContentSecurityPolicy.Count == 0)
        {
            // No inline scripts or styles anywhere in the app, so injected markup cannot run even if sanitising failed.
            headers.ContentSecurityPolicy = "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; connect-src 'self'; " +
                "object-src 'none'; base-uri 'self'; form-action 'self'; frame-ancestors 'none'";
        }
        return Task.CompletedTask;
    });

    using (LogContext.PushProperty("CorrelationId", correlationId))
    {
        await next();
    }
});

// Outside the error handler, so that the status it logs is the one the caller received.
app.UseSerilogRequestLogging();
app.UseExceptionHandler("/error", createScopeForErrors: true);
if (!app.Environment.IsDevelopment())
{
    app.UseHsts();
    app.UseHttpsRedirection();
}
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.Use((context, next) =>
{
    // The "not found" page is for people browsing. API calls and form posts keep their bare status code.
    var browsing = HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method);
    if ((!browsing || context.Request.Path.StartsWithSegments("/api")) && context.Features.Get<IStatusCodePagesFeature>() is { } pages)
    {
        pages.Enabled = false;
    }
    return next(context);
});

app.UseAuthentication();
app.UseRateLimiter();
app.UseAuthorization();
app.UseAntiforgery();

app.MapStaticAssets().AllowAnonymous();
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false }).AllowAnonymous();
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") }).AllowAnonymous();
app.MapDocumentEndpoints();
app.MapCloudStorageEndpoints();
app.MapPost("/account/logout", async (HttpContext context, IAntiforgery antiforgery, SignInManager<ApplicationUser> signIn, IAuditLog audit) =>
{
    if (!await antiforgery.IsRequestValidAsync(context))
    {
        return Results.BadRequest();
    }
    audit.Record("user.signed-out", context.User.GetUserId());
    await signIn.SignOutAsync();
    return Results.LocalRedirect("/account/login");
}).DisableAntiforgery();
// The framework's own frame-ancestors header is turned off because the stricter policy above already covers it.
app.MapRazorComponents<App>().AddInteractiveServerRenderMode(options => options.ContentSecurityFrameAncestorsPolicy = null);

await app.RunAsync();
return 0;

public partial class Program;
