using System.Net;
using System.Text;
using System.Text.Json;
using DocuMind.Application.Documents;
using DocuMind.Application.KnowledgeBases;
using DocuMind.Domain;
using DocuMind.Infrastructure.Persistence;
using DocuMind.IntegrationTests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DocuMind.IntegrationTests;

public sealed class WebTests(WebApp app) : IClassFixture<WebApp>
{
    /// <summary>Where a redirect leads. Fails if it leaves the site.</summary>
    private static string Location(HttpResponseMessage response)
    {
        var location = new Uri(new Uri("https://documind.test"), response.Headers.Location!);
        Assert.Equal("documind.test", location.Host);
        return location.PathAndQuery;
    }

    [Fact]
    public async Task The_application_starts_healthy_on_its_own_data_folder()
    {
        var client = app.NewClient();

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
        var ready = await client.GetAsync("/health/ready");
        Assert.Equal((HttpStatusCode.OK, "Healthy"), (ready.StatusCode, await ready.Content.ReadAsStringAsync()));
        await using var db = await app.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        Assert.Equal(!db.Database.IsSqlite(), db.Database.IsSqlServer());
        Assert.Equal(db.Database.IsSqlite(), File.Exists(Path.Combine(app.Root, "documind.db")));
        if (!db.Database.IsSqlite())
        {
            return;
        }

        // Asked of the database itself: the -wal file comes and goes as connections close, so its presence proves nothing.
        Assert.Equal("wal", db.Database.SqlQueryRaw<string>("PRAGMA journal_mode").AsEnumerable().Single());
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/knowledge-bases")]
    [InlineData("/settings")]
    [InlineData("/usage")]
    [InlineData("/account/profile")]
    [InlineData("/documents/0193e0a5-7b1c-7000-8000-000000000001")]
    [InlineData("/_blazor/negotiate")]
    [InlineData("/no-such-page")]
    public async Task Anonymous_visitors_are_sent_to_the_sign_in_page(string url)
    {
        var response = await app.NewClient().GetAsync(url);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.StartsWith("/account/login?ReturnUrl=", Location(response));
    }

    [Fact]
    public async Task Anonymous_api_calls_are_refused()
    {
        var client = app.NewClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync($"/api/documents/{Guid.NewGuid()}/content")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await WebApp.UploadAsync(client, Guid.NewGuid(), "a.txt", "text"u8.ToArray(), null)).StatusCode);
    }

    [Fact]
    public async Task Responses_carry_the_security_headers()
    {
        var response = await app.NewClient().GetAsync("/account/login");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var csp = string.Join(";", response.Headers.GetValues("Content-Security-Policy"));
        Assert.Contains("default-src 'self'", csp);
        Assert.Contains("script-src 'self'", csp);
        Assert.Contains("frame-ancestors 'none'", csp);
        Assert.DoesNotContain("unsafe-inline", csp);
        Assert.DoesNotContain("unsafe-eval", csp);
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("DENY", response.Headers.GetValues("X-Frame-Options").Single());
        Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
        Assert.NotEmpty(response.Headers.GetValues("X-Correlation-ID").Single());
        Assert.Contains("max-age=", response.Headers.GetValues("Strict-Transport-Security").Single());

        // No inline script or style in the page itself either.
        var html = await response.Content.ReadAsStringAsync();
        Assert.DoesNotMatch(@"<script(?![^>]*\bsrc=)[^>]*>\s*\S", html);
        Assert.DoesNotMatch(@"\sstyle=""", html);
        Assert.DoesNotMatch(@"\son\w+=""", html);
    }

    [Fact]
    public async Task A_visitor_can_register_sign_out_and_sign_in_again()
    {
        var (client, email, password) = await app.RegisterAsync();

        var home = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, home.StatusCode);
        Assert.Contains("csrf-token", await home.Content.ReadAsStringAsync());

        var signOut = new HttpRequestMessage(HttpMethod.Post, "/account/logout");
        signOut.Headers.Add("X-CSRF-TOKEN", await WebApp.CsrfTokenAsync(client));
        Assert.Equal("/account/login", Location(await client.SendAsync(signOut)));
        Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync("/")).StatusCode);

        var signIn = await WebApp.PostFormAsync(client, "/account/login?ReturnUrl=%2Fusage", "login", ("Input.Email", email), ("Input.Password", password));
        Assert.Equal((HttpStatusCode.Redirect, "/usage"), (signIn.StatusCode, Location(signIn)));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/usage")).StatusCode);
    }

    [Fact]
    public async Task The_session_cookie_is_protected()
    {
        var client = app.NewClient();
        var password = WebApp.NewPassword();
        var response = await WebApp.PostFormAsync(client, "/account/register", "register",
            ("Input.Email", WebApp.NewEmail()), ("Input.Password", password), ("Input.ConfirmPassword", password));

        var cookie = response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("documind.auth=", StringComparison.Ordinal)).ToLowerInvariant();

        Assert.Contains("httponly", cookie);
        Assert.Contains("secure", cookie);
        Assert.Contains("samesite=lax", cookie);
    }

    [Theory]
    [InlineData("short1!A", "short1!A", "at least 12 characters")]
    [InlineData("long-enough-password-1A!", "something-else-entirely", "do not match")]
    public async Task Registration_validates_the_password(string password, string confirmation, string expected)
    {
        var client = app.NewClient();

        var response = await WebApp.PostFormAsync(client, "/account/register", "register",
            ("Input.Email", WebApp.NewEmail()), ("Input.Password", password), ("Input.ConfirmPassword", confirmation));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(expected, WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync()));
        Assert.DoesNotContain(response.Headers, h => h.Key == "Set-Cookie" && h.Value.Any(v => v.StartsWith("documind.auth=", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_failed_sign_in_does_not_reveal_whether_the_account_exists()
    {
        var (_, email, _) = await app.RegisterAsync();
        var client = app.NewClient();

        var wrongPassword = await WebApp.PostFormAsync(client, "/account/login", "login", ("Input.Email", email), ("Input.Password", WebApp.NewPassword()));
        var unknownUser = await WebApp.PostFormAsync(client, "/account/login", "login", ("Input.Email", WebApp.NewEmail()), ("Input.Password", WebApp.NewPassword()));

        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), (wrongPassword.StatusCode, unknownUser.StatusCode));
        Assert.Contains("The email or password is incorrect.", await wrongPassword.Content.ReadAsStringAsync());
        Assert.Contains("The email or password is incorrect.", await unknownUser.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync("/")).StatusCode);
    }

    [Fact]
    public async Task An_account_is_locked_after_repeated_wrong_passwords()
    {
        var (_, email, password) = await app.RegisterAsync();
        var client = app.NewClient();
        for (var i = 0; i < 5; i++)
        {
            await WebApp.PostFormAsync(client, "/account/login", "login", ("Input.Email", email), ("Input.Password", WebApp.NewPassword()));
        }

        var response = await WebApp.PostFormAsync(client, "/account/login", "login", ("Input.Email", email), ("Input.Password", password));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Too many failed attempts", await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("https://evil.example/")]
    [InlineData("//evil.example/")]
    [InlineData("/\\evil.example/")]
    public async Task Signing_in_never_redirects_to_another_site(string returnUrl)
    {
        var (_, email, password) = await app.RegisterAsync();

        var response = await WebApp.PostFormAsync(app.NewClient(), $"/account/login?ReturnUrl={Uri.EscapeDataString(returnUrl)}", "login",
            ("Input.Email", email), ("Input.Password", password));

        Assert.Equal((HttpStatusCode.Redirect, "/"), (response.StatusCode, Location(response)));
    }

    [Fact]
    public async Task Forms_without_a_valid_antiforgery_token_are_rejected()
    {
        var (client, email, password) = await app.RegisterAsync();
        var anonymous = app.NewClient();

        var login = await WebApp.PostFormAsync(anonymous, "/account/login", "login", token: null, ("Input.Email", email), ("Input.Password", password));
        var logout = await client.PostAsync("/account/logout", null);
        var forged = new HttpRequestMessage(HttpMethod.Post, "/account/logout");
        var (other, _, _) = await app.RegisterAsync();
        forged.Headers.Add("X-CSRF-TOKEN", await WebApp.CsrfTokenAsync(other)); // a token issued to someone else

        Assert.Equal(HttpStatusCode.BadRequest, login.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, logout.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(forged)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/")).StatusCode); // still signed in
    }

    [Fact]
    public async Task An_uploaded_file_is_processed_in_the_background_and_can_be_downloaded_by_its_owner_only()
    {
        var (alice, aliceEmail, _) = await app.RegisterAsync();
        var aliceId = await app.UserIdAsync(aliceEmail);
        await app.Get<DocuMind.Application.Ai.ProviderSettingsService>().SaveAsync(aliceId,
            new() { Name = "Test", ApiKey = "sk-test-1234567890abcd", ChatModel = "fake-chat", EmbeddingModel = "fake-embedding" });
        var kb = await app.Get<KnowledgeBaseService>().SaveAsync(aliceId, null, "Handbook", null);
        var token = await WebApp.CsrfTokenAsync(alice);

        var upload = await WebApp.UploadAsync(alice, kb, "handbook.md", Encoding.UTF8.GetBytes(Sample.Handbook), token);

        Assert.Equal(HttpStatusCode.OK, upload.StatusCode);
        var id = JsonDocument.Parse(await upload.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();

        // The hosted worker picks the job up on its own.
        var documents = app.Get<DocumentService>();
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while ((await documents.GetAsync(aliceId, id)).IsBusy && DateTime.UtcNow < deadline)
        {
            await Task.Delay(100);
        }
        var document = await documents.GetAsync(aliceId, id);
        Assert.Equal((DocumentStatus.Completed, true), (document.Status, document.IsSearchable));
        Assert.Equal(document.ChunkCount, await app.Get<DocuMind.Application.Abstractions.IVectorStore>().CountByDocumentAsync(aliceId, id));

        var download = await alice.GetAsync($"/api/documents/{id}/content?download=true");
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal(Sample.Handbook, await download.Content.ReadAsStringAsync());
        Assert.Equal("attachment", download.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Equal("handbook.md", download.Content.Headers.ContentDisposition.FileNameStar ?? download.Content.Headers.ContentDisposition.FileName);

        // Shown in the browser, it is never served as something a browser would render or run.
        var inline = await alice.GetAsync($"/api/documents/{id}/content");
        Assert.Equal("attachment", inline.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Equal("nosniff", inline.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("sandbox; default-src 'none'", inline.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Contains("no-store", inline.Headers.GetValues("Cache-Control").Single());

        var (bob, bobEmail, _) = await app.RegisterAsync();
        var bobToken = await WebApp.CsrfTokenAsync(bob);
        Assert.Equal(HttpStatusCode.NotFound, (await bob.GetAsync($"/api/documents/{id}/content")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await WebApp.UploadAsync(bob, kb, "mine.txt", "Bob's text."u8.ToArray(), bobToken)).StatusCode);
        var bobKb = await app.Get<KnowledgeBaseService>().SaveAsync(await app.UserIdAsync(bobEmail), null, "Bob", null);
        Assert.Equal(HttpStatusCode.NotFound, (await WebApp.UploadAsync(bob, bobKb, "mine.txt", "Bob's text."u8.ToArray(), bobToken, $"?replace={id}")).StatusCode);
        Assert.Single(await documents.ListAsync(aliceId, kb));
    }

    [Fact]
    public async Task Uploads_are_validated_at_the_http_boundary()
    {
        var (client, email, _) = await app.RegisterAsync();
        var kb = await app.Get<KnowledgeBaseService>().SaveAsync(await app.UserIdAsync(email), null, "Handbook", null);
        var token = await WebApp.CsrfTokenAsync(client);

        var noToken = await WebApp.UploadAsync(client, kb, "a.txt", "text"u8.ToArray(), null);
        var wrongToken = await WebApp.UploadAsync(client, kb, "a.txt", "text"u8.ToArray(), "not-a-token");
        var unsupported = await WebApp.UploadAsync(client, kb, "tool.exe", "MZ"u8.ToArray(), token);
        var disguised = await WebApp.UploadAsync(client, kb, "fake.pdf", "plain text"u8.ToArray(), token);
        var tooLarge = await WebApp.UploadAsync(client, kb, "big.txt", Encoding.ASCII.GetBytes(new string('a', 1024 * 1024 + 10)), token);
        var traversal = await WebApp.UploadAsync(client, kb, "..\\..\\evil.txt", "Harmless text."u8.ToArray(), token);
        var notMultipart = new HttpRequestMessage(HttpMethod.Post, $"/api/knowledge-bases/{kb}/documents") { Content = new StringContent("text") };
        notMultipart.Headers.Add("X-CSRF-TOKEN", token);

        Assert.Equal(HttpStatusCode.BadRequest, noToken.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, wrongToken.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, unsupported.StatusCode);
        Assert.Contains("not a supported type", await unsupported.Content.ReadAsStringAsync());
        Assert.Equal("application/problem+json", unsupported.Content.Headers.ContentType!.MediaType);
        Assert.Equal(HttpStatusCode.BadRequest, disguised.StatusCode);
        Assert.Contains(tooLarge.StatusCode, new[] { HttpStatusCode.BadRequest, HttpStatusCode.RequestEntityTooLarge });
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await client.SendAsync(notMultipart)).StatusCode);

        // A path in the file name is reduced to the name; nothing is written outside the storage folder.
        Assert.Equal(HttpStatusCode.OK, traversal.StatusCode);
        Assert.Equal("evil.txt", JsonDocument.Parse(await traversal.Content.ReadAsStringAsync()).RootElement.GetProperty("name").GetString());
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(app.Root)!, "evil.txt", SearchOption.TopDirectoryOnly));
        Assert.Single(await app.Get<DocumentService>().ListAsync(await app.UserIdAsync(email), kb));
    }

    [Fact]
    public async Task Errors_do_not_expose_internal_details()
    {
        var (client, _, _) = await app.RegisterAsync();

        var missing = await client.GetAsync($"/api/documents/{Guid.NewGuid()}/content");
        var page = await client.GetAsync("/no-such-page");

        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("nosniff", missing.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Contains("default-src 'self'", missing.Headers.GetValues("Content-Security-Policy").Single());
        Assert.NotEmpty(missing.Headers.GetValues("X-Correlation-ID").Single());
        var body = await missing.Content.ReadAsStringAsync();
        Assert.DoesNotContain("Exception", body);
        Assert.DoesNotContain("   at ", body);
        Assert.Equal(HttpStatusCode.NotFound, page.StatusCode);
        Assert.Contains("not found", await page.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
    }
}

public sealed class StrictWebTests(StrictWebApp app) : IClassFixture<StrictWebApp>
{
    [Fact]
    public async Task Registration_can_be_switched_off()
    {
        var client = app.NewClient();
        var page = await client.GetStringAsync("/account/register");
        Assert.DoesNotContain("name=\"Input.Password\"", page);

        // Posting the form anyway creates nothing.
        var loginPage = await client.GetStringAsync("/account/login");
        var token = System.Text.RegularExpressions.Regex.Match(loginPage, "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"").Groups[1].Value;
        var (email, password) = (WebApp.NewEmail(), WebApp.NewPassword());
        var response = await WebApp.PostFormAsync(client, "/account/register", "register", token,
            ("Input.Email", email), ("Input.Password", password), ("Input.ConfirmPassword", password));

        Assert.NotEqual(HttpStatusCode.Redirect, response.StatusCode);
        using var scope = app.Services.CreateScope();
        Assert.Null(await scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<DocuMind.Infrastructure.Identity.ApplicationUser>>().FindByEmailAsync(email));
    }

    [Fact]
    public async Task Sign_in_attempts_are_rate_limited()
    {
        var client = app.NewClient();
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 6; i++)
        {
            statuses.Add((await WebApp.PostFormAsync(client, "/account/login", "login", ("Input.Email", WebApp.NewEmail()), ("Input.Password", WebApp.NewPassword()))).StatusCode);
        }

        Assert.Contains(HttpStatusCode.TooManyRequests, statuses);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/account/login")).StatusCode); // reading the page is not limited
    }
}
