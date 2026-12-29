using System.Text.Json;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Common;
using Microsoft.Extensions.Options;

namespace DocuMind.Infrastructure.Cloud;

/// <summary>OneDrive, personal and for work, through Microsoft Graph.</summary>
internal sealed class OneDriveProvider(CloudHttp http, IOptions<CloudStorageOptions> options) : CloudStorageProvider(http, options.Value.OneDrive)
{
    private const string Fields = "$select=id,name,size,file,folder,package,remoteItem,cTag,eTag";

    public override string Key => "onedrive";
    public override string DisplayName => "OneDrive";
    protected override string AuthorizationEndpoint => $"https://login.microsoftonline.com/{options.Value.OneDrive.Tenant}/oauth2/v2.0/authorize";
    protected override string TokenEndpoint => $"https://login.microsoftonline.com/{options.Value.OneDrive.Tenant}/oauth2/v2.0/token";
    protected override string Scope => "offline_access User.Read Files.Read";
    protected override string EssentialScope => "Files.Read";
    protected override IEnumerable<KeyValuePair<string, string?>> AuthorizationExtras => [new("response_mode", "query"), new("prompt", "select_account")];

    private string Graph => Http.Address("https://graph.microsoft.com/v1.0/");

    /// <summary>Microsoft can only end all sessions of an account at once, which would sign the user out everywhere.</summary>
    public override Task<bool> RevokeAsync(string refreshToken, CancellationToken cancellationToken = default) => Task.FromResult(false);

    public override async Task<string> GetAccountNameAsync(string accessToken, CancellationToken cancellationToken = default)
    {
        var me = await GetAsync($"{Graph}me?$select=displayName,mail,userPrincipalName", accessToken, cancellationToken);
        return me.Text("mail") ?? me.Text("userPrincipalName") ?? me.Text("displayName") ?? DisplayName;
    }

    public override async Task<CloudPage> ListFolderAsync(string accessToken, string? folderId, string? page, CancellationToken cancellationToken = default)
    {
        // The service supplies the full address of the next page, which must still be its own.
        if (page != null && !page.StartsWith(Graph, StringComparison.OrdinalIgnoreCase))
        {
            throw new CloudStorageException(CloudFailure.Rejected, "The next page could not be loaded. Open the folder again.");
        }
        var folder = folderId is null ? "root" : $"items/{Uri.EscapeDataString(folderId)}";
        var answer = await GetAsync(page ?? $"{Graph}me/drive/{folder}/children?{Fields}&$top=200", accessToken, cancellationToken);
        return new CloudPage(answer.Items("value").Select(ToItem).ToList(), answer.Text("@odata.nextLink"));
    }

    public override async Task<CloudItem> GetItemAsync(string accessToken, string itemId, CancellationToken cancellationToken = default) =>
        ToItem(await GetAsync($"{Graph}me/drive/items/{Uri.EscapeDataString(itemId)}?{Fields}", accessToken, cancellationToken));

    public override Task<Stream> OpenReadAsync(string accessToken, CloudItem item, IProgress<long>? progress = null, CancellationToken cancellationToken = default) =>
        Http.OpenAsync(DisplayName, () => CloudHttp.Get($"{Graph}me/drive/items/{Uri.EscapeDataString(item.Id)}/content", accessToken), TranslateError, progress, cancellationToken);

    private static CloudItem ToItem(JsonElement json)
    {
        var (id, name) = (json.Text("id") ?? "", json.Text("name") ?? "(no name)");
        if (json.Child("remoteItem") != null)
        {
            return new CloudItem(id, name, IsFolder: false, Unavailable: "Shared by someone else. Copy it to your own OneDrive to import it.");
        }
        if (json.Child("folder") != null)
        {
            return new CloudItem(id, name, IsFolder: true);
        }
        // The cTag changes with the content only, the eTag also when the file is renamed or moved.
        return new CloudItem(id, name, IsFolder: false, json.Number("size"), json.Text("cTag") ?? json.Text("eTag"),
            json.Child("file") is null ? "This type of item cannot be downloaded." : null);
    }
}
