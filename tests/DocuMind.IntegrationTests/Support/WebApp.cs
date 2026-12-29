using System.Net;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using DocuMind.Application.Abstractions;
using DocuMind.Infrastructure.Identity;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DocuMind.IntegrationTests.Support;

/// <summary>The whole web application, in memory, on a throw-away data folder. Only the AI provider is replaced.</summary>
public partial class WebApp : WebApplicationFactory<Program>
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "documind-tests", "web-" + Guid.NewGuid().ToString("N"));

    private readonly TestDatabase _database = TestDatabase.Default();

    protected virtual IEnumerable<(string Key, string Value)> Settings => [];

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Production");
        builder.UseSetting("Storage:RootPath", Root);
        builder.UseSetting("Seed:Enabled", "false");
        builder.UseSetting("Processing:PollSeconds", "0.2");
        builder.UseSetting("Uploads:MaxFileSizeMb", "1");
        builder.UseSetting("RateLimits:SignInAttemptsPerMinute", "1000");
        builder.UseSetting("Serilog:MinimumLevel:Default", "Warning");
        foreach (var (key, value) in _database.Settings.Concat(Settings))
        {
            builder.UseSetting(key, value);
        }
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IAiClientFactory>();
            services.AddSingleton<IAiClientFactory>(new FakeAiClientFactory());
        });
    }

    public HttpClient NewClient() => CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://documind.test"), AllowAutoRedirect = false, HandleCookies = true });

    public T Get<T>() where T : notnull => Services.GetRequiredService<T>();

    public async Task<Guid> UserIdAsync(string email)
    {
        using var scope = Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().FindByEmailAsync(email))!.Id;
    }

    public static string NewEmail() => $"user-{Guid.NewGuid():N}@example.test";

    public static string NewPassword() => $"Pw-{Guid.NewGuid():N}-aZ9!";

    /// <summary>Registers a new account through the real form and returns a signed-in client.</summary>
    public async Task<(HttpClient Client, string Email, string Password)> RegisterAsync()
    {
        var client = NewClient();
        var (email, password) = (NewEmail(), NewPassword());
        var response = await PostFormAsync(client, "/account/register", "register",
            ("Input.Email", email), ("Input.Password", password), ("Input.ConfirmPassword", password));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return (client, email, password);
    }

    /// <summary>Loads the page, copies its antiforgery token and posts the form, as a browser would.</summary>
    public static async Task<HttpResponseMessage> PostFormAsync(HttpClient client, string url, string formName, params (string Name, string Value)[] fields)
    {
        var page = await client.GetStringAsync(url);
        var token = FormToken().Match(page).Groups[1].Value;
        Assert.NotEmpty(token);
        return await PostFormAsync(client, url, formName, token, fields);
    }

    public static Task<HttpResponseMessage> PostFormAsync(HttpClient client, string url, string formName, string? token, params (string Name, string Value)[] fields)
    {
        var values = fields.Select(f => KeyValuePair.Create(f.Name, f.Value)).Append(KeyValuePair.Create("_handler", formName)).ToList();
        if (token != null)
        {
            values.Add(KeyValuePair.Create("__RequestVerificationToken", token));
        }
        return client.PostAsync(url, new FormUrlEncodedContent(values));
    }

    /// <summary>The token the page's script sends with uploads.</summary>
    public static async Task<string> CsrfTokenAsync(HttpClient client)
    {
        var token = WebUtility.HtmlDecode(MetaToken().Match(await client.GetStringAsync("/")).Groups[1].Value);
        Assert.NotEmpty(token);
        return token;
    }

    public static async Task<HttpResponseMessage> UploadAsync(HttpClient client, Guid knowledgeBaseId, string fileName, byte[] content, string? csrfToken, string query = "")
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(content);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(file, "file", fileName);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/knowledge-bases/{knowledgeBaseId}/documents{query}") { Content = form };
        if (csrfToken != null)
        {
            request.Headers.Add("X-CSRF-TOKEN", csrfToken);
        }
        return await client.SendAsync(request);
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        await _database.ReleaseAsync();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
            // Left for the operating system's temp cleanup.
        }
        GC.SuppressFinalize(this);
    }

    [GeneratedRegex("name=\"__RequestVerificationToken\" value=\"([^\"]+)\"")]
    private static partial Regex FormToken();

    [GeneratedRegex("<meta name=\"csrf-token\" content=\"([^\"]+)\"")]
    private static partial Regex MetaToken();
}

public sealed class StrictWebApp : WebApp
{
    protected override IEnumerable<(string Key, string Value)> Settings =>
        [("RateLimits:SignInAttemptsPerMinute", "3"), ("Auth:AllowRegistration", "false")];
}
