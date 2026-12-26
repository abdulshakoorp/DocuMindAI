using System.Globalization;
using System.Threading.Channels;
using DocuMind.Application.Abstractions;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MimeKit;

namespace DocuMind.Infrastructure.Email;

/// <summary>
/// For installations without a mail server: each message becomes a text file that the person running the app can open.
/// Nothing leaves the machine, and the message text is kept out of the logs.
/// </summary>
internal sealed class FileEmailTransport(DataPaths paths, ILogger<FileEmailTransport> logger) : IEmailTransport
{
    private static readonly TimeSpan KeepFor = TimeSpan.FromHours(24);

    public async Task SendAsync(EmailMessage message, CancellationToken ct)
    {
        Directory.CreateDirectory(paths.Outbox);
        RemoveOldMessages();

        var now = DateTime.UtcNow;
        var name = $"{now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}-{Guid.NewGuid():N}";
        var text = $"To: {message.To}\nSubject: {message.Subject}\nDate: {now.ToString("u", CultureInfo.InvariantCulture)}\n\n{message.Body}\n";

        // Written under another name first, so that nobody opens a half-written message.
        var pending = Path.Combine(paths.Outbox, name + ".tmp");
        var final = Path.Combine(paths.Outbox, name + ".txt");
        await File.WriteAllTextAsync(pending, text, ct);
        File.Move(pending, final);
        logger.LogInformation("A message was saved to {File} because no mail server is configured (Email:Delivery is \"File\")", final);
    }

    private void RemoveOldMessages()
    {
        foreach (var file in new DirectoryInfo(paths.Outbox).EnumerateFiles().Where(f => f.LastWriteTimeUtc < DateTime.UtcNow - KeepFor))
        {
            try
            {
                file.Delete();
            }
            catch (IOException)
            {
                // Open in an editor. It is removed on a later run.
            }
        }
    }
}

internal sealed class SmtpEmailTransport(IOptionsMonitor<EmailOptions> options) : IEmailTransport
{
    public async Task SendAsync(EmailMessage message, CancellationToken ct)
    {
        var settings = options.CurrentValue;
        using var mail = new MimeMessage();
        mail.From.Add(MailboxAddress.Parse(settings.From ?? throw new InvalidOperationException("Email:From is not set.")));
        mail.To.Add(new MailboxAddress(null, message.To));
        mail.Subject = message.Subject;
        mail.Body = new TextPart("plain") { Text = message.Body };

        using var client = new SmtpClient { Timeout = settings.Smtp.TimeoutSeconds * 1000 };
        await client.ConnectAsync(settings.Smtp.Host ?? throw new InvalidOperationException("Email:Smtp:Host is not set."), settings.Smtp.Port, Security(settings.Smtp.Security), ct);
        if (!string.IsNullOrEmpty(settings.Smtp.Username))
        {
            await client.AuthenticateAsync(settings.Smtp.Username, settings.Smtp.Password ?? "", ct);
        }
        await client.SendAsync(new SendRequest(mail), ct);
        await client.DisconnectAsync(quit: true, ct);
    }

    private static SecureSocketOptions Security(string mode) => mode.ToUpperInvariant() switch
    {
        "SSLONCONNECT" => SecureSocketOptions.SslOnConnect,
        "NONE" => SecureSocketOptions.None,
        // Fails when the server does not offer encryption, rather than quietly continuing without it.
        _ => SecureSocketOptions.StartTls,
    };
}

/// <summary>Sends queued messages one at a time. A failed delivery is logged and does not stop the queue.</summary>
internal sealed class EmailDispatcher(IEmailTransport transport, ILogger<EmailDispatcher> logger) : BackgroundService, IEmailOutbox
{
    private readonly Channel<EmailMessage> _queue = Channel.CreateBounded<EmailMessage>(new BoundedChannelOptions(100) { SingleReader = true });

    public bool TryQueue(EmailMessage message)
    {
        if (_queue.Writer.TryWrite(message))
        {
            return true;
        }
        logger.LogWarning("A message was dropped because {Capacity} messages are already waiting to be sent", 100);
        return false;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var message in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                await transport.SendAsync(message, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "A message could not be delivered. Check the Email settings");
            }
        }
    }
}
