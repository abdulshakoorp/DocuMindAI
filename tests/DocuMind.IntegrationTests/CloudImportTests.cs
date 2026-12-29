using System.Text;
using DocuMind.Application.Cloud;
using DocuMind.Application.Common;
using DocuMind.Domain;
using DocuMind.IntegrationTests.Support;
using DocuMind.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace DocuMind.IntegrationTests;

public sealed class CloudImportTests : IAsyncLifetime
{
    private CloudApp _app = default!;

    public static TheoryData<string> Services => ["onedrive", "googledrive", "dropbox"];

    public async ValueTask InitializeAsync() => _app = await CloudApp.CreateAsync(("Uploads:MaxFileSizeMb", "1"), ("CloudStorage:TimeoutSeconds", "5"));
    public ValueTask DisposeAsync() => _app.DisposeAsync();

    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    [Theory, MemberData(nameof(Services))]
    public async Task Uploaded_and_imported_documents_are_both_searched_and_cited(string service)
    {
        var (userId, kb) = await _app.ConnectedUserAsync(service);
        var file = _app.Cloud.AddFile("Policies", "travel.md", Bytes("# Travel\n\n## 1 Hotels\n\nHotel costs are refunded up to 180 euros per night."));

        await _app.App.UploadAsync(userId, kb, "handbook.md", Sample.Handbook); // from the computer
        var result = await _app.ImportAsync(userId, service, kb, file); // from the cloud
        await _app.App.RunJobsAsync();

        Assert.Equal((CloudImportOutcome.Added, "travel.md"), (result.Outcome, result.Name));
        var documents = await _app.App.Documents.ListAsync(userId, kb);
        Assert.Equal(["handbook.md", "travel.md"], documents.Select(d => d.Name).Order());
        Assert.All(documents, d => Assert.Equal(DocumentStatus.Completed, d.Status));
        var (fromUpload, _) = await _app.App.AskAsync(userId, kb, "How is overtime paid?");
        var (fromCloud, _) = await _app.App.AskAsync(userId, kb, "How much are hotel costs refunded per night?");
        Assert.Contains(fromUpload.Citations, c => c.DocumentName == "handbook.md");
        Assert.Contains(fromCloud.Citations, c => c.DocumentName == "travel.md");
    }

    [Theory, MemberData(nameof(Services))]
    public async Task Folders_are_browsed_page_by_page(string service)
    {
        var (userId, _) = await _app.ConnectedUserAsync(service);
        _app.Cloud.PageSize = 2;
        _app.Cloud.AddFolder(null, "Reports");
        _app.Cloud.AddFolder("Reports", "2026");
        var deep = _app.Cloud.AddFile("2026", "O'Brien \u00e9t\u00e9.txt", Bytes("deep"));
        foreach (var name in new[] { "a.txt", "b.pdf", "c.md", "d.docx" })
        {
            _app.Cloud.AddFile(null, name, Bytes("x"));
        }

        var top = new List<CloudEntry>();
        string? page = null;
        do
        {
            var listing = await _app.Imports.BrowseAsync(userId, service, null, page);
            top.AddRange(listing.Entries);
            page = listing.NextPage;
        }
        while (page != null);
        var reports = await _app.Imports.BrowseAsync(userId, service, top.Single(e => e.IsFolder).Id);
        var year = await _app.Imports.BrowseAsync(userId, service, Assert.Single(reports.Entries).Id);

        Assert.Equal(["Reports", "a.txt", "b.pdf", "c.md", "d.docx"], top.Select(e => e.Name).OrderBy(n => n.Contains('.')).ThenBy(n => n));
        var entry = Assert.Single(year.Entries);
        Assert.Equal((deep.Name, CloudApp.IdOf(service, deep), null), (entry.Name, entry.Id, entry.Blocked));
        Assert.Null(year.NextPage);
    }

    [Theory, MemberData(nameof(Services))]
    public async Task Files_that_cannot_be_imported_are_shown_with_the_reason_and_refused(string service)
    {
        var (userId, kb) = await _app.ConnectedUserAsync(service);
        var image = _app.Cloud.AddFile(null, "photo.jpg", Bytes("x"));
        var large = _app.Cloud.AddFile(null, "large.txt", new byte[1024 * 1024 + 1]);
        var empty = _app.Cloud.AddFile(null, "empty.txt", []);

        var entries = (await _app.Imports.BrowseAsync(userId, service)).Entries.ToDictionary(e => e.Name, e => e.Blocked);

        Assert.Equal("This file type is not supported.", entries["photo.jpg"]);
        Assert.Equal("Larger than the 1 MB limit.", entries["large.txt"]);
        Assert.Equal("The file is empty.", entries["empty.txt"]);
        foreach (var file in new[] { image, large, empty })
        {
            await Assert.ThrowsAsync<ValidationException>(() => _app.ImportAsync(userId, service, kb, file)); // whatever the page allowed
        }
        await Assert.ThrowsAsync<ValidationException>(() => _app.ImportAsync(userId, service, kb, _app.Cloud.AddFolder(null, "folder")));
        Assert.Empty(await _app.App.Documents.ListAsync(userId, kb));
        Assert.DoesNotContain(_app.Cloud.Requests, r => r.Path.Contains("/content") || r.Path.Contains("download") || r.Query.Contains("alt=media"));
    }

    [Theory, MemberData(nameof(Services))]
    public async Task Importing_again_skips_an_unchanged_file_and_versions_a_changed_one(string service)
    {
        var (userId, kb) = await _app.ConnectedUserAsync(service);
        var file = _app.Cloud.AddFile(null, "plan.txt", Bytes("First plan."));
        await _app.ImportAsync(userId, service, kb, file);

        Assert.Equal(CloudImportOutcome.Unchanged, (await _app.ImportAsync(userId, service, kb, file)).Outcome);
        _app.Cloud.Change(file, Bytes("Second plan."));
        Assert.Equal(CloudImportOutcome.Updated, (await _app.ImportAsync(userId, service, kb, file)).Outcome);

        var document = Assert.Single(await _app.App.Documents.ListAsync(userId, kb));
        Assert.Equal(2, document.VersionNumber);

        // The same content from the computer is still recognised as a duplicate, exactly as between two uploads.
        await Assert.ThrowsAsync<ConflictException>(() => _app.App.UploadAsync(userId, kb, "copy.txt", "Second plan."));
    }

    [Fact]
    public async Task Replacing_an_imported_file_from_the_computer_ends_the_link_to_the_cloud()
    {
        var (userId, kb) = await _app.ConnectedUserAsync("onedrive");
        var file = _app.Cloud.AddFile(null, "plan.txt", Bytes("Cloud plan."));
        await _app.ImportAsync(userId, "onedrive", kb, file);
        var document = Assert.Single(await _app.App.Documents.ListAsync(userId, kb));

        await _app.App.UploadAsync(userId, kb, "plan.txt", "Local plan.", replace: document.Id);
        Assert.Equal(CloudImportOutcome.Added, (await _app.ImportAsync(userId, "onedrive", kb, file)).Outcome);

        Assert.Equal(2, (await _app.App.Documents.ListAsync(userId, kb)).Count); // the local version was not overwritten
    }

    [Fact]
    public async Task Google_docs_are_exported_as_word_documents()
    {
        var (userId, kb) = await _app.ConnectedUserAsync("googledrive");
        var file = _app.Cloud.AddFile(null, "Minutes", SampleFiles.Docx(body => body.Append(SampleFiles.Paragraph("The meeting starts at nine."))), googleDoc: true);
        _app.Cloud.AddFile(null, "budget.gsheet", Bytes("x"));

        var entries = (await _app.Imports.BrowseAsync(userId, "googledrive")).Entries;
        await _app.ImportAsync(userId, "googledrive", kb, file);
        Assert.Equal(CloudImportOutcome.Unchanged, (await _app.ImportAsync(userId, "googledrive", kb, file)).Outcome);
        await _app.App.RunJobsAsync();

        Assert.Null(entries.Single(e => e.Name == "Minutes.docx").Blocked);
        Assert.Contains("Google Docs", entries.Single(e => e.Name == "budget.gsheet").Blocked);
        var document = Assert.Single(await _app.App.Documents.ListAsync(userId, kb));
        Assert.Equal(("Minutes.docx", DocumentStatus.Completed), (document.Name, document.Status));
    }

    [Fact]
    public async Task The_onedrive_download_address_never_sees_the_access_token()
    {
        var (userId, kb) = await _app.ConnectedUserAsync("onedrive");

        await _app.ImportAsync(userId, "onedrive", kb, _app.Cloud.AddFile(null, "a.txt", Bytes("text")));

        var download = Assert.Single(_app.Cloud.Requests, r => r.Host == "my.microsoftpersonalcontent.com");
        Assert.True(string.IsNullOrEmpty(download.Authorization));
    }

    [Fact]
    public async Task Onedrive_may_also_send_the_file_without_a_redirect()
    {
        var (userId, kb) = await _app.ConnectedUserAsync("onedrive");
        _app.Cloud.DirectDownloads = true;

        await _app.ImportAsync(userId, "onedrive", kb, _app.Cloud.AddFile(null, "a.txt", Bytes("text")));

        Assert.Single(await _app.App.Documents.ListAsync(userId, kb));
        Assert.DoesNotContain(_app.Cloud.Requests, r => r.Host == "my.microsoftpersonalcontent.com");
    }

    [Theory]
    [InlineData("http://169.254.169.254/latest/meta-data")]
    [InlineData("http://graph.microsoft.com/file")]
    [InlineData("https://evil.example/file")]
    [InlineData("https://127.0.0.1/file")]
    public async Task A_redirect_to_an_address_that_is_not_allowed_is_refused(string target)
    {
        var (userId, kb) = await _app.ConnectedUserAsync("onedrive");
        _app.Cloud.DownloadRedirect = target;

        var error = await Assert.ThrowsAsync<CloudStorageException>(() => _app.ImportAsync(userId, "onedrive", kb, _app.Cloud.AddFile(null, "a.txt", Bytes("text"))));

        Assert.Equal(CloudFailure.Rejected, error.Failure);
        Assert.DoesNotContain(new Uri(target).Host, error.Message);
        Assert.Empty(await _app.App.Documents.ListAsync(userId, kb));
    }

    [Theory, MemberData(nameof(Services))]
    public async Task One_failure_does_not_affect_the_other_files_and_leaves_nothing_behind(string service)
    {
        var (userId, kb) = await _app.ConnectedUserAsync(service);
        var broken = _app.Cloud.AddFile(null, "broken.txt", Bytes(new string('x', 300_000)));
        var disguised = _app.Cloud.AddFile(null, "disguised.pdf", Bytes("This is not a PDF."));
        var fine = _app.Cloud.AddFile(null, "fine.txt", Bytes("All good."));

        _app.Cloud.BreakDownloads = true;
        Assert.Equal(CloudFailure.Unavailable, await CloudApp.FailureAsync(() => _app.ImportAsync(userId, service, kb, broken)));
        _app.Cloud.BreakDownloads = false;
        await Assert.ThrowsAsync<ValidationException>(() => _app.ImportAsync(userId, service, kb, disguised));
        await _app.ImportAsync(userId, service, kb, fine);

        Assert.Equal("fine.txt", Assert.Single(await _app.App.Documents.ListAsync(userId, kb)).Name);
        Assert.Empty(_app.StagedFiles);
        Assert.Single(Directory.GetFiles(Path.Combine(_app.App.Root, "files"), "*", SearchOption.AllDirectories));
    }

    [Theory, MemberData(nameof(Services))]
    public async Task Problems_at_the_service_are_retried_and_then_explained(string service)
    {
        var (userId, kb) = await _app.ConnectedUserAsync(service);
        var file = _app.Cloud.AddFile(null, "a.txt", Bytes("text"));

        _app.Cloud.Trouble = (1, 429, 0);
        await _app.Imports.BrowseAsync(userId, service);

        _app.Cloud.Trouble = (1, 429, 120); // too long to wait for
        var limited = await Assert.ThrowsAsync<CloudStorageException>(() => _app.Imports.BrowseAsync(userId, service));
        Assert.Equal(CloudFailure.RateLimited, limited.Failure);
        Assert.Contains("2 min", limited.Message);

        _app.Cloud.Trouble = (3, 503, 0);
        Assert.Equal(CloudFailure.Unavailable, await CloudApp.FailureAsync(() => _app.Imports.BrowseAsync(userId, service)));

        _app.Cloud.Trouble = (1, 403, 0);
        var refused = await Assert.ThrowsAsync<CloudStorageException>(() => _app.Imports.BrowseAsync(userId, service));
        Assert.Equal(CloudFailure.NotPermitted, refused.Failure);
        Assert.DoesNotContain("Details", refused.Message);

        _app.Cloud.Files.Clear();
        Assert.Equal(CloudFailure.NotFound, await CloudApp.FailureAsync(() => _app.ImportAsync(userId, service, kb, file)));
    }

    [Fact]
    public async Task Another_users_knowledge_base_and_odd_ids_are_refused_before_anything_is_requested()
    {
        var (alice, _) = await _app.ConnectedUserAsync("onedrive");
        var (_, bobsKb) = await _app.ConnectedUserAsync("onedrive", "bob");
        var file = _app.Cloud.AddFile(null, "a.txt", Bytes("text"));
        _app.Cloud.Requests.Clear();

        await Assert.ThrowsAsync<NotFoundException>(() => _app.ImportAsync(alice, "onedrive", bobsKb, file));
        foreach (var id in new[] { "", "..", "a/b", "a\\b", "a\nb", new string('a', 500) })
        {
            await Assert.ThrowsAsync<NotFoundException>(() => _app.Imports.BrowseAsync(alice, "onedrive", id));
        }
        Assert.Empty(_app.Cloud.Requests);
        Assert.Equal(0, await _app.App.QueryAsync(db => db.Documents.CountAsync()));
    }

    [Fact]
    public async Task Progress_is_reported_and_leaving_stops_the_import()
    {
        var (userId, kb) = await _app.ConnectedUserAsync("dropbox");
        var file = _app.Cloud.AddFile(null, "a.txt", Bytes(new string('x', 400_000)));
        using var leaving = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _app.Imports.ImportAsync(userId, "dropbox", kb, CloudApp.IdOf("dropbox", file), new Callback(_ => leaving.Cancel()), leaving.Token));
        Assert.Empty(await _app.App.Documents.ListAsync(userId, kb));
        Assert.Empty(_app.StagedFiles);

        long last = 0;
        await _app.ImportAsync(userId, "dropbox", kb, file, new Callback(total => last = total));
        Assert.Equal(400_000, last);
    }

    [Fact]
    public async Task Imports_are_limited_per_user()
    {
        await using var app = await CloudApp.CreateAsync(("Uploads:MaxCloudImportsPerMinute", "2"));
        var (userId, kb) = await app.ConnectedUserAsync("dropbox");
        for (var i = 0; i < 2; i++)
        {
            await app.ImportAsync(userId, "dropbox", kb, app.Cloud.AddFile(null, $"{i}.txt", Bytes($"text {i}")));
        }

        await Assert.ThrowsAsync<RateLimitedException>(() => app.ImportAsync(userId, "dropbox", kb, app.Cloud.AddFile(null, "3.txt", Bytes("text 3"))));
        await app.App.UploadAsync(userId, kb, "local.txt", "Uploads do not count."); // and are not affected
    }

    private sealed class Callback(Action<long> action) : IProgress<long>
    {
        public void Report(long value) => action(value);
    }
}
