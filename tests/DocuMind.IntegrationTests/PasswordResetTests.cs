using System.Net;
using System.Text.RegularExpressions;
using DocuMind.IntegrationTests.Support;

namespace DocuMind.IntegrationTests;

public sealed partial class PasswordResetTests(WebApp app) : IClassFixture<WebApp>
{
    private const string Neutral = "If an account exists for that address";
    private const string Invalid = "This reset link is not valid or has expired.";

    private string Outbox => Path.Combine(app.Root, "outbox");

    private IEnumerable<string> MessagesFor(string email) => !Directory.Exists(Outbox)
        ? []
        : Directory.GetFiles(Outbox, "*.txt").Select(File.ReadAllText).Where(text => text.StartsWith($"To: {email}\n", StringComparison.Ordinal));

    private async Task<string> WaitForMessageAsync(string email)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            if (MessagesFor(email).FirstOrDefault() is { } message)
            {
                return message;
            }
            await Task.Delay(50);
        }
        throw new TimeoutException($"No message for {email} was written to the outbox.");
    }

    /// <summary>Asks for a reset as an anonymous visitor would, and returns the path of the link from the message.</summary>
    private async Task<string> RequestLinkAsync(string email)
    {
        var response = await RequestAsync(app.NewClient(), email);
        Assert.Contains(Neutral, await response.Content.ReadAsStringAsync());
        return ResetLink().Match(await WaitForMessageAsync(email)).Groups[1].Value;
    }

    private static Task<HttpResponseMessage> RequestAsync(HttpClient client, string email) =>
        WebApp.PostFormAsync(client, "/account/forgot-password", "forgot-password", ("Input.Email", email));

    private static Task<HttpResponseMessage> ChooseAsync(HttpClient client, string link, string password, string? confirmation = null) =>
        WebApp.PostFormAsync(client, link, "reset-password", ("Input.Password", password), ("Input.ConfirmPassword", confirmation ?? password));

    private static async Task<bool> CanSignInAsync(HttpClient client, string email, string password) =>
        (await WebApp.PostFormAsync(client, "/account/login", "login", ("Input.Email", email), ("Input.Password", password))).StatusCode == HttpStatusCode.Redirect;

    private static async Task<string> TextAsync(HttpResponseMessage response) => WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());

    [Fact]
    public async Task The_sign_in_page_links_to_the_forgot_password_page()
    {
        var client = app.NewClient();

        Assert.Contains("href=\"/account/forgot-password\"", await client.GetStringAsync("/account/login"));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/account/forgot-password")).StatusCode);
    }

    [Fact]
    public async Task A_forgotten_password_can_be_replaced_through_the_link_which_then_stops_working()
    {
        var (_, email, oldPassword) = await app.RegisterAsync();
        var newPassword = WebApp.NewPassword();
        var client = app.NewClient();

        var link = await RequestLinkAsync(email);
        Assert.StartsWith("/account/reset-password?user=", link);
        Assert.DoesNotContain(email, link); // the address stays out of the URL

        var changed = await ChooseAsync(client, link, newPassword);

        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        Assert.Contains("Your password was changed.", await TextAsync(changed));
        Assert.False(await CanSignInAsync(app.NewClient(), email, oldPassword));
        Assert.True(await CanSignInAsync(app.NewClient(), email, newPassword));

        // Used once: opening it again is refused, and so is posting to it with a form token from another page.
        var reopened = await TextAsync(await client.GetAsync(link));
        Assert.Contains(Invalid, reopened);
        Assert.DoesNotContain("name=\"Input.Password\"", reopened);
        var formToken = FormToken().Match(await client.GetStringAsync("/account/login")).Groups[1].Value;
        var again = await WebApp.PostFormAsync(client, link, "reset-password", formToken, ("Input.Password", oldPassword), ("Input.ConfirmPassword", oldPassword));
        Assert.Contains(Invalid, await TextAsync(again));
        Assert.False(await CanSignInAsync(app.NewClient(), email, oldPassword));
        Assert.True(await CanSignInAsync(app.NewClient(), email, newPassword));
    }

    [Fact]
    public async Task Asking_for_an_unknown_address_looks_the_same_and_sends_nothing()
    {
        var (_, known, _) = await app.RegisterAsync();
        var unknown = WebApp.NewEmail();

        var forUnknown = await TextAsync(await RequestAsync(app.NewClient(), unknown));
        var forKnown = await TextAsync(await RequestAsync(app.NewClient(), known));

        Assert.Contains(Neutral, forUnknown);
        Assert.Equal(Visible(forUnknown), Visible(forKnown));
        // Messages are written in the order they were asked for, so once this one exists the other would too.
        await WaitForMessageAsync(known);
        Assert.Empty(MessagesFor(unknown));
    }

    [Fact]
    public async Task Repeated_requests_for_one_account_send_one_message()
    {
        var (_, email, _) = await app.RegisterAsync();
        var (_, other, _) = await app.RegisterAsync();

        await RequestAsync(app.NewClient(), email);
        await RequestAsync(app.NewClient(), email);
        await RequestAsync(app.NewClient(), email.ToUpperInvariant());
        await RequestAsync(app.NewClient(), other);

        await WaitForMessageAsync(other);
        Assert.Single(MessagesFor(email));
    }

    [Fact]
    public async Task A_link_works_only_for_the_account_it_was_issued_for()
    {
        var (_, alice, _) = await app.RegisterAsync();
        var (_, bob, bobPassword) = await app.RegisterAsync();
        var bobId = (await app.UserIdAsync(bob)).ToString("N");
        var link = await RequestLinkAsync(alice);
        var attempt = WebApp.NewPassword();
        var client = app.NewClient();
        var formToken = FormToken().Match(await client.GetStringAsync("/account/login")).Groups[1].Value;

        var forBob = UserParameter().Replace(link, $"user={bobId}");
        var tampered = link[..^4] + (link.EndsWith("AAAA", StringComparison.Ordinal) ? "BBBB" : "AAAA");
        var urls = new[] { forBob, tampered, "/account/reset-password", "/account/reset-password?user=not-an-id&code=%20", $"/account/reset-password?user={bobId}&code=bm90IGEgdG9rZW4" };

        foreach (var url in urls)
        {
            Assert.Contains(Invalid, await TextAsync(await client.GetAsync(url)));
            var post = await WebApp.PostFormAsync(client, url, "reset-password", formToken, ("Input.Password", attempt), ("Input.ConfirmPassword", attempt));
            Assert.Contains(Invalid, await TextAsync(post));
        }
        Assert.False(await CanSignInAsync(app.NewClient(), bob, attempt));
        Assert.True(await CanSignInAsync(app.NewClient(), bob, bobPassword));
        Assert.False(await CanSignInAsync(app.NewClient(), alice, attempt));
    }

    [Theory]
    [InlineData("short1!A", "short1!A", "at least 12 characters")]
    [InlineData("long-enough-password-1A!", "something-else-entirely", "do not match")]
    public async Task The_new_password_is_validated_and_the_link_survives_a_rejected_attempt(string password, string confirmation, string expected)
    {
        var (_, email, oldPassword) = await app.RegisterAsync();
        var link = await RequestLinkAsync(email);
        var client = app.NewClient();

        var rejected = await ChooseAsync(client, link, password, confirmation);

        Assert.Contains(expected, await TextAsync(rejected));
        Assert.True(await CanSignInAsync(app.NewClient(), email, oldPassword));
        var newPassword = WebApp.NewPassword();
        Assert.Contains("Your password was changed.", await TextAsync(await ChooseAsync(client, link, newPassword)));
        Assert.True(await CanSignInAsync(app.NewClient(), email, newPassword));
    }

    [Fact]
    public async Task A_locked_account_can_sign_in_again_after_a_reset()
    {
        var (_, email, _) = await app.RegisterAsync();
        var client = app.NewClient();
        for (var i = 0; i < 5; i++)
        {
            await CanSignInAsync(client, email, WebApp.NewPassword());
        }
        var newPassword = WebApp.NewPassword();

        await ChooseAsync(client, await RequestLinkAsync(email), newPassword);

        Assert.True(await CanSignInAsync(app.NewClient(), email, newPassword));
    }

    [Fact]
    public async Task A_reset_signs_the_browser_out()
    {
        var (client, email, _) = await app.RegisterAsync();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/")).StatusCode);

        await ChooseAsync(client, await RequestLinkAsync(email), WebApp.NewPassword());

        Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync("/")).StatusCode);
    }

    [Fact]
    public async Task Reset_forms_need_an_antiforgery_token()
    {
        var (_, email, _) = await app.RegisterAsync();
        var link = await RequestLinkAsync(email);
        var password = WebApp.NewPassword();

        var request = await WebApp.PostFormAsync(app.NewClient(), "/account/forgot-password", "forgot-password", token: null, ("Input.Email", email));
        var choose = await WebApp.PostFormAsync(app.NewClient(), link, "reset-password", token: null, ("Input.Password", password), ("Input.ConfirmPassword", password));

        Assert.Equal(HttpStatusCode.BadRequest, request.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, choose.StatusCode);
        Assert.False(await CanSignInAsync(app.NewClient(), email, password));
    }

    /// <summary>The page without the parts that differ on every request.</summary>
    private static string Visible(string html) => Regex.Replace(html, "<!--.*?-->|<meta name=\"csrf-token\"[^>]*>", "", RegexOptions.Singleline);

    [GeneratedRegex(@"https://documind\.test(/account/reset-password\?user=[0-9a-f]{32}&code=[A-Za-z0-9_-]+)")]
    private static partial Regex ResetLink();

    [GeneratedRegex("user=[0-9a-f]{32}")]
    private static partial Regex UserParameter();

    [GeneratedRegex("name=\"__RequestVerificationToken\" value=\"([^\"]+)\"")]
    private static partial Regex FormToken();
}

public sealed class SmtpWebApp : WebApp
{
    public FakeSmtpServer Smtp { get; } = new();

    protected override IEnumerable<(string Key, string Value)> Settings =>
    [
        ("Email:Delivery", "Smtp"), ("Email:Smtp:Host", "127.0.0.1"), ("Email:Smtp:Port", Smtp.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        ("Email:Smtp:Security", "None"), ("Email:From", "DocuMind <no-reply@documind.test>"), ("Email:PublicUrl", "https://docs.example.test/"),
    ];

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        await Smtp.DisposeAsync();
    }
}

public sealed class SmtpPasswordResetTests(SmtpWebApp app) : IClassFixture<SmtpWebApp>
{
    [Fact]
    public async Task With_a_mail_server_the_link_is_sent_by_email_and_starts_with_the_configured_address()
    {
        var (_, email, oldPassword) = await app.RegisterAsync();
        var client = app.NewClient();
        // Whatever host the request claims, the link must not follow it.
        client.DefaultRequestHeaders.Host = "evil.example";

        var response = await WebApp.PostFormAsync(client, "/account/forgot-password", "forgot-password", ("Input.Email", email));
        var page = await response.Content.ReadAsStringAsync();
        var mail = await app.Smtp.WaitForAsync(email);

        Assert.Contains("If an account exists for that address", page);
        Assert.DoesNotContain("outbox", page);
        Assert.Equal(("no-reply@documind.test", email), (mail.EnvelopeFrom, Assert.Single(mail.EnvelopeTo)));
        Assert.Contains("DocuMind", mail.From);
        Assert.Equal("Reset your DocuMind password", mail.Subject);
        Assert.DoesNotContain("evil.example", mail.Body);
        var link = System.Text.RegularExpressions.Regex.Match(mail.Body, @"https://docs\.example\.test(/account/reset-password\?\S+)").Groups[1].Value;
        Assert.NotEmpty(link);
        Assert.False(Directory.Exists(Path.Combine(app.Root, "outbox")));

        var newPassword = WebApp.NewPassword();
        var changed = await WebApp.PostFormAsync(app.NewClient(), link, "reset-password", ("Input.Password", newPassword), ("Input.ConfirmPassword", newPassword));

        Assert.Contains("Your password was changed.", await changed.Content.ReadAsStringAsync());
        var signIn = await WebApp.PostFormAsync(app.NewClient(), "/account/login", "login", ("Input.Email", email), ("Input.Password", newPassword));
        Assert.Equal(HttpStatusCode.Redirect, signIn.StatusCode);
        var oldSignIn = await WebApp.PostFormAsync(app.NewClient(), "/account/login", "login", ("Input.Email", email), ("Input.Password", oldPassword));
        Assert.Equal(HttpStatusCode.OK, oldSignIn.StatusCode);
    }
}

public sealed class StrictPasswordResetTests(StrictWebApp app) : IClassFixture<StrictWebApp>
{
    [Fact]
    public async Task Reset_requests_are_rate_limited()
    {
        var client = app.NewClient();
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 6; i++)
        {
            statuses.Add((await WebApp.PostFormAsync(client, "/account/forgot-password", "forgot-password", ("Input.Email", WebApp.NewEmail()))).StatusCode);
        }

        Assert.Contains(HttpStatusCode.TooManyRequests, statuses);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/account/forgot-password")).StatusCode);
    }
}
