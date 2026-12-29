using System.Net;
using DocuMind.Application.Cloud;
using DocuMind.Application.Common;
using DocuMind.Application.KnowledgeBases;
using DocuMind.FakeCloud;
using DocuMind.IntegrationTests.Support;
using Microsoft.AspNetCore.Builder;

namespace DocuMind.IntegrationTests;

/// <summary>Serilog has one logger per process, so an app started by another test at the same time would receive these tests' log lines.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class LogReadingTests
{
    public const string Name = "Reads log files";
}

[Collection(LogReadingTests.Name)]
public sealed class CloudWebTests : IAsyncLifetime
{
    private sealed class App((string, string)[] settings) : WebApp
    {
        // Everything is logged here, to prove that nothing secret is.
        protected override IEnumerable<(string Key, string Value)> Settings => [.. settings, ("Serilog:MinimumLevel:Default", "Information")];
    }

    private WebApplication _server = default!;
    private FakeCloudState _cloud = default!;
    private App _app = default!;

    public async ValueTask InitializeAsync()
    {
        (_server, _cloud, var settings) = await CloudApp.StartServerAsync();
        _app = new App(settings);
    }

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        await _server.DisposeAsync();
    }

    private static string Location(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return response.Headers.Location!.OriginalString;
    }

    [Fact]
    public async Task Connecting_goes_to_the_service_and_back_without_leaving_secrets_in_the_log()
    {
        var (client, email, _) = await _app.RegisterAsync();

        var consent = Location(await client.GetAsync("/cloud-storage/onedrive/connect"));
        Assert.StartsWith(_server.Urls.Single() + "/login.microsoftonline.com/common/oauth2/v2.0/authorize", consent);
        Assert.Equal("https://documind.test/cloud-storage/onedrive/callback", CloudApp.Query(consent)["redirect_uri"]);

        var back = FakeCloudApp.Approve(_cloud, new Uri(consent).Query);
        Assert.Equal("/settings?cloud=onedrive&result=Connected", Location(await client.GetAsync(new Uri(back).PathAndQuery)));
        var userId = await _app.UserIdAsync(email);
        Assert.Contains(await _app.Get<CloudConnectionService>().ListAsync(userId), s => s is { Key: "onedrive", IsConnected: true });

        // Used twice, as when the user presses "back".
        Assert.Equal("/settings?cloud=onedrive&result=SignInExpired", Location(await client.GetAsync(new Uri(back).PathAndQuery)));

        var secrets = CloudApp.Query(back).Values.Concat(_cloud.AccessTokens.Keys).Concat(_cloud.RefreshTokens.Keys).Append(FakeCloudState.ClientSecret).ToList();
        Assert.True(secrets.Count >= 5);
        var log = await ReadLogsAsync(_app);
        Assert.Contains("cloud.connected", log);
        Assert.Contains("/cloud-storage/onedrive/callback", log);
        Assert.All(secrets, secret => Assert.DoesNotContain(secret, log));
    }

    [Fact]
    public async Task Link_addresses_are_not_logged()
    {
        await using var app = new App([("LinkImport:TrustedPrivateHosts:0", new Uri(_server.Urls.Single()).Authority)]);
        var (_, email, _) = await app.RegisterAsync();
        var userId = await app.UserIdAsync(email);
        var kb = await app.Get<KnowledgeBaseService>().SaveAsync(userId, null, "Links", null);
        var links = app.Get<CloudImportService>();

        await Assert.ThrowsAsync<CloudStorageException>(() => links.ImportLinkAsync(userId, kb, _server.Urls.Single() + "/hidden-path.txt?key=hidden-key"));
        await Assert.ThrowsAsync<CloudStorageException>(() => links.ImportLinkAsync(userId, kb, "https://127.0.0.1/hidden-path.txt?key=hidden-key"));

        var log = await ReadLogsAsync(app);
        Assert.Contains("link import was refused", log);
        Assert.DoesNotContain("hidden-", log);
    }

    private static async Task<string> ReadLogsAsync(App app)
    {
        var text = "";
        foreach (var file in Directory.GetFiles(Path.Combine(app.Root, "logs")))
        {
            await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            text += await reader.ReadToEndAsync();
        }
        return text;
    }

    [Fact]
    public async Task Failures_come_back_to_the_settings_page_as_a_code_only()
    {
        var (client, _, _) = await _app.RegisterAsync();
        var state = CloudApp.Query(Location(await client.GetAsync("/cloud-storage/dropbox/connect")))["state"];

        Assert.Equal("/settings?cloud=dropbox&result=SignInExpired", Location(await client.GetAsync("/cloud-storage/dropbox/callback?state=forged&code=x")));
        Assert.Equal("/settings?cloud=dropbox&result=Declined",
            Location(await client.GetAsync($"/cloud-storage/dropbox/callback?state={state}&error=access_denied&error_description=Visit+evil.example")));
        Assert.Equal("/settings?cloud=nosuch&result=Rejected", Location(await client.GetAsync("/cloud-storage/nosuch/connect")));
        Assert.DoesNotContain(_cloud.Requests, r => r.Path.EndsWith("/token", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Visitors_have_to_sign_in_first()
    {
        var client = _app.NewClient();

        Assert.StartsWith("/account/login?ReturnUrl=", new Uri(new Uri("https://documind.test"), Location(await client.GetAsync("/cloud-storage/onedrive/connect"))).PathAndQuery);
        Assert.StartsWith("/account/login?ReturnUrl=", new Uri(new Uri("https://documind.test"), Location(await client.GetAsync("/cloud-storage/onedrive/callback?state=a&code=b"))).PathAndQuery);
        Assert.Empty(_cloud.Requests);
    }
}
