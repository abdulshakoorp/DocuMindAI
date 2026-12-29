using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.WebUtilities;

namespace DocuMind.FakeCloud;

/// <summary>
/// The parts of Microsoft Graph, Google Drive and Dropbox that DocuMind uses, including sign-in. The first path segment is the
/// host the request was meant for, which is how CloudStorage:TestServer addresses it.
/// </summary>
public static class FakeCloudApp
{
    public static WebApplication Build(string[] args, FakeCloudState cloud, string? url = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        var app = builder.Build();
        if (url != null)
        {
            app.Urls.Add(url);
        }

        app.Use(async (context, next) =>
        {
            context.Request.EnableBuffering();
            using var reader = new StreamReader(context.Request.Body, leaveOpen: true);
            var body = await reader.ReadToEndAsync();
            context.Request.Body.Position = 0;
            var parts = context.Request.Path.Value!.TrimStart('/').Split('/', 2);
            cloud.Requests.Enqueue(new FakeRequest(parts[0], parts.ElementAtOrDefault(1) ?? "", context.Request.QueryString.Value ?? "", context.Request.Headers.Authorization, body));
            await next();
        });

        foreach (var address in new[] { "/login.microsoftonline.com/{tenant}/oauth2/v2.0/authorize", "/accounts.google.com/o/oauth2/v2/auth", "/www.dropbox.com/oauth2/authorize" })
        {
            app.MapGet(address, (HttpContext context) => Consent(context, cloud));
        }
        foreach (var address in new[] { "/login.microsoftonline.com/{tenant}/oauth2/v2.0/token", "/oauth2.googleapis.com/token", "/api.dropboxapi.com/oauth2/token" })
        {
            app.MapPost(address, (Delegate)((HttpContext context) => TokenAsync(context, cloud)));
        }

        MapOneDrive(app, cloud);
        MapGoogleDrive(app, cloud);
        MapDropbox(app, cloud);
        return app;
    }

    /// <summary>The page where the user would sign in. Tests skip it by calling <see cref="Approve"/>.</summary>
    private static IResult Consent(HttpContext context, FakeCloudState cloud)
    {
        var query = context.Request.Query;
        var allow = Approve(cloud, context.Request.QueryString.Value!);
        var decline = QueryHelpers.AddQueryString(query["redirect_uri"]!, new Dictionary<string, string?> { ["state"] = query["state"], ["error"] = "access_denied" });
        return Results.Content($"""
            <!DOCTYPE html><html lang="en"><title>Stand-in sign-in</title>
            <body style="font-family: sans-serif; max-width: 32rem; margin: 4rem auto">
            <h1>Stand-in cloud service</h1><p>DocuMind asks for: {WebUtility.HtmlEncode(query["scope"])}</p>
            <p><a id="allow" href="{WebUtility.HtmlEncode(allow)}">Allow</a> &nbsp; <a id="decline" href="{WebUtility.HtmlEncode(decline)}">Decline</a></p></body></html>
            """, "text/html");
    }

    /// <summary>Does what a user does by agreeing: returns the address the browser is sent back to.</summary>
    public static string Approve(FakeCloudState cloud, string authorizationQuery)
    {
        var query = QueryHelpers.ParseQuery(authorizationQuery);
        if (query["client_id"] != FakeCloudState.ClientId || query["code_challenge_method"] != "S256" || query["response_type"] != "code")
        {
            throw new InvalidOperationException("The authorization request is not valid.");
        }
        var code = cloud.NewToken("code");
        cloud.Codes[code] = (query["code_challenge"]!, query["redirect_uri"]!);
        return QueryHelpers.AddQueryString(query["redirect_uri"]!, new Dictionary<string, string?> { ["state"] = query["state"], ["code"] = code });
    }

    private static async Task<IResult> TokenAsync(HttpContext context, FakeCloudState cloud)
    {
        var form = await context.Request.ReadFormAsync();
        if (form["client_id"] != FakeCloudState.ClientId || form["client_secret"] != FakeCloudState.ClientSecret)
        {
            return Results.Json(new { error = "invalid_client" }, statusCode: 401);
        }
        string? refresh = null;
        if (form["grant_type"] == "authorization_code")
        {
            var challenge = Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"].ToString())));
            if (!cloud.Codes.TryRemove(form["code"].ToString(), out var issued) || issued.Challenge != challenge || issued.RedirectUri != form["redirect_uri"])
            {
                return Results.Json(new { error = "invalid_grant" }, statusCode: 400);
            }
            refresh = cloud.NewToken("refresh");
        }
        else
        {
            var old = form["refresh_token"].ToString();
            if (!cloud.RefreshTokens.ContainsKey(old))
            {
                return Results.Json(new { error = "invalid_grant" }, statusCode: 400);
            }
            if (cloud.RotateRefreshTokens)
            {
                cloud.RefreshTokens.TryRemove(old, out _);
                refresh = cloud.NewToken("refresh");
            }
        }
        var access = cloud.NewToken("access");
        cloud.AccessTokens[access] = true;
        var answer = new JsonObject { ["access_token"] = access, ["token_type"] = "Bearer", ["expires_in"] = 3600 };
        if (refresh != null)
        {
            cloud.RefreshTokens[refresh] = true;
            answer["refresh_token"] = refresh;
        }
        if (cloud.GrantedScope != null)
        {
            answer["scope"] = cloud.GrantedScope;
        }
        return Results.Json(answer);
    }

    private static void MapOneDrive(WebApplication app, FakeCloudState cloud)
    {
        const string graph = "/graph.microsoft.com/v1.0/me";
        IResult Fail(int status, string code) => Results.Json(new { error = new { code, message = "Details that must not be shown." } }, statusCode: status);

        var api = app.MapGroup(graph).AddEndpointFilter(Guard(cloud, Fail));
        api.MapGet("", () => new { displayName = "Alice", mail = FakeCloudState.AccountName, userPrincipalName = "alice" });
        api.MapGet("/drive/root/children", (HttpContext context, int? skip) => List(context, null, skip ?? 0));
        api.MapGet("/drive/items/{id}/children", (HttpContext context, string id, int? skip) => cloud.Files.ContainsKey(id) ? List(context, id, skip ?? 0) : Fail(404, "itemNotFound"));
        api.MapGet("/drive/items/{id}", (string id) => cloud.Files.TryGetValue(id, out var file) ? Results.Json(Item(file)) : Fail(404, "itemNotFound"));
        api.MapGet("/drive/items/{id}/content", (HttpContext context, string id) => cloud.Files.TryGetValue(id, out var file)
            ? cloud.DirectDownloads ? Results.Bytes(file.Content, "application/octet-stream") : Results.Redirect(cloud.DownloadRedirect ?? $"{context.Request.Scheme}://{context.Request.Host}/my.microsoftpersonalcontent.com/download/{id}?tempauth=secret")
            : Fail(404, "itemNotFound"));
        // Like the real one, the download host rejects requests that carry an access token.
        app.MapGet("/my.microsoftpersonalcontent.com/download/{id}", (HttpContext context, string id) => context.Request.Headers.Authorization.Count > 0
            ? Task.FromResult(Results.StatusCode(401)) : SendAsync(context, cloud, cloud.Files[id].Content));

        IResult List(HttpContext context, string? parent, int skip)
        {
            var (files, more) = Page(cloud, parent, skip);
            var answer = new JsonObject { ["value"] = new JsonArray([.. files.Select(Item)]) };
            if (more)
            {
                answer["@odata.nextLink"] = $"{context.Request.Scheme}://{context.Request.Host}{context.Request.Path}?skip={skip + cloud.PageSize}";
            }
            return Results.Json(answer);
        }

        static JsonNode Item(FakeFile file) => file.IsFolder
            ? new JsonObject { ["id"] = file.Id, ["name"] = file.Name, ["folder"] = new JsonObject { ["childCount"] = 1 }, ["size"] = 10 }
            : new JsonObject { ["id"] = file.Id, ["name"] = file.Name, ["file"] = new JsonObject(), ["size"] = file.Content.Length, ["cTag"] = $"c{file.Revision}", ["eTag"] = Guid.NewGuid().ToString() };
    }

    private static void MapGoogleDrive(WebApplication app, FakeCloudState cloud)
    {
        const string word = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";
        IResult Fail(int status, string code) => Results.Json(new { error = new { code = status, message = "Details that must not be shown.", errors = new[] { new { reason = code } } } }, statusCode: status);

        var api = app.MapGroup("/www.googleapis.com/drive/v3").AddEndpointFilter(Guard(cloud, Fail));
        // As documented: "about" fails unless the wanted fields are named.
        api.MapGet("/about", (string? fields) => fields is null ? Fail(400, "required") : Results.Json(new { user = new { displayName = "Alice", emailAddress = FakeCloudState.AccountName } }));
        api.MapGet("/files", (string q, string? pageToken) =>
        {
            var parent = q.Split('\'')[1];
            var skip = int.Parse(pageToken ?? "0", System.Globalization.CultureInfo.InvariantCulture);
            var (files, more) = Page(cloud, parent == "root" ? null : parent, skip);
            var answer = new JsonObject { ["files"] = new JsonArray([.. files.Select(Item)]) };
            if (more)
            {
                answer["nextPageToken"] = $"{skip + cloud.PageSize}";
            }
            return Results.Json(answer);
        });
        api.MapGet("/files/{id}", async (HttpContext context, string id, string? alt) => !cloud.Files.TryGetValue(id, out var file) ? Fail(404, "notFound")
            : alt != "media" ? Results.Json(Item(file))
            : file.IsGoogleDoc ? Fail(403, "fileNotDownloadable")
            : await SendAsync(context, cloud, file.Content));
        api.MapGet("/files/{id}/export", async (HttpContext context, string id, string mimeType) => !cloud.Files.TryGetValue(id, out var file) ? Fail(404, "notFound")
            : !file.IsGoogleDoc || mimeType != word ? Fail(403, "fileNotExportable")
            : await SendAsync(context, cloud, file.Content));
        app.MapPost("/oauth2.googleapis.com/revoke", async (HttpContext context) =>
            cloud.RefreshTokens.TryRemove((await context.Request.ReadFormAsync())["token"].ToString(), out _) ? Results.Ok() : Fail(400, "invalid_token"));

        static JsonNode Item(FakeFile file)
        {
            var item = new JsonObject { ["id"] = file.Id, ["name"] = file.Name, ["capabilities"] = new JsonObject { ["canDownload"] = true } };
            if (file.IsFolder || file.IsGoogleDoc)
            {
                item["mimeType"] = file.IsFolder ? "application/vnd.google-apps.folder" : "application/vnd.google-apps.document";
                item["modifiedTime"] = $"2026-01-01T00:00:{file.Revision:00}Z";
                item["size"] = "1024"; // Google reports a size for documents, although it says nothing about the export
            }
            else
            {
                item["mimeType"] = file.Name.EndsWith(".gsheet", StringComparison.Ordinal) ? "application/vnd.google-apps.spreadsheet" : "application/octet-stream";
                item["size"] = $"{file.Content.Length}";
                item["md5Checksum"] = Convert.ToHexString(SHA256.HashData(file.Content));
            }
            return item;
        }
    }

    private static void MapDropbox(WebApplication app, FakeCloudState cloud)
    {
        IResult Fail(int status, string code) => Results.Json(new JsonObject { ["error_summary"] = code + "/..", ["error"] = new JsonObject { [".tag"] = code } }, statusCode: status);

        var api = app.MapGroup("/api.dropboxapi.com/2").AddEndpointFilter(Guard(cloud, Fail));
        api.MapPost("/users/get_current_account", () => new { email = FakeCloudState.AccountName });
        api.MapPost("/auth/token/revoke", () =>
        {
            cloud.RefreshTokens.Clear();
            cloud.AccessTokens.Clear();
            return Results.Ok();
        });
        api.MapPost("/files/list_folder", (JsonObject body) => List(body["path"]!.GetValue<string>(), 0));
        api.MapPost("/files/list_folder/continue", (JsonObject body) =>
        {
            var cursor = body["cursor"]!.GetValue<string>().Split('|');
            return List(cursor[0], int.Parse(cursor[1], System.Globalization.CultureInfo.InvariantCulture));
        });
        api.MapPost("/files/get_metadata", (JsonObject body) => Find(body["path"]!.GetValue<string>()) is { } file ? Results.Json(Item(file)) : Fail(409, "path/not_found"));
        app.MapPost("/content.dropboxapi.com/2/files/download", async (HttpContext context) =>
            Find(JsonNode.Parse(context.Request.Headers["Dropbox-API-Arg"].ToString())!["path"]!.GetValue<string>()) is { } file
                ? await SendAsync(context, cloud, file.Content) : Fail(409, "path/not_found")).AddEndpointFilter(Guard(cloud, Fail));

        FakeFile? Find(string id) => cloud.Files.GetValueOrDefault(id.Replace("id:", "", StringComparison.Ordinal));

        IResult List(string path, int skip)
        {
            var parent = path.Length == 0 ? null : path.Replace("id:", "", StringComparison.Ordinal);
            if (parent != null && !cloud.Files.ContainsKey(parent))
            {
                return Fail(409, "path/not_found");
            }
            var (files, more) = Page(cloud, parent, skip);
            return Results.Json(new JsonObject { ["entries"] = new JsonArray([.. files.Select(Item)]), ["has_more"] = more, ["cursor"] = $"{path}|{skip + cloud.PageSize}" });
        }

        static JsonNode Item(FakeFile file) => file.IsFolder
            ? new JsonObject { [".tag"] = "folder", ["id"] = "id:" + file.Id, ["name"] = file.Name }
            : new JsonObject { [".tag"] = "file", ["id"] = "id:" + file.Id, ["name"] = file.Name, ["size"] = file.Content.Length, ["rev"] = $"r{file.Revision}", ["is_downloadable"] = true };
    }

    /// <summary>Checks the access token and applies the trouble a test asked for.</summary>
    private static Func<EndpointFilterInvocationContext, EndpointFilterDelegate, ValueTask<object?>> Guard(FakeCloudState cloud, Func<int, string, IResult> fail) => async (context, next) =>
    {
        var token = context.HttpContext.Request.Headers.Authorization.ToString().Replace("Bearer ", "", StringComparison.Ordinal);
        if (!cloud.AccessTokens.ContainsKey(token))
        {
            return fail(401, "expired_access_token");
        }
        if (cloud.Trouble is { Count: > 0 } trouble)
        {
            cloud.Trouble = trouble with { Count = trouble.Count - 1 };
            context.HttpContext.Response.Headers.RetryAfter = $"{trouble.RetryAfterSeconds}";
            return fail(trouble.Status, "trouble");
        }
        return await next(context);
    };

    private static (List<FakeFile> Files, bool More) Page(FakeCloudState cloud, string? parent, int skip)
    {
        var all = cloud.Files.Values.Where(f => f.Parent == parent).OrderBy(f => f.Name, StringComparer.Ordinal).ToList();
        return (all.Skip(skip).Take(cloud.PageSize).ToList(), all.Count > skip + cloud.PageSize);
    }

    private static async Task<IResult> SendAsync(HttpContext context, FakeCloudState cloud, byte[] content)
    {
        if (!cloud.BreakDownloads)
        {
            return Results.Bytes(content, "application/octet-stream");
        }
        context.Response.ContentLength = content.Length;
        await context.Response.Body.WriteAsync(content.AsMemory(0, content.Length / 2));
        await context.Response.Body.FlushAsync();
        context.Abort();
        return Results.Empty;
    }
}
