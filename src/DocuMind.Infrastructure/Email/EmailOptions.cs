using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;
using MimeKit;

namespace DocuMind.Infrastructure.Email;

public sealed class EmailOptions
{
    public const string Section = "Email";

    /// <summary>"File" saves each message as a text file in the outbox folder of the data folder. "Smtp" sends it through a mail server.</summary>
    public string Delivery { get; set; } = "File";

    /// <summary>
    /// The address people open the app at, for example https://docs.example.com. Links in messages start with it.
    /// Required for SMTP, so that a forged Host header cannot point a reset link at another site.
    /// </summary>
    public string? PublicUrl { get; set; }

    /// <summary>The sender, for example "DocuMind &lt;no-reply@example.com&gt;". Required for SMTP.</summary>
    public string? From { get; set; }

    public SmtpOptions Smtp { get; set; } = new();

    public bool UsesSmtp => string.Equals(Delivery, "Smtp", StringComparison.OrdinalIgnoreCase);
}

public sealed class SmtpOptions
{
    public string? Host { get; set; }

    [Range(1, 65535)]
    public int Port { get; set; } = 587;

    /// <summary>"StartTls" (usual on port 587), "SslOnConnect" (usual on port 465) or "None" for a relay on a trusted network.</summary>
    public string Security { get; set; } = "StartTls";

    public string? Username { get; set; }

    /// <summary>Supply it from user secrets or an environment variable, never from a committed file.</summary>
    public string? Password { get; set; }

    [Range(5, 300)]
    public int TimeoutSeconds { get; set; } = 30;
}

/// <summary>Stops the app at start-up when mail is half configured, instead of failing on the first forgotten password.</summary>
internal sealed class EmailOptionsValidator : IValidateOptions<EmailOptions>
{
    internal static readonly string[] SecurityModes = ["StartTls", "SslOnConnect", "None"];

    public ValidateOptionsResult Validate(string? name, EmailOptions options)
    {
        var errors = new List<string>();
        if (!options.UsesSmtp && !string.Equals(options.Delivery, "File", StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"Email:Delivery \"{options.Delivery}\" is not supported. Use \"File\" or \"Smtp\".");
        }
        if (!string.IsNullOrEmpty(options.PublicUrl)
            && !(Uri.TryCreate(options.PublicUrl, UriKind.Absolute, out var url) && (url.Scheme == Uri.UriSchemeHttps || url.Scheme == Uri.UriSchemeHttp)))
        {
            errors.Add("Email:PublicUrl must be a full address such as https://docs.example.com.");
        }
        if (options.UsesSmtp)
        {
            if (string.IsNullOrWhiteSpace(options.Smtp.Host))
            {
                errors.Add("Email:Smtp:Host is required when Email:Delivery is \"Smtp\".");
            }
            if (string.IsNullOrWhiteSpace(options.From) || !MailboxAddress.TryParse(options.From, out _))
            {
                errors.Add("Email:From must be a sender address when Email:Delivery is \"Smtp\".");
            }
            if (string.IsNullOrEmpty(options.PublicUrl))
            {
                errors.Add("Email:PublicUrl is required when Email:Delivery is \"Smtp\".");
            }
            if (!SecurityModes.Contains(options.Smtp.Security, StringComparer.OrdinalIgnoreCase))
            {
                errors.Add($"Email:Smtp:Security must be one of: {string.Join(", ", SecurityModes)}.");
            }
            else if (string.Equals(options.Smtp.Security, "None", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(options.Smtp.Username))
            {
                errors.Add("Email:Smtp:Security \"None\" cannot be combined with a user name, because the password would cross the network unencrypted.");
            }
            if (options.Smtp.Port is < 1 or > 65535)
            {
                errors.Add("Email:Smtp:Port must be between 1 and 65535.");
            }
            if (options.Smtp.TimeoutSeconds is < 5 or > 300)
            {
                errors.Add("Email:Smtp:TimeoutSeconds must be between 5 and 300.");
            }
        }
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
