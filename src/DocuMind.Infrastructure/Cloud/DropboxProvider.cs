using System.Net;
using System.Text;
using System.Text.Json;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Common;
using Microsoft.Extensions.Options;

namespace DocuMind.Infrastructure.Cloud;

internal sealed class DropboxProvider(CloudHttp http, IOptions<CloudStorageOptions> options) : CloudStorageProvider(http, options.Value.Dropbox)
{
    public override string Key => "dropbox";
    public override string DisplayName => "Dropbox";
    protected override string AuthorizationEndpoint => "https://www.dropbox.com/oauth2/authorize";
    protected override string TokenEndpoint => "https://api.dropboxapi.com/oauth2/token";
    protected override string Scope => "account_info.read files.metadata.read files.content.read";
    protected override string EssentialScope => "files.content.read";
    protected override IEnumerable<KeyValuePair<string, string?>> AuthorizationExtras => [new("token_access_type", "offline")];

    /// <summary>Dropbox revokes an access token together with the refresh token it came from.</summary>
    public override async Task<bool> RevokeAsync(string refreshToken, CancellationToken cancellationToken = default)
    {
        var token = (await RefreshAsync(refreshToken, cancellationToken)).AccessToken;
        await CallAsync("auth/token/revoke", token, null, cancellationToken);
        return true;
    }

    public override async Task<string> GetAccountNameAsync(string accessToken, CancellationToken cancellationToken = default) =>
        (await CallAsync("users/get_current_account", accessToken, null, cancellationToken)).Text("email") ?? DisplayName;

    public override async Task<CloudPage> ListFolderAsync(string accessToken, string? folderId, string? page, CancellationToken cancellationToken = default)
    {
        var answer = page is null
            ? await CallAsync("files/list_folder", accessToken, new { path = folderId ?? "", limit = 200 }, cancellationToken)
            : await CallAsync("files/list_folder/continue", accessToken, new { cursor = page }, cancellationToken);
        var items = answer.Items("entries").Where(e => e.Text(".tag") is "file" or "folder").Select(ToItem).ToList();
        return new CloudPage(items, answer.Child("has_more") is { ValueKind: JsonValueKind.True } ? answer.Text("cursor") : null);
    }

    public override async Task<CloudItem> GetItemAsync(string accessToken, string itemId, CancellationToken cancellationToken = default) =>
        ToItem(await CallAsync("files/get_metadata", accessToken, new { path = itemId }, cancellationToken));

    public override Task<Stream> OpenReadAsync(string accessToken, CloudItem item, IProgress<long>? progress = null, CancellationToken cancellationToken = default) =>
        Http.OpenAsync(DisplayName, () =>
        {
            var request = CloudHttp.Authorized(new HttpRequestMessage(HttpMethod.Post, Http.Address("https://content.dropboxapi.com/2/files/download")), accessToken);
            // The serializer escapes everything outside ASCII, which a header requires.
            request.Headers.Add("Dropbox-API-Arg", JsonSerializer.Serialize(new { path = item.Id }));
            return request;
        }, TranslateError, progress, cancellationToken);

    private Task<JsonElement> CallAsync(string method, string accessToken, object? body, CancellationToken ct) => Http.SendAsync(DisplayName, () =>
        CloudHttp.Authorized(new HttpRequestMessage(HttpMethod.Post, Http.Address($"https://api.dropboxapi.com/2/{method}"))
        {
            Content = body is null ? null : new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        }, accessToken), TranslateError, retry: true, ct);

    /// <summary>Dropbox answers 409 for every failure that concerns the file, with the reason in the code.</summary>
    protected override CloudStorageException? TranslateError(CloudError error) => error.Status != HttpStatusCode.Conflict ? null
        : error.Code.Contains("not_found", StringComparison.Ordinal)
            ? new(CloudFailure.NotFound, "The file or folder was not found in Dropbox. It may have been moved or deleted.")
        : error.Code.StartsWith("reset", StringComparison.Ordinal)
            ? new(CloudFailure.Rejected, "The folder has changed. Open it again.")
        : new(CloudFailure.NotPermitted, "Dropbox does not permit access to this file or folder.");

    private static CloudItem ToItem(JsonElement json)
    {
        var (id, name) = (json.Text("id") ?? "", json.Text("name") ?? "(no name)");
        return json.Text(".tag") == "folder"
            ? new CloudItem(id, name, IsFolder: true)
            : new CloudItem(id, name, IsFolder: false, json.Number("size"), json.Text("rev"),
                json.Child("is_downloadable") is { ValueKind: JsonValueKind.False } ? "This type of file cannot be downloaded from Dropbox." : null);
    }
}
