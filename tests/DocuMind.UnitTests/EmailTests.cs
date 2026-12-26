using DocuMind.Application.Abstractions;
using DocuMind.Infrastructure;
using DocuMind.Infrastructure.Email;
using Microsoft.Extensions.Logging.Abstractions;

namespace DocuMind.UnitTests;

public class EmailTests
{
    private static EmailOptions Smtp(Action<EmailOptions>? change = null)
    {
        var options = new EmailOptions
        {
            Delivery = "Smtp",
            From = "DocuMind <no-reply@example.test>",
            PublicUrl = "https://docs.example.test",
            Smtp = { Host = "smtp.example.test", Username = "mailer", Password = "not-a-real-password" },
        };
        change?.Invoke(options);
        return options;
    }

    private static string Errors(EmailOptions options) => new EmailOptionsValidator().Validate(null, options).FailureMessage ?? "";

    [Fact]
    public void The_defaults_need_no_mail_server() => Assert.Equal("", Errors(new EmailOptions()));

    [Fact]
    public void A_complete_smtp_configuration_is_accepted() => Assert.Equal("", Errors(Smtp()));

    [Fact]
    public void Smtp_needs_a_host_a_sender_and_the_public_address()
    {
        var errors = Errors(new EmailOptions { Delivery = "smtp" });

        Assert.Contains("Email:Smtp:Host", errors);
        Assert.Contains("Email:From", errors);
        // Without it, a forged Host header could point a reset link at another site.
        Assert.Contains("Email:PublicUrl", errors);
    }

    [Fact]
    public void A_mail_password_is_never_sent_over_an_unencrypted_connection()
    {
        Assert.Contains("unencrypted", Errors(Smtp(o => o.Smtp.Security = "None")));
        Assert.Equal("", Errors(Smtp(o => (o.Smtp.Security, o.Smtp.Username, o.Smtp.Password) = ("None", null, null))));
    }

    [Theory]
    [InlineData("Pigeon", null, "Email:Delivery")]
    [InlineData("Smtp", "docs.example.test", "Email:PublicUrl")]
    [InlineData("Smtp", "javascript:alert(1)", "Email:PublicUrl")]
    [InlineData("File", "ftp://docs.example.test", "Email:PublicUrl")]
    public void Unusable_settings_are_reported_at_start_up(string delivery, string? publicUrl, string expected) =>
        Assert.Contains(expected, Errors(Smtp(o => (o.Delivery, o.PublicUrl) = (delivery, publicUrl ?? o.PublicUrl))));

    [Fact]
    public void Smtp_security_must_be_a_known_mode() => Assert.Contains("Email:Smtp:Security", Errors(Smtp(o => o.Smtp.Security = "Maybe")));

    [Fact]
    public async Task Without_a_mail_server_a_message_becomes_a_file_and_day_old_files_are_removed()
    {
        var root = Path.Combine(Path.GetTempPath(), "documind-tests", "mail-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new DataPaths(root);
            Directory.CreateDirectory(paths.Outbox);
            var old = Path.Combine(paths.Outbox, "old.txt");
            var recent = Path.Combine(paths.Outbox, "recent.txt");
            File.WriteAllText(old, "old");
            File.WriteAllText(recent, "recent");
            File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddHours(-25));
            File.SetLastWriteTimeUtc(recent, DateTime.UtcNow.AddHours(-23));

            await new FileEmailTransport(paths, NullLogger<FileEmailTransport>.Instance)
                .SendAsync(new EmailMessage("someone@example.test", "A subject", "Line one\nLine two"), TestContext.Current.CancellationToken);

            Assert.False(File.Exists(old));
            Assert.True(File.Exists(recent));
            var written = Assert.Single(Directory.GetFiles(paths.Outbox), f => f != recent);
            Assert.EndsWith(".txt", written);
            var text = File.ReadAllText(written);
            Assert.StartsWith("To: someone@example.test\nSubject: A subject\nDate: ", text);
            Assert.EndsWith("\n\nLine one\nLine two\n", text);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
