using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace DocuMind.Infrastructure.Cloud;

public class CloudClientOptions
{
    public string? ClientId { get; set; }

    /// <summary>Supply it from user secrets or an environment variable, never from a committed file.</summary>
    public string? ClientSecret { get; set; }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(ClientId) && !string.IsNullOrWhiteSpace(ClientSecret);
}

public sealed class OneDriveOptions : CloudClientOptions
{
    /// <summary>Who may connect: "common" for work and personal accounts, "organizations", "consumers", or the ID of one tenant.</summary>
    public string Tenant { get; set; } = "common";
}

public sealed class CloudStorageOptions
{
    public const string Section = "CloudStorage";

    /// <summary>
    /// The address people open the app at, for example https://docs.example.com. The services send users back to it after sign-in.
    /// When empty, the address of the request is used.
    /// </summary>
    public string? PublicUrl { get; set; }

    public OneDriveOptions OneDrive { get; set; } = new();
    public CloudClientOptions GoogleDrive { get; set; } = new();
    public CloudClientOptions Dropbox { get; set; } = new();

    /// <summary>Hosts the app may contact for cloud storage. Null means the built-in list; a configured list replaces it. Separate from Ai:AllowedHosts.</summary>
    public List<string>? AllowedHosts { get; set; }

    /// <summary>The wildcards are the hosts OneDrive serves file contents from.</summary>
    public static IReadOnlyList<string> DefaultAllowedHosts { get; } =
    [
        "login.microsoftonline.com", "graph.microsoft.com", "*.1drv.com", "*.sharepoint.com", "*.microsoftpersonalcontent.com",
        "oauth2.googleapis.com", "www.googleapis.com",
        "api.dropboxapi.com", "content.dropboxapi.com",
    ];

    public IReadOnlyList<string> EffectiveAllowedHosts => AllowedHosts is { Count: > 0 } ? AllowedHosts : DefaultAllowedHosts;

    /// <summary>Longest wait for an answer, and for the next piece of a file while it is downloading.</summary>
    [Range(1, 600)]
    public int TimeoutSeconds { get; set; } = 60;

    /// <summary>
    /// Sends every request to a stand-in server instead of the real services, for tests and for trying the feature without an account.
    /// "https://graph.microsoft.com/v1.0/me" becomes "{TestServer}/graph.microsoft.com/v1.0/me".
    /// </summary>
    public string? TestServer { get; set; }
}

internal sealed class CloudStorageOptionsValidator : IValidateOptions<CloudStorageOptions>
{
    public ValidateOptionsResult Validate(string? name, CloudStorageOptions options)
    {
        var errors = new List<string>();
        foreach (var (service, client) in new (string, CloudClientOptions)[] { ("OneDrive", options.OneDrive), ("GoogleDrive", options.GoogleDrive), ("Dropbox", options.Dropbox) })
        {
            if (string.IsNullOrWhiteSpace(client.ClientId) != string.IsNullOrWhiteSpace(client.ClientSecret))
            {
                errors.Add($"CloudStorage:{service} needs both ClientId and ClientSecret, or neither.");
            }
        }
        if (string.IsNullOrWhiteSpace(options.OneDrive.Tenant) || !options.OneDrive.Tenant.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.'))
        {
            errors.Add("CloudStorage:OneDrive:Tenant must be \"common\", \"organizations\", \"consumers\" or a tenant ID.");
        }
        if (!string.IsNullOrEmpty(options.PublicUrl)
            && !(Uri.TryCreate(options.PublicUrl, UriKind.Absolute, out var url) && (url.Scheme == Uri.UriSchemeHttps || (url.Scheme == Uri.UriSchemeHttp && url.IsLoopback))))
        {
            errors.Add("CloudStorage:PublicUrl must be a full HTTPS address such as https://docs.example.com. HTTP works only for localhost.");
        }
        // Loopback only: this setting turns off HTTPS and the host list, so it must not be able to send real tokens anywhere.
        if (!string.IsNullOrEmpty(options.TestServer) && !(Uri.TryCreate(options.TestServer, UriKind.Absolute, out var test) && test.Scheme == Uri.UriSchemeHttp && test.IsLoopback))
        {
            errors.Add("CloudStorage:TestServer must be an http:// address on this machine.");
        }
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
