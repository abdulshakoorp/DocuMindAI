using System.Net;
using System.Text;
using DocuMind.Application.Cloud;
using DocuMind.Application.Common;
using DocuMind.Domain;
using DocuMind.IntegrationTests.Support;
using DocuMind.TestSupport;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace DocuMind.IntegrationTests;

/// <summary>A small website on this machine takes the place of the internet, by being listed as a trusted private host.</summary>
public sealed class LinkImportTests : IAsyncLifetime
{
    private const string Word = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";

    private WebApplication _site = default!;
    private TestApp _app = default!;
    private Guid _user;
    private Guid _kb;
    private string _text = "First text.";
    private int _requests;

    private string Url(string path) => _site.Urls.Single() + path;
    private Task<CloudImportResult> ImportAsync(string link) => _app.Get<CloudImportService>().ImportLinkAsync(_user, _kb, link);

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _site = builder.Build();
        _site.Use((context, next) =>
        {
            Interlocked.Increment(ref _requests);
            return next(context);
        });
        _site.MapGet("/files/notes.txt", () => Results.Text(_text));
        _site.MapGet("/files/handbook.md", () => Results.Text(Sample.Handbook));
        _site.MapGet("/download", () => Results.File(SampleFiles.Docx(body => body.Append(SampleFiles.Paragraph("The meeting starts at nine."))), Word, "Minutes été.docx"));
        _site.MapGet("/unnamed", () => Results.Bytes(SampleFiles.Pdf(["Page one"]), "application/pdf"));
        _site.MapGet("/page.pdf", () => Results.Content("<html>Sign in</html>", "text/html"));
        _site.MapGet("/fake.pdf", () => Results.Bytes("Not a PDF."u8.ToArray(), "application/pdf"));
        _site.MapGet("/photo.jpg", () => Results.Bytes([1, 2, 3], "image/jpeg"));
        _site.MapGet("/large.txt", () => Results.Bytes(new byte[1024 * 1024 + 1], "text/plain"));
        _site.MapGet("/endless.txt", async (HttpContext context) =>
        {
            // No length is announced, so only counting what arrives can stop it.
            var piece = Encoding.ASCII.GetBytes(new string('x', 64 * 1024));
            while (!context.RequestAborted.IsCancellationRequested)
            {
                await context.Response.Body.WriteAsync(piece, context.RequestAborted);
            }
        });
        _site.MapGet("/broken.txt", async (HttpContext context) =>
        {
            context.Response.ContentLength = 1000;
            await context.Response.WriteAsync("half");
            await context.Response.Body.FlushAsync();
            context.Abort();
        });
        _site.MapGet("/slow.txt", (HttpContext context) => Task.Delay(Timeout.Infinite, context.RequestAborted));
        _site.MapGet("/moved", () => Results.Redirect("/files/notes.txt"));
        _site.MapGet("/loop", () => Results.Redirect("/loop"));
        _site.MapGet("/to", (string target) => Results.Redirect(target));
        _site.MapGet("/status/{code:int}", (int code) => Results.StatusCode(code));
        await _site.StartAsync();
        _app = await CreateAppAsync();
        _user = await _app.CreateUserAsync();
        _kb = await _app.CreateKnowledgeBaseAsync(_user);
    }

    private Task<TestApp> CreateAppAsync(params (string, string)[] more) => TestApp.CreateAsync(
        [("Uploads:MaxFileSizeMb", "1"), ("LinkImport:TimeoutSeconds", "2"), ("LinkImport:TrustedPrivateHosts:0", new Uri(_site.Urls.Single()).Authority), .. more]);

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        await _site.DisposeAsync();
    }

    [Fact]
    public async Task A_linked_file_is_searched_and_cited_like_an_upload()
    {
        Assert.Equal((CloudImportOutcome.Added, "handbook.md"), Pair(await ImportAsync(Url("/files/handbook.md"))));
        await _app.RunJobsAsync();

        Assert.Equal(DocumentStatus.Completed, Assert.Single(await _app.Documents.ListAsync(_user, _kb)).Status);
        var (answer, _) = await _app.AskAsync(_user, _kb, "How is overtime paid?");
        Assert.Contains(answer.Citations, c => c.DocumentName == "handbook.md");
    }

    private static (CloudImportOutcome, string) Pair(CloudImportResult result) => (result.Outcome, result.Name);

    [Fact]
    public async Task The_same_link_again_adds_a_version_only_if_the_file_changed()
    {
        await ImportAsync(Url("/files/notes.txt"));
        Assert.Equal(CloudImportOutcome.Unchanged, (await ImportAsync(Url("/files/notes.txt#part"))).Outcome);
        _text = "Second text.";
        Assert.Equal(CloudImportOutcome.Updated, (await ImportAsync("  " + Url("/files/notes.txt"))).Outcome);

        Assert.Equal(2, Assert.Single(await _app.Documents.ListAsync(_user, _kb)).VersionNumber);
        var stored = await _app.QueryAsync(db => db.Documents.AsNoTracking().SingleAsync());
        Assert.Equal(("link", 64), (stored.SourceProvider, stored.SourceFileId!.Length)); // a fingerprint, not the address
    }

    [Theory]
    [InlineData("/download?id=7", "Minutes été.docx")]
    [InlineData("/unnamed", "unnamed.pdf")]
    [InlineData("/moved", "notes.txt")]
    public async Task The_name_comes_from_the_website_or_the_address(string path, string name) => Assert.Equal(name, (await ImportAsync(Url(path))).Name);

    [Theory]
    [InlineData("/page.pdf", "opens a web page")]
    [InlineData("/fake.pdf", "not a valid PDF")]
    [InlineData("/photo.jpg", "not a supported type")]
    [InlineData("/large.txt", "larger than the 1 MB limit")]
    [InlineData("/endless.txt", "1 MB")]
    public async Task Unsuitable_files_are_refused(string path, string reason)
    {
        var error = await Assert.ThrowsAsync<ValidationException>(() => ImportAsync(Url(path)));

        Assert.Contains(reason, error.Message);
        await NothingWasStoredAsync();
    }

    [Theory]
    [InlineData("/broken.txt", CloudFailure.Unavailable)]
    [InlineData("/slow.txt", CloudFailure.Timeout)]
    [InlineData("/loop", CloudFailure.Rejected)]
    [InlineData("/status/401", CloudFailure.NotPermitted)]
    [InlineData("/status/404", CloudFailure.NotFound)]
    [InlineData("/status/429", CloudFailure.RateLimited)]
    [InlineData("/status/503", CloudFailure.Unavailable)]
    public async Task Problems_at_the_website_are_explained(string path, CloudFailure failure)
    {
        Assert.Equal(failure, await CloudApp.FailureAsync(() => ImportAsync(Url(path))));
        await NothingWasStoredAsync();
    }

    private async Task NothingWasStoredAsync()
    {
        Assert.Empty(await _app.Documents.ListAsync(_user, _kb));
        Assert.Empty(Directory.GetFiles(Path.Combine(_app.Root, "staging")));
    }

    [Theory]
    [InlineData("http://example.com/a.txt")]
    [InlineData("https://example.com:8443/a.txt")]
    [InlineData("https://user:password@example.com/a.txt")]
    [InlineData("https://localhost/a.txt")]
    [InlineData("https://127.0.0.1/a.txt")]
    [InlineData("https://2130706433/a.txt")]
    [InlineData("https://[::1]/a.txt")]
    [InlineData("https://[::ffff:10.0.0.1]/a.txt")]
    [InlineData("https://10.0.0.5/a.txt")]
    [InlineData("https://192.168.1.1/a.txt")]
    [InlineData("https://169.254.169.254/latest/meta-data")]
    [InlineData("http://127.0.0.1:1/a.txt")]
    public async Task Links_cannot_reach_the_servers_own_network(string address)
    {
        var direct = await Assert.ThrowsAsync<CloudStorageException>(() => ImportAsync(address));
        var redirected = await Assert.ThrowsAsync<CloudStorageException>(() => ImportAsync(Url("/to?target=" + Uri.EscapeDataString(address))));

        Assert.Equal((CloudFailure.Rejected, CloudFailure.Rejected), (direct.Failure, redirected.Failure));
        Assert.Equal(direct.Message, redirected.Message);
        await NothingWasStoredAsync();
    }

    [Theory]
    [InlineData("report.pdf")]
    [InlineData("ftp://example.com/a.txt")]
    [InlineData("file:///C:/Windows/win.ini")]
    [InlineData("javascript:alert(1)")]
    [InlineData("")]
    public async Task Anything_but_a_web_address_is_refused(string link) => await Assert.ThrowsAsync<ValidationException>(() => ImportAsync(link));

    [Theory]
    [InlineData("https://1drv.ms/b/s!abc")]
    [InlineData("https://onedrive.live.com/?id=1")]
    [InlineData("https://contoso-my.sharepoint.com/:b:/g/personal/x")]
    [InlineData("https://drive.google.com/file/d/1/view")]
    public async Task Sharing_links_point_to_the_right_way(string link) =>
        Assert.Contains("Import from cloud", (await Assert.ThrowsAsync<ValidationException>(() => ImportAsync(link))).Message);

    [Fact]
    public async Task Another_users_knowledge_base_is_refused_before_anything_is_requested()
    {
        var bob = await _app.CreateUserAsync("bob");

        await Assert.ThrowsAsync<NotFoundException>(() => _app.Get<CloudImportService>().ImportLinkAsync(bob, _kb, Url("/files/notes.txt")));

        Assert.Equal(0, _requests);
    }

    [Fact]
    public async Task An_administrator_can_limit_the_websites_or_switch_links_off()
    {
        await using var limited = await CreateAppAsync(("LinkImport:AllowedHosts:0", "files.example.com"));
        var user = await limited.CreateUserAsync();
        var kb = await limited.CreateKnowledgeBaseAsync(user);
        Assert.Equal(CloudFailure.Rejected, await CloudApp.FailureAsync(() => limited.Get<CloudImportService>().ImportLinkAsync(user, kb, "https://www.example.org/a.txt")));

        await using var off = await CreateAppAsync(("LinkImport:Enabled", "false"));
        user = await off.CreateUserAsync();
        kb = await off.CreateKnowledgeBaseAsync(user);
        Assert.False(off.Get<CloudImportService>().LinksEnabled);
        Assert.Equal(CloudFailure.NotConfigured, await CloudApp.FailureAsync(() => off.Get<CloudImportService>().ImportLinkAsync(user, kb, Url("/files/notes.txt"))));
        Assert.Equal(0, _requests);
    }
}
