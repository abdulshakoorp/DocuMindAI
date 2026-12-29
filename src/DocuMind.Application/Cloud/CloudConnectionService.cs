using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Common;
using DocuMind.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace DocuMind.Application.Cloud;

public sealed record CloudServiceView(string Key, string Name, bool IsConfigured, string? AccountName, DateTime? ConnectedAtUtc, bool NeedsReconnect)
{
    public bool IsConnected => AccountName != null;
}

/// <summary>Connects users to cloud storage services (OAuth authorization code flow with PKCE) and supplies access tokens.</summary>
public sealed class CloudConnectionService(
    IAppDbContextFactory contexts,
    IEnumerable<ICloudStorageProvider> providers,
    ISecretProtector secrets,
    IAuditLog audit,
    TimeProvider time,
    ILogger<CloudConnectionService> logger)
{
    /// <summary>How long a user may take on the sign-in page of the service.</summary>
    public static readonly TimeSpan SignInLifetime = TimeSpan.FromMinutes(10);

    private sealed record PendingSignIn(string State, string Verifier, string RedirectUri, DateTimeOffset ExpiresAt);

    /// <summary>Also the lock that lets only one refresh run at a time: a replaced refresh token must not be used twice.</summary>
    private sealed class Session
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public string? AccessToken { get; set; }
        public DateTimeOffset ExpiresAt { get; set; }
    }

    // At most one entry per user and service, so neither can be made to grow without limit.
    private readonly ConcurrentDictionary<(Guid OwnerId, string Provider), PendingSignIn> _pending = new();
    private readonly ConcurrentDictionary<(Guid OwnerId, string Provider), Session> _sessions = new();
    private readonly IReadOnlyList<ICloudStorageProvider> _providers = providers.ToList();

    public async Task<IReadOnlyList<CloudServiceView>> ListAsync(Guid ownerId, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        var connections = await db.CloudConnections.AsNoTracking().Where(c => c.OwnerId == ownerId).ToListAsync(ct);
        return _providers.Select(p =>
        {
            var connection = connections.FirstOrDefault(c => c.Provider == p.Key);
            return new CloudServiceView(p.Key, p.DisplayName, p.IsConfigured, connection?.AccountName, connection?.ConnectedAtUtc, connection?.NeedsReconnect ?? false);
        }).ToList();
    }

    /// <summary>Begins a sign-in and returns the address of the service's consent page.</summary>
    public string Start(Guid ownerId, string providerKey, string redirectUri)
    {
        var provider = Find(providerKey);
        var signIn = new PendingSignIn(RandomToken(), RandomToken(), redirectUri, time.GetUtcNow() + SignInLifetime);
        _pending[(ownerId, provider.Key)] = signIn;
        return provider.BuildAuthorizationUrl(signIn.State, Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(signIn.Verifier))), redirectUri);
    }

    /// <summary>Finishes a sign-in when the service sends the user back.</summary>
    /// <param name="error">The error reported by the service, if the user declined or something went wrong there.</param>
    public async Task CompleteAsync(Guid ownerId, string providerKey, string? state, string? code, string? error, CancellationToken ct = default)
    {
        var provider = Find(providerKey);
        var key = (ownerId, provider.Key);

        // Nothing is believed or sent before the state has proved that this user started this sign-in. It works once.
        if (!_pending.TryGetValue(key, out var signIn)
            || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(signIn.State), Encoding.UTF8.GetBytes(state ?? ""))
            || !_pending.TryRemove(KeyValuePair.Create(key, signIn))
            || signIn.ExpiresAt <= time.GetUtcNow())
        {
            audit.Record("cloud.connected", ownerId, provider.Key, succeeded: false);
            throw new CloudStorageException(CloudFailure.SignInExpired, "This sign-in is not valid any more. Connect again.");
        }
        if (string.IsNullOrEmpty(code))
        {
            audit.Record("cloud.connected", ownerId, provider.Key, succeeded: false);
            throw error is "access_denied" or "consent_required"
                ? new CloudStorageException(CloudFailure.Declined, $"{provider.DisplayName} was not connected, because access was declined.")
                : new CloudStorageException(CloudFailure.Rejected, $"{provider.DisplayName} did not complete the sign-in. Try again.");
        }

        var tokens = await provider.ExchangeCodeAsync(code, signIn.Verifier, signIn.RedirectUri, ct);
        if (tokens.RefreshToken is null)
        {
            throw new CloudStorageException(CloudFailure.Rejected, $"{provider.DisplayName} did not grant lasting access. Remove DocuMind from the connected apps of that account and connect again.");
        }
        var account = Text.Truncate(await provider.GetAccountNameAsync(tokens.AccessToken, ct), 200);

        var session = _sessions.GetOrAdd(key, _ => new Session());
        await session.Gate.WaitAsync(ct);
        try
        {
            await using var db = await contexts.CreateAsync(ct);
            var connection = await db.CloudConnections.FirstOrDefaultAsync(c => c.OwnerId == ownerId && c.Provider == provider.Key, ct);
            if (connection is null)
            {
                connection = new CloudConnection { OwnerId = ownerId, Provider = provider.Key, AccountName = account, EncryptedRefreshToken = "" };
                db.CloudConnections.Add(connection);
            }
            connection.AccountName = account;
            connection.EncryptedRefreshToken = secrets.Protect(ownerId, tokens.RefreshToken, SecretKind.CloudToken);
            connection.ConnectedAtUtc = time.GetUtcNow().UtcDateTime;
            connection.NeedsReconnect = false;
            await db.SaveChangesAsync(ct);
            Remember(session, tokens);
        }
        finally
        {
            session.Gate.Release();
        }
        audit.Record("cloud.connected", ownerId, provider.Key);
    }

    /// <summary>Forgets the connection. Imported documents are kept.</summary>
    /// <returns>True if the service confirmed that it withdrew the access as well.</returns>
    public async Task<bool> DisconnectAsync(Guid ownerId, string providerKey, CancellationToken ct = default)
    {
        var provider = _providers.FirstOrDefault(p => p.Key == providerKey) ?? throw new NotFoundException("The cloud storage service");
        var session = _sessions.GetOrAdd((ownerId, provider.Key), _ => new Session());
        await session.Gate.WaitAsync(ct);
        try
        {
            string encrypted;
            await using (var db = await contexts.CreateAsync(ct))
            {
                encrypted = await db.CloudConnections.Where(c => c.OwnerId == ownerId && c.Provider == provider.Key).Select(c => c.EncryptedRefreshToken).FirstOrDefaultAsync(ct)
                    ?? throw new NotFoundException("The connection");
                // The local copy goes first, so that it is gone even if the service cannot be reached.
                await db.CloudConnections.Where(c => c.OwnerId == ownerId && c.Provider == provider.Key).ExecuteDeleteAsync(CancellationToken.None);
            }
            session.AccessToken = null;
            audit.Record("cloud.disconnected", ownerId, provider.Key);
            try
            {
                return provider.IsConfigured && await provider.RevokeAsync(secrets.Unprotect(ownerId, encrypted, SecretKind.CloudToken), ct);
            }
            catch (Exception ex) when (ex is AppException or OperationCanceledException)
            {
                logger.LogWarning("Access to {Service} could not be revoked at the service: {Reason}", provider.Key, ex.GetType().Name);
                return false;
            }
        }
        finally
        {
            session.Gate.Release();
        }
    }

    /// <summary>Runs an action with a valid access token. If the service rejects the token, it is renewed once.</summary>
    internal async Task<T> UseAsync<T>(Guid ownerId, string providerKey, Func<ICloudStorageProvider, string, Task<T>> action, CancellationToken ct)
    {
        var provider = Find(providerKey);
        var token = await GetAccessTokenAsync(ownerId, provider, rejected: null, ct);
        try
        {
            return await action(provider, token);
        }
        catch (CloudStorageException ex) when (ex.Failure == CloudFailure.ReconnectNeeded)
        {
            token = await GetAccessTokenAsync(ownerId, provider, rejected: token, ct);
        }
        try
        {
            return await action(provider, token);
        }
        catch (CloudStorageException ex) when (ex.Failure == CloudFailure.ReconnectNeeded)
        {
            await MarkAsync(ownerId, provider.Key);
            throw;
        }
    }

    private async Task<string> GetAccessTokenAsync(Guid ownerId, ICloudStorageProvider provider, string? rejected, CancellationToken ct)
    {
        var session = _sessions.GetOrAdd((ownerId, provider.Key), _ => new Session());
        await session.Gate.WaitAsync(ct);
        try
        {
            await using var db = await contexts.CreateAsync(ct);
            var connection = await db.CloudConnections.AsNoTracking().FirstOrDefaultAsync(c => c.OwnerId == ownerId && c.Provider == provider.Key, ct)
                ?? throw new CloudStorageException(CloudFailure.NotConnected, $"{provider.DisplayName} is not connected. Connect it in Settings.");
            if (connection.NeedsReconnect)
            {
                throw ReconnectNeeded(provider);
            }
            if (session.AccessToken is { } current && current != rejected && session.ExpiresAt > time.GetUtcNow())
            {
                return current;
            }

            CloudTokens tokens;
            try
            {
                tokens = await provider.RefreshAsync(secrets.Unprotect(ownerId, connection.EncryptedRefreshToken, SecretKind.CloudToken), ct);
            }
            catch (CloudStorageException ex) when (ex.Failure == CloudFailure.ReconnectNeeded)
            {
                session.AccessToken = null;
                await MarkAsync(ownerId, provider.Key);
                throw ReconnectNeeded(provider);
            }
            if (tokens.RefreshToken != null)
            {
                // Not cancellable: the old token may already be worthless.
                var encrypted = secrets.Protect(ownerId, tokens.RefreshToken, SecretKind.CloudToken);
                await db.CloudConnections.Where(c => c.Id == connection.Id && c.OwnerId == ownerId)
                    .ExecuteUpdateAsync(s => s.SetProperty(c => c.EncryptedRefreshToken, encrypted), CancellationToken.None);
            }
            Remember(session, tokens);
            return tokens.AccessToken;
        }
        finally
        {
            session.Gate.Release();
        }
    }

    private void Remember(Session session, CloudTokens tokens)
    {
        session.AccessToken = tokens.AccessToken;
        // Renewed a little early, so that a token does not expire on its way to the service.
        session.ExpiresAt = time.GetUtcNow() + tokens.Lifetime - TimeSpan.FromMinutes(2);
    }

    private async Task MarkAsync(Guid ownerId, string providerKey)
    {
        await using var db = await contexts.CreateAsync(CancellationToken.None);
        await db.CloudConnections.Where(c => c.OwnerId == ownerId && c.Provider == providerKey)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.NeedsReconnect, true), CancellationToken.None);
    }

    private ICloudStorageProvider Find(string providerKey)
    {
        var provider = _providers.FirstOrDefault(p => p.Key == providerKey) ?? throw new NotFoundException("The cloud storage service");
        return provider.IsConfigured
            ? provider
            : throw new CloudStorageException(CloudFailure.NotConfigured, $"{provider.DisplayName} is not set up on this server. An administrator can add it; see the README.");
    }

    private static CloudStorageException ReconnectNeeded(ICloudStorageProvider provider) =>
        new(CloudFailure.ReconnectNeeded, $"{provider.DisplayName} no longer accepts this connection. Connect it again in Settings.");

    private static string RandomToken() => Base64Url(RandomNumberGenerator.GetBytes(32));

    private static string Base64Url(byte[] bytes) => System.Buffers.Text.Base64Url.EncodeToString(bytes);
}
