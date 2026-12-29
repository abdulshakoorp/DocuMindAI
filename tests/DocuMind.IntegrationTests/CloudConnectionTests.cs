using DocuMind.Application.Cloud;
using DocuMind.Application.Common;
using DocuMind.FakeCloud;
using DocuMind.IntegrationTests.Support;
using Microsoft.EntityFrameworkCore;

namespace DocuMind.IntegrationTests;

public sealed class CloudConnectionTests : IAsyncLifetime
{
    private CloudApp _app = default!;

    public static TheoryData<string> Services => ["onedrive", "googledrive", "dropbox"];

    public async ValueTask InitializeAsync() => _app = await CloudApp.CreateAsync();
    public ValueTask DisposeAsync() => _app.DisposeAsync();

    private async Task<CloudServiceView> ViewAsync(Guid userId, string service) => (await _app.Connections.ListAsync(userId)).Single(s => s.Key == service);

    [Theory, MemberData(nameof(Services))]
    public async Task Connecting_stores_an_encrypted_token_and_shows_the_account(string service)
    {
        var userId = await _app.App.CreateUserAsync();

        await _app.ConnectAsync(userId, service);

        var view = await ViewAsync(userId, service);
        Assert.Equal((true, FakeCloudState.AccountName, false), (view.IsConnected, view.AccountName, view.NeedsReconnect));
        var stored = await _app.App.QueryAsync(db => db.CloudConnections.SingleAsync());
        var token = Assert.Single(_app.Cloud.RefreshTokens).Key;
        Assert.DoesNotContain(token, stored.EncryptedRefreshToken);
        Assert.DoesNotContain("refresh", stored.EncryptedRefreshToken);
        Assert.All((await _app.Connections.ListAsync(userId)).Where(s => s.Key != service), s => Assert.False(s.IsConnected));
    }

    [Theory]
    [InlineData("onedrive", "offline_access User.Read Files.Read", "prompt", "select_account")]
    [InlineData("googledrive", "https://www.googleapis.com/auth/drive.readonly", "access_type", "offline")]
    [InlineData("dropbox", "account_info.read files.metadata.read files.content.read", "token_access_type", "offline")]
    public async Task Only_read_permissions_are_requested_with_pkce(string service, string scope, string extra, string value)
    {
        var userId = await _app.App.CreateUserAsync();

        var first = CloudApp.Query(_app.Connections.Start(userId, service, CloudApp.Callback));
        var second = CloudApp.Query(_app.Connections.Start(userId, service, CloudApp.Callback));

        Assert.Equal((scope, "S256", CloudApp.Callback, value), (first["scope"], first["code_challenge_method"], first["redirect_uri"], first[extra]));
        Assert.DoesNotContain("write", scope, StringComparison.OrdinalIgnoreCase);
        Assert.True(first["state"].Length >= 43);
        Assert.NotEqual(first["state"], second["state"]);
        Assert.NotEqual(first["code_challenge"], second["code_challenge"]);
    }

    [Fact]
    public async Task A_sign_in_works_once_and_only_for_the_user_who_started_it()
    {
        var (alice, bob) = (await _app.App.CreateUserAsync(), await _app.App.CreateUserAsync("bob"));
        var back = _app.Approve(_app.Connections.Start(alice, "onedrive", CloudApp.Callback));
        _app.Connections.Start(bob, "onedrive", CloudApp.Callback);
        Task Complete(Guid user, string service, string? state) => _app.Connections.CompleteAsync(user, service, state, back["code"], null);

        Assert.Equal(CloudFailure.SignInExpired, await CloudApp.FailureAsync(() => Complete(bob, "onedrive", back["state"])));
        Assert.Equal(CloudFailure.SignInExpired, await CloudApp.FailureAsync(() => Complete(alice, "dropbox", back["state"])));
        Assert.Equal(CloudFailure.SignInExpired, await CloudApp.FailureAsync(() => Complete(alice, "onedrive", "wrong")));
        Assert.Equal(CloudFailure.SignInExpired, await CloudApp.FailureAsync(() => Complete(alice, "onedrive", null)));
        Assert.Empty(_app.Cloud.Requests); // the code was never sent anywhere

        await Complete(alice, "onedrive", back["state"]);
        Assert.Equal(CloudFailure.SignInExpired, await CloudApp.FailureAsync(() => Complete(alice, "onedrive", back["state"])));
        Assert.False((await ViewAsync(bob, "onedrive")).IsConnected);
    }

    [Fact]
    public async Task A_sign_in_expires()
    {
        var userId = await _app.App.CreateUserAsync();
        var back = _app.Approve(_app.Connections.Start(userId, "dropbox", CloudApp.Callback));
        _app.App.Time.Advance(CloudConnectionService.SignInLifetime);

        Assert.Equal(CloudFailure.SignInExpired, await CloudApp.FailureAsync(() => _app.Connections.CompleteAsync(userId, "dropbox", back["state"], back["code"], null)));
        Assert.Empty(_app.Cloud.Requests);
    }

    [Theory, MemberData(nameof(Services))]
    public async Task Declining_connects_nothing(string service)
    {
        var userId = await _app.App.CreateUserAsync();
        var state = CloudApp.Query(_app.Connections.Start(userId, service, CloudApp.Callback))["state"];
        Assert.Equal(CloudFailure.Declined, await CloudApp.FailureAsync(() => _app.Connections.CompleteAsync(userId, service, state, null, "access_denied")));

        // The user agreed to sign in, but left out the permission to read files.
        _app.Cloud.GrantedScope = "openid email";
        Assert.Equal(CloudFailure.Declined, await CloudApp.FailureAsync(() => _app.ConnectAsync(userId, service)));

        Assert.False((await ViewAsync(userId, service)).IsConnected);
    }

    [Theory, MemberData(nameof(Services))]
    public async Task An_expired_access_token_is_renewed(string service)
    {
        var (userId, _) = await _app.ConnectedUserAsync(service);
        _app.Cloud.RotateRefreshTokens = true;
        for (var i = 0; i < 3; i++)
        {
            _app.App.Time.Advance(TimeSpan.FromHours(2));
            await _app.Imports.BrowseAsync(userId, service);
        }
        Assert.Equal(3, _app.Cloud.Requests.Count(r => r.Body.Contains("grant_type=refresh_token")));

        // A token can also be withdrawn before its time.
        _app.Cloud.AccessTokens.Clear();
        await _app.Imports.BrowseAsync(userId, service);
        Assert.False((await ViewAsync(userId, service)).NeedsReconnect);
    }

    [Fact]
    public async Task Simultaneous_requests_renew_the_token_only_once()
    {
        var (userId, _) = await _app.ConnectedUserAsync("onedrive");
        _app.Cloud.RotateRefreshTokens = true; // a second renewal with the same token would be refused
        _app.App.Time.Advance(TimeSpan.FromHours(2));

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => _app.Imports.BrowseAsync(userId, "onedrive")));

        Assert.Single(_app.Cloud.Requests, r => r.Body.Contains("grant_type=refresh_token"));
    }

    [Theory, MemberData(nameof(Services))]
    public async Task Withdrawn_access_asks_the_user_to_reconnect(string service)
    {
        var (userId, _) = await _app.ConnectedUserAsync(service);
        _app.Cloud.AccessTokens.Clear();
        _app.Cloud.RefreshTokens.Clear();

        Assert.Equal(CloudFailure.ReconnectNeeded, await CloudApp.FailureAsync(() => _app.Imports.BrowseAsync(userId, service)));
        Assert.True((await ViewAsync(userId, service)).NeedsReconnect);

        await _app.ConnectAsync(userId, service);
        Assert.False((await ViewAsync(userId, service)).NeedsReconnect);
        await _app.Imports.BrowseAsync(userId, service);
        Assert.Equal(1, await _app.App.QueryAsync(db => db.CloudConnections.CountAsync()));
    }

    [Theory]
    [InlineData("onedrive", false)] // Microsoft has no way to revoke one token
    [InlineData("googledrive", true)]
    [InlineData("dropbox", true)]
    public async Task Disconnecting_forgets_the_token_and_revokes_it_where_possible(string service, bool revoked)
    {
        var (userId, kb) = await _app.ConnectedUserAsync(service);
        await _app.ImportAsync(userId, service, kb, _app.Cloud.AddFile(null, "notes.txt", "Some notes."u8.ToArray()));

        Assert.Equal(revoked, await _app.Connections.DisconnectAsync(userId, service));

        Assert.Equal(revoked, _app.Cloud.RefreshTokens.IsEmpty);
        Assert.False((await ViewAsync(userId, service)).IsConnected);
        Assert.Equal(CloudFailure.NotConnected, await CloudApp.FailureAsync(() => _app.Imports.BrowseAsync(userId, service)));
        Assert.Single(await _app.App.Documents.ListAsync(userId, kb));
    }

    [Fact]
    public async Task Disconnecting_works_while_the_service_refuses()
    {
        var (userId, _) = await _app.ConnectedUserAsync("dropbox");
        _app.Cloud.RefreshTokens.Clear();

        Assert.False(await _app.Connections.DisconnectAsync(userId, "dropbox"));
        Assert.Equal(0, await _app.App.QueryAsync(db => db.CloudConnections.CountAsync()));
    }

    [Fact]
    public async Task A_connection_is_useless_to_another_user()
    {
        var (alice, _) = await _app.ConnectedUserAsync("onedrive");
        var bob = await _app.App.CreateUserAsync("bob");
        var stolen = await _app.App.QueryAsync(db => db.CloudConnections.Where(c => c.OwnerId == alice).Select(c => c.EncryptedRefreshToken).SingleAsync());

        Assert.Equal(CloudFailure.NotConnected, await CloudApp.FailureAsync(() => _app.Imports.BrowseAsync(bob, "onedrive")));
        await Assert.ThrowsAsync<NotFoundException>(() => _app.Connections.DisconnectAsync(bob, "onedrive"));

        var secrets = _app.App.Get<Application.Abstractions.ISecretProtector>();
        Assert.Throws<ValidationException>(() => secrets.Unprotect(bob, stolen, Application.Abstractions.SecretKind.CloudToken));
        Assert.Throws<ValidationException>(() => secrets.Unprotect(alice, stolen)); // nor is it interchangeable with an API key
    }

    [Fact]
    public async Task Without_configuration_the_services_are_listed_as_not_set_up()
    {
        await using var app = await TestApp.CreateAsync();
        var userId = await app.CreateUserAsync();

        var services = await app.Get<CloudConnectionService>().ListAsync(userId);

        Assert.Equal(["OneDrive", "Google Drive", "Dropbox"], services.Select(s => s.Name));
        Assert.All(services, s => Assert.False(s.IsConfigured));
        Assert.Equal(CloudFailure.NotConfigured, Assert.Throws<CloudStorageException>(() => { app.Get<CloudConnectionService>().Start(userId, "onedrive", CloudApp.Callback); }).Failure);
        Assert.Throws<NotFoundException>(() => { app.Get<CloudConnectionService>().Start(userId, "nosuchservice", CloudApp.Callback); });
    }
}
