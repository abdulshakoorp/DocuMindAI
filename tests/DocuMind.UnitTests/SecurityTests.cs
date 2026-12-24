using System.Net;
using DocuMind.Application.Common;
using DocuMind.Domain;
using DocuMind.Infrastructure;
using DocuMind.Infrastructure.Ai;
using DocuMind.Web.Components.Pages.Account;
using DocuMind.Web.Services;
using Microsoft.Extensions.Options;

namespace DocuMind.UnitTests;

public class EndpointPolicyTests
{
    private sealed class Monitor(AiOptions value) : IOptionsMonitor<AiOptions>
    {
        public AiOptions CurrentValue => value;
        public AiOptions Get(string? name) => value;
        public IDisposable? OnChange(Action<AiOptions, string?> listener) => null;
    }

    private static EndpointPolicy Policy(AiOptions? options = null) => new(new Monitor(options ?? new AiOptions()));

    [Theory]
    [InlineData("http://api.openai.com/v1")] // not HTTPS
    [InlineData("https://localhost/v1")]
    [InlineData("https://127.0.0.1/v1")]
    [InlineData("https://169.254.169.254/latest/meta-data")] // cloud metadata
    [InlineData("https://[::1]/v1")]
    [InlineData("https://10.0.0.5/v1")]
    [InlineData("https://evil.example.com/v1")]
    [InlineData("https://api.openai.com.evil.example/v1")]
    [InlineData("https://evilopenai.azure.com/")]
    [InlineData("https://user:pass@api.openai.com/v1")]
    [InlineData("https://api.openai.com:8443/v1")]
    [InlineData("https://api.openai.com/v1?x=1")]
    [InlineData("file:///etc/passwd")]
    [InlineData("gopher://api.openai.com")]
    [InlineData("api.openai.com")]
    public void Unsafe_endpoints_are_rejected(string endpoint) =>
        Assert.Throws<ValidationException>(() => Policy().Validate(AiProviderKind.OpenAICompatible, endpoint));

    [Fact]
    public void Known_providers_are_allowed_and_normalised()
    {
        Assert.Null(Policy().Validate(AiProviderKind.OpenAI, null));
        Assert.Equal("https://api.openai.com/v1", Policy().Validate(AiProviderKind.OpenAICompatible, "https://api.openai.com/v1/"));
        Assert.Equal("https://contoso.openai.azure.com/openai/v1", Policy().Validate(AiProviderKind.AzureOpenAI, "https://contoso.openai.azure.com/"));
    }

    [Fact]
    public void Azure_and_compatible_providers_need_an_endpoint() =>
        Assert.Throws<ValidationException>(() => Policy().Validate(AiProviderKind.AzureOpenAI, null));

    [Fact]
    public void A_configured_list_replaces_the_default_list()
    {
        var policy = Policy(new AiOptions { AllowedHosts = ["llm.internal.example"] });

        Assert.Equal("https://llm.internal.example/v1", policy.Validate(AiProviderKind.OpenAICompatible, "https://llm.internal.example/v1"));
        Assert.Throws<ValidationException>(() => policy.Validate(AiProviderKind.OpenAICompatible, "https://api.openai.com/v1"));
    }

    [Fact]
    public void A_local_model_server_needs_an_explicit_opt_in()
    {
        var policy = Policy(new AiOptions { TrustedPrivateHosts = ["localhost:11434"] });

        Assert.Equal("http://localhost:11434/v1", policy.Validate(AiProviderKind.OpenAICompatible, "http://localhost:11434/v1"));
        Assert.Throws<ValidationException>(() => policy.Validate(AiProviderKind.OpenAICompatible, "http://localhost:8080/v1"));
    }

    [Theory]
    [InlineData("127.0.0.1"), InlineData("10.1.2.3"), InlineData("172.16.0.1"), InlineData("172.31.255.255"), InlineData("192.168.1.1")]
    [InlineData("169.254.169.254"), InlineData("100.64.0.1"), InlineData("0.0.0.0"), InlineData("224.0.0.1"), InlineData("255.255.255.255")]
    [InlineData("::1"), InlineData("::"), InlineData("fe80::1"), InlineData("fc00::1"), InlineData("fd12:3456::1")]
    [InlineData("::ffff:127.0.0.1"), InlineData("::ffff:169.254.169.254"), InlineData("2002:7f00:1::1"), InlineData("64:ff9b::7f00:1")]
    public void Private_and_special_addresses_are_recognised(string address) => Assert.True(EndpointPolicy.IsPrivate(IPAddress.Parse(address)));

    [Theory]
    [InlineData("8.8.8.8"), InlineData("172.32.0.1"), InlineData("104.18.7.192"), InlineData("2606:4700::6812:7c0")]
    public void Public_addresses_are_allowed(string address) => Assert.False(EndpointPolicy.IsPrivate(IPAddress.Parse(address)));

    [Fact]
    public async Task A_host_that_resolves_to_a_private_address_is_blocked_when_connecting()
    {
        // "localhost" is on the allow-list here, but it resolves to loopback and has no private-host opt-in.
        var policy = Policy(new AiOptions { AllowedHosts = ["localhost"] });
        var context = new SocketsHttpConnectionContextFactory().Create("localhost", 443);

        await Assert.ThrowsAsync<EndpointBlockedException>(async () => await policy.ConnectAsync(context, CancellationToken.None));
    }

    private sealed class SocketsHttpConnectionContextFactory
    {
        public SocketsHttpConnectionContext Create(string host, int port)
        {
            var constructor = typeof(SocketsHttpConnectionContext).GetConstructors(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)[0];
            return (SocketsHttpConnectionContext)constructor.Invoke([new DnsEndPoint(host, port), new HttpRequestMessage()]);
        }
    }
}

public class MarkdownRendererTests
{
    private readonly MarkdownRenderer _renderer = new();

    [Theory]
    [InlineData("<script>alert(1)</script>")]
    [InlineData("<img src=x onerror=alert(1)>")]
    [InlineData("[click](javascript:alert(1))")]
    [InlineData("[click](data:text/html,<script>alert(1)</script>)")]
    [InlineData("![leak](https://attacker.example/?q=secret)")]
    [InlineData("<a href=\"https://x\" onclick=\"alert(1)\">x</a>")]
    [InlineData("<iframe src=\"https://attacker.example\"></iframe>")]
    [InlineData("<style>body{display:none}</style>")]
    [InlineData("<form action=\"https://attacker.example\"><input name=p></form>")]
    public void Dangerous_markup_never_reaches_the_page(string markdown)
    {
        var html = _renderer.Render(markdown).Value;

        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<img", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<iframe", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<style", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<form", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("href=\"javascript", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("href=\"data", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotMatch(@"<[^>]+\son\w+=", html);
    }

    [Fact]
    public void Ordinary_markdown_is_rendered()
    {
        var html = _renderer.Render("# Title\n\n**bold** and `code`\n\n| a | b |\n|---|---|\n| 1 | 2 |").Value;

        Assert.Contains("<h1>Title</h1>", html);
        Assert.Contains("<strong>bold</strong>", html);
        Assert.Contains("<table>", html);
    }

    [Fact]
    public void Links_to_other_sites_are_shown_as_text_with_their_real_address()
    {
        var disguised = _renderer.Render("Pay at [your bank's secure page](https://attacker.example/pay) today.").Value;
        var bare = _renderer.Render("Pay at https://attacker.example/pay today. Mail billing@attacker.example.").Value;

        Assert.Equal("<p>Pay at your bank's secure page (https://attacker.example/pay) today.</p>", disguised.Trim());
        Assert.DoesNotContain("<a", bare);
        Assert.Contains("https://attacker.example/pay", bare);
    }

    [Fact]
    public void Only_validated_citations_become_links()
    {
        var html = _renderer.Render("Paid at 1.5x [1]. Other [3]. Code `a[1]`.", "src-abc", [1]).Value;

        Assert.Contains("<a href=\"#src-abc-1\" class=\"cite\">[1]</a>", html);
        Assert.Contains("Other [3]", html);
        Assert.Contains("<code>a[1]</code>", html);
    }
}

public class InputSafetyTests
{
    [Theory]
    [InlineData(null, "/"), InlineData("", "/"), InlineData("/c/123", "/c/123"), InlineData("/", "/")]
    [InlineData("//evil.example", "/"), InlineData("/\\evil.example", "/"), InlineData("https://evil.example", "/"), InlineData("javascript:alert(1)", "/")]
    [InlineData("/ok\r\nSet-Cookie: x=1", "/")]
    public void Only_local_return_urls_are_followed(string? url, string expected) => Assert.Equal(expected, Login.LocalUrl(url));

    [Theory]
    [InlineData("report.pdf", "report.pdf")]
    [InlineData("C:\\Users\\me\\report.pdf", "report.pdf")]
    [InlineData("../../etc/passwd.txt", "passwd.txt")]
    [InlineData("a<b>:c?.txt", "abc.txt")]
    [InlineData("invoice\u202Efdp.exe.txt", "invoicefdp.exe.txt")] // right-to-left override
    [InlineData("  notes.md.  ", "notes.md")]
    public void Upload_names_are_reduced_to_a_safe_display_name(string input, string expected) => Assert.Equal(expected, Text.SafeFileName(input));

    [Theory]
    [InlineData(""), InlineData("..."), InlineData("/"), InlineData("\u0000")]
    public void A_name_with_nothing_usable_is_rejected(string input) => Assert.Throws<ValidationException>(() => Text.SafeFileName(input));

    [Fact]
    public void Long_names_keep_their_extension()
    {
        var name = Text.SafeFileName(new string('a', 400) + ".docx");

        Assert.Equal(200, name.Length);
        Assert.EndsWith(".docx", name);
    }
}
