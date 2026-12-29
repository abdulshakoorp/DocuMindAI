namespace DocuMind.Application.Abstractions;

/// <summary>Tokens as issued by a service. Deliberately not a record: a generated ToString would print them.</summary>
public sealed class CloudTokens(string accessToken, TimeSpan lifetime, string? refreshToken)
{
    public string AccessToken { get; } = accessToken;
    public TimeSpan Lifetime { get; } = lifetime;

    /// <summary>Null when the service issued no new one, in which case the previous one stays valid.</summary>
    public string? RefreshToken { get; } = refreshToken;
}

/// <summary>A file or folder in cloud storage.</summary>
/// <param name="Name">For display. Includes the extension the file will have once downloaded.</param>
/// <param name="SizeBytes">Null when the size is only known after the download.</param>
/// <param name="Revision">Changes whenever the content changes.</param>
/// <param name="Unavailable">Why the service cannot hand out this file, or null if it can.</param>
public sealed record CloudItem(string Id, string Name, bool IsFolder, long? SizeBytes = null, string? Revision = null, string? Unavailable = null);

public sealed record CloudPage(IReadOnlyList<CloudItem> Items, string? NextPage);

/// <summary>
/// One cloud storage service, read-only. Add a service by registering another implementation.
/// All failures surface as <see cref="Common.CloudStorageException"/>.
/// </summary>
public interface ICloudStorageProvider
{
    /// <summary>Stable identifier, used in addresses and in the database.</summary>
    string Key { get; }
    string DisplayName { get; }

    /// <summary>Whether an administrator has supplied a client ID and secret.</summary>
    bool IsConfigured { get; }

    /// <summary>The page of the service where the user grants access.</summary>
    string BuildAuthorizationUrl(string state, string codeChallenge, string redirectUri);
    Task<CloudTokens> ExchangeCodeAsync(string code, string codeVerifier, string redirectUri, CancellationToken cancellationToken = default);
    Task<CloudTokens> RefreshAsync(string refreshToken, CancellationToken cancellationToken = default);

    /// <returns>False if the service offers no way to revoke a single token.</returns>
    Task<bool> RevokeAsync(string refreshToken, CancellationToken cancellationToken = default);
    Task<string> GetAccountNameAsync(string accessToken, CancellationToken cancellationToken = default);

    /// <param name="folderId">Null for the top folder.</param>
    /// <param name="page">The <see cref="CloudPage.NextPage"/> of the previous page, or null.</param>
    Task<CloudPage> ListFolderAsync(string accessToken, string? folderId, string? page, CancellationToken cancellationToken = default);
    Task<CloudItem> GetItemAsync(string accessToken, string itemId, CancellationToken cancellationToken = default);

    /// <param name="progress">Receives the number of bytes read so far.</param>
    Task<Stream> OpenReadAsync(string accessToken, CloudItem item, IProgress<long>? progress = null, CancellationToken cancellationToken = default);
}
