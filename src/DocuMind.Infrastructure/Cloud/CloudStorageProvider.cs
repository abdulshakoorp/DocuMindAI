using System.Text.Json;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Common;
using Microsoft.AspNetCore.WebUtilities;

namespace DocuMind.Infrastructure.Cloud;

/// <summary>What the services have in common: OAuth 2.0 with PKCE, and how errors are reported.</summary>
internal abstract class CloudStorageProvider(CloudHttp http, CloudClientOptions client) : ICloudStorageProvider
{
    public abstract string Key { get; }
    public abstract string DisplayName { get; }
    public bool IsConfigured => client.IsConfigured;

    protected CloudHttp Http => http;
    protected abstract string AuthorizationEndpoint { get; }
    protected abstract string TokenEndpoint { get; }

    /// <summary>Separated by spaces. Only permissions to read.</summary>
    protected abstract string Scope { get; }

    /// <summary>The permission without which nothing works. Some services let the user leave it out.</summary>
    protected abstract string EssentialScope { get; }

    /// <summary>Parameters that make the service issue a refresh token.</summary>
    protected virtual IEnumerable<KeyValuePair<string, string?>> AuthorizationExtras => [];

    public string BuildAuthorizationUrl(string state, string codeChallenge, string redirectUri) =>
        QueryHelpers.AddQueryString(http.Address(AuthorizationEndpoint), new Dictionary<string, string?>
        {
            ["client_id"] = client.ClientId,
            ["response_type"] = "code",
            ["redirect_uri"] = redirectUri,
            ["scope"] = Scope,
            ["state"] = state,
            ["code_challenge"] = codeChallenge,
            ["code_challenge_method"] = "S256",
        }.Concat(AuthorizationExtras));

    public async Task<CloudTokens> ExchangeCodeAsync(string code, string codeVerifier, string redirectUri, CancellationToken cancellationToken = default)
    {
        var answer = await RequestTokenAsync(new()
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["code_verifier"] = codeVerifier,
            ["redirect_uri"] = redirectUri,
        }, cancellationToken);
        if (answer.Text("scope") is { } granted && !granted.Split(' ', ',').Any(s => s.EndsWith(EssentialScope, StringComparison.OrdinalIgnoreCase)))
        {
            throw new CloudStorageException(CloudFailure.Declined, $"{DisplayName} was not connected, because permission to read files was not given.");
        }
        return ToTokens(answer);
    }

    public async Task<CloudTokens> RefreshAsync(string refreshToken, CancellationToken cancellationToken = default) =>
        ToTokens(await RequestTokenAsync(new() { ["grant_type"] = "refresh_token", ["refresh_token"] = refreshToken }, cancellationToken));

    private Task<JsonElement> RequestTokenAsync(Dictionary<string, string> fields, CancellationToken ct)
    {
        fields["client_id"] = client.ClientId!;
        fields["client_secret"] = client.ClientSecret!;
        // Not retried: a code or a replaced refresh token works only once.
        return http.SendAsync(DisplayName, () => new HttpRequestMessage(HttpMethod.Post, http.Address(TokenEndpoint)) { Content = new FormUrlEncodedContent(fields) },
            error => error.Code switch
            {
                "invalid_grant" or "interaction_required" or "consent_required" =>
                    new CloudStorageException(CloudFailure.ReconnectNeeded, $"{DisplayName} no longer accepts this sign-in. Connect it again in Settings."),
                "invalid_client" or "unauthorized_client" or "redirect_uri_mismatch" =>
                    new CloudStorageException(CloudFailure.Rejected, $"{DisplayName} does not accept this server's client ID, secret or address. An administrator has to correct the setup."),
                _ => null,
            }, retry: false, ct);
    }

    private CloudTokens ToTokens(JsonElement answer) => new(
        answer.Text("access_token") ?? throw new CloudStorageException(CloudFailure.Unavailable, $"{DisplayName} sent an answer that could not be read. Try again."),
        TimeSpan.FromSeconds(Math.Clamp(answer.Number("expires_in") ?? 3600, 0, 86400)), answer.Text("refresh_token"));

    protected Task<JsonElement> GetAsync(string url, string accessToken, CancellationToken ct) =>
        http.SendAsync(DisplayName, () => CloudHttp.Get(url, accessToken), TranslateError, retry: true, ct);

    /// <summary>For answers that mean something else at this service than their status suggests.</summary>
    protected virtual CloudStorageException? TranslateError(CloudError error) => null;

    public abstract Task<bool> RevokeAsync(string refreshToken, CancellationToken cancellationToken = default);
    public abstract Task<string> GetAccountNameAsync(string accessToken, CancellationToken cancellationToken = default);
    public abstract Task<CloudPage> ListFolderAsync(string accessToken, string? folderId, string? page, CancellationToken cancellationToken = default);
    public abstract Task<CloudItem> GetItemAsync(string accessToken, string itemId, CancellationToken cancellationToken = default);
    public abstract Task<Stream> OpenReadAsync(string accessToken, CloudItem item, IProgress<long>? progress = null, CancellationToken cancellationToken = default);
}
