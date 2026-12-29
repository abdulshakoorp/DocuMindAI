using DocuMind.Application.Cloud;
using DocuMind.Application.Common;
using DocuMind.FakeCloud;
using DocuMind.Infrastructure.Cloud;
using Microsoft.AspNetCore.Builder;

namespace DocuMind.IntegrationTests.Support;

/// <summary>The real application with the real adapters, talking HTTP to the stand-in cloud services.</summary>
public sealed class CloudApp : IAsyncDisposable
{
    public const string Callback = "https://documind.test/callback";
    private readonly WebApplication _server;

    private CloudApp(WebApplication server, FakeCloudState cloud, TestApp app) => (_server, Cloud, App) = (server, cloud, app);

    public FakeCloudState Cloud { get; }
    public TestApp App { get; }
    public CloudConnectionService Connections => App.Get<CloudConnectionService>();
    public CloudImportService Imports => App.Get<CloudImportService>();

    public static async Task<(WebApplication Server, FakeCloudState Cloud, (string, string)[] Settings)> StartServerAsync()
    {
        var cloud = new FakeCloudState();
        var server = FakeCloudApp.Build([], cloud, "http://127.0.0.1:0");
        await server.StartAsync();
        var settings = new[] { "OneDrive", "GoogleDrive", "Dropbox" }
            .SelectMany(s => new[] { ($"CloudStorage:{s}:ClientId", FakeCloudState.ClientId), ($"CloudStorage:{s}:ClientSecret", FakeCloudState.ClientSecret) })
            .Append(("CloudStorage:TestServer", server.Urls.Single())).ToArray();
        return (server, cloud, settings);
    }

    public static async Task<CloudApp> CreateAsync(params (string, string)[] more)
    {
        var (server, cloud, settings) = await StartServerAsync();
        return new CloudApp(server, cloud, await TestApp.CreateAsync([.. settings, .. more]));
    }

    public async Task ConnectAsync(Guid userId, string service)
    {
        var back = Approve(Connections.Start(userId, service, Callback));
        await Connections.CompleteAsync(userId, service, back["state"], back["code"], null);
    }

    /// <summary>Agrees on the consent page and returns what the service sends back.</summary>
    public Dictionary<string, string> Approve(string authorizationUrl) => Query(FakeCloudApp.Approve(Cloud, new Uri(authorizationUrl).Query));

    public static Dictionary<string, string> Query(string url) =>
        Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(new Uri(url).Query).ToDictionary(q => q.Key, q => q.Value.ToString());

    public async Task<(Guid UserId, Guid KnowledgeBaseId)> ConnectedUserAsync(string service, string name = "alice")
    {
        var userId = await App.CreateUserAsync(name);
        await ConnectAsync(userId, service);
        return (userId, await App.CreateKnowledgeBaseAsync(userId));
    }

    /// <summary>The id under which the application sees a file: Dropbox adds a prefix.</summary>
    public static string IdOf(string service, FakeFile file) => service == "dropbox" ? "id:" + file.Id : file.Id;

    public Task<CloudImportResult> ImportAsync(Guid userId, string service, Guid knowledgeBaseId, FakeFile file, IProgress<long>? progress = null) =>
        Imports.ImportAsync(userId, service, knowledgeBaseId, IdOf(service, file), progress);

    public static async Task<CloudFailure> FailureAsync(Func<Task> action) => (await Assert.ThrowsAsync<CloudStorageException>(action)).Failure;

    public string[] StagedFiles => Directory.GetFiles(Path.Combine(App.Root, "staging"));

    public async ValueTask DisposeAsync()
    {
        await App.DisposeAsync();
        await _server.DisposeAsync();
    }
}
