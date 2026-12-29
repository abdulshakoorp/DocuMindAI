using System.Text.Json;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Common;
using Microsoft.Extensions.Options;

namespace DocuMind.Infrastructure.Cloud;

/// <summary>Google Drive. Google Docs have no file content of their own and are exported as Word documents.</summary>
internal sealed class GoogleDriveProvider(CloudHttp http, IOptions<CloudStorageOptions> options) : CloudStorageProvider(http, options.Value.GoogleDrive)
{
    private const string FileFields = "id,name,mimeType,size,md5Checksum,modifiedTime,capabilities/canDownload";
    private const string FolderType = "application/vnd.google-apps.folder";
    private const string DocumentType = "application/vnd.google-apps.document";
    private const string WordType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";

    public override string Key => "googledrive";
    public override string DisplayName => "Google Drive";
    protected override string AuthorizationEndpoint => "https://accounts.google.com/o/oauth2/v2/auth";
    protected override string TokenEndpoint => "https://oauth2.googleapis.com/token";
    protected override string Scope => "https://www.googleapis.com/auth/drive.readonly";
    protected override string EssentialScope => "/drive.readonly";

    // Without prompt=consent, Google issues a refresh token only the first time an account connects.
    protected override IEnumerable<KeyValuePair<string, string?>> AuthorizationExtras => [new("access_type", "offline"), new("prompt", "consent")];

    private string Drive => Http.Address("https://www.googleapis.com/drive/v3/");

    public override async Task<bool> RevokeAsync(string refreshToken, CancellationToken cancellationToken = default)
    {
        await Http.SendAsync(DisplayName, () => new HttpRequestMessage(HttpMethod.Post, Http.Address("https://oauth2.googleapis.com/revoke"))
        {
            Content = new FormUrlEncodedContent([KeyValuePair.Create("token", refreshToken)]),
        }, _ => null, retry: true, cancellationToken);
        return true;
    }

    public override async Task<string> GetAccountNameAsync(string accessToken, CancellationToken cancellationToken = default)
    {
        var about = await GetAsync($"{Drive}about?fields=user(displayName,emailAddress)", accessToken, cancellationToken);
        return about.Child("user")?.Text("emailAddress") ?? about.Child("user")?.Text("displayName") ?? DisplayName;
    }

    public override async Task<CloudPage> ListFolderAsync(string accessToken, string? folderId, string? page, CancellationToken cancellationToken = default)
    {
        var folder = (folderId ?? "root").Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal);
        var url = $"{Drive}files?q={Uri.EscapeDataString($"'{folder}' in parents and trashed = false")}&orderBy=folder,name&pageSize=200"
            + $"&fields=nextPageToken,files({FileFields})&supportsAllDrives=true&includeItemsFromAllDrives=true"
            + (page is null ? "" : $"&pageToken={Uri.EscapeDataString(page)}");
        var answer = await GetAsync(url, accessToken, cancellationToken);
        return new CloudPage(answer.Items("files").Select(ToItem).ToList(), answer.Text("nextPageToken"));
    }

    public override async Task<CloudItem> GetItemAsync(string accessToken, string itemId, CancellationToken cancellationToken = default) =>
        ToItem(await GetAsync($"{Drive}files/{Uri.EscapeDataString(itemId)}?fields={FileFields}&supportsAllDrives=true", accessToken, cancellationToken));

    public override Task<Stream> OpenReadAsync(string accessToken, CloudItem item, IProgress<long>? progress = null, CancellationToken cancellationToken = default)
    {
        // Only Google Docs have no size in this app: see ToItem.
        var file = $"{Drive}files/{Uri.EscapeDataString(item.Id)}";
        var url = item.SizeBytes is null ? $"{file}/export?mimeType={Uri.EscapeDataString(WordType)}" : $"{file}?alt=media&supportsAllDrives=true";
        return Http.OpenAsync(DisplayName, () => CloudHttp.Get(url, accessToken), TranslateError, progress, cancellationToken);
    }

    protected override CloudStorageException? TranslateError(CloudError error) => error.Code switch
    {
        "userRateLimitExceeded" or "rateLimitExceeded" or "dailyLimitExceeded" or "sharingRateLimitExceeded" =>
            new(CloudFailure.RateLimited, "Google Drive is limiting requests right now. Wait a minute and try again."),
        "insufficientPermissions" => new(CloudFailure.ReconnectNeeded, "Google Drive no longer accepts this connection. Connect it again in Settings."),
        "accessNotConfigured" => new(CloudFailure.Rejected, "The Google Drive API is not enabled for this server's Google project. An administrator has to enable it."),
        "exportSizeLimitExceeded" => new(CloudFailure.Rejected, "This Google Doc is too large to export. Google allows up to 10 MB."),
        _ => null,
    };

    private static CloudItem ToItem(JsonElement json)
    {
        var (id, name, type) = (json.Text("id") ?? "", json.Text("name") ?? "(no name)", json.Text("mimeType") ?? "");
        if (type == FolderType)
        {
            return new CloudItem(id, name, IsFolder: true);
        }
        var unavailable = json.Child("capabilities")?.Child("canDownload") is { ValueKind: JsonValueKind.False } ? "The owner does not allow downloads." : null;
        if (type == DocumentType)
        {
            // The checksum does not exist for Google Docs, and an export differs slightly every time. The time of the last edit tells changes apart.
            var wordName = name.EndsWith(".docx", StringComparison.OrdinalIgnoreCase) ? name : name + ".docx";
            return new CloudItem(id, wordName, IsFolder: false, SizeBytes: null, json.Text("modifiedTime"), unavailable);
        }
        if (type.StartsWith("application/vnd.google-apps.", StringComparison.Ordinal))
        {
            return new CloudItem(id, name, IsFolder: false, Unavailable: type.EndsWith(".shortcut", StringComparison.Ordinal)
                ? "This is a shortcut. Open the folder of the original file."
                : "Only Google Docs can be converted. Save this as a PDF in Google Drive to import it.");
        }
        return new CloudItem(id, name, IsFolder: false, json.Number("size") ?? 0, json.Text("md5Checksum") ?? json.Text("modifiedTime"), unavailable);
    }
}
