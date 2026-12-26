using System.Text;
using DocuMind.Application.Abstractions;
using DocuMind.Infrastructure.Email;
using DocuMind.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace DocuMind.Web.Services;

/// <summary>
/// The "forgot password" flow: a single-use, time-limited link is sent to the account's address, and the link lets its holder
/// choose a new password. Nothing here tells a visitor whether an account exists.
/// </summary>
internal sealed class PasswordResetService(UserManager<ApplicationUser> users, IEmailOutbox outbox, IOptions<EmailOptions> email, IMemoryCache recent, IAuditLog audit)
{
    /// <summary>How long a link works. It also stops working once it has been used, because the password change replaces the account's security stamp.</summary>
    public static readonly TimeSpan LinkLifetime = TimeSpan.FromHours(1);

    /// <summary>One message per account in this time, so the form cannot be used to flood somebody's inbox.</summary>
    public static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(2);

    public const string InvalidLink = "This reset link is not valid or has expired. Ask for a new one.";

    /// <param name="requestBaseUrl">Used for the link only when Email:PublicUrl is not set.</param>
    public async Task RequestAsync(string emailAddress, string requestBaseUrl)
    {
        var user = await users.FindByEmailAsync(emailAddress.Trim());
        if (user?.Email == null)
        {
            audit.Record("user.password-reset-requested", null, succeeded: false);
            return;
        }
        var key = $"password-reset:{user.Id:N}";
        if (recent.TryGetValue(key, out _))
        {
            return;
        }
        recent.Set(key, true, Cooldown);

        var code = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(await users.GeneratePasswordResetTokenAsync(user)));
        var baseUrl = string.IsNullOrEmpty(email.Value.PublicUrl) ? requestBaseUrl : email.Value.PublicUrl;
        var link = $"{baseUrl.TrimEnd('/')}/account/reset-password?user={user.Id:N}&code={code}";
        var body = $"""
            Someone asked to reset the password of the DocuMind account {user.Email}.

            Open this link to choose a new password. It works once and expires in {LinkLifetime.TotalMinutes:0} minutes:

            {link}

            If you did not ask for this, ignore this message. Your password stays the same.
            """;
        var queued = outbox.TryQueue(new EmailMessage(user.Email, "Reset your DocuMind password", body));
        audit.Record("user.password-reset-requested", user.Id, succeeded: queued);
    }

    /// <summary>Whether the link would be accepted right now, so an expired one is reported before a new password is typed.</summary>
    public async Task<bool> IsValidLinkAsync(string? userId, string? code) =>
        await FindAsync(userId, code) is var (user, token)
        && await users.VerifyUserTokenAsync(user, users.Options.Tokens.PasswordResetTokenProvider, UserManager<ApplicationUser>.ResetPasswordTokenPurpose, token);

    /// <returns>Nothing when the password was changed; otherwise the reasons, in words for the person.</returns>
    public async Task<IReadOnlyList<string>> ResetAsync(string? userId, string? code, string newPassword)
    {
        if (await FindAsync(userId, code) is not var (user, token))
        {
            audit.Record("user.password-reset", null, succeeded: false);
            return [InvalidLink];
        }
        var result = await users.ResetPasswordAsync(user, token, newPassword);
        audit.Record("user.password-reset", user.Id, succeeded: result.Succeeded);
        if (!result.Succeeded)
        {
            return result.Errors.Select(e => e.Code == nameof(IdentityErrorDescriber.InvalidToken) ? InvalidLink : e.Description).Distinct().ToList();
        }
        // The owner has proved who they are, so a lockout caused by earlier wrong guesses no longer applies.
        await users.SetLockoutEndDateAsync(user, null);
        await users.ResetAccessFailedCountAsync(user);
        return [];
    }

    private async Task<(ApplicationUser User, string Token)?> FindAsync(string? userId, string? code)
    {
        if (!Guid.TryParseExact(userId, "N", out var id) || string.IsNullOrEmpty(code) || code.Length > 2048)
        {
            return null;
        }
        string token;
        try
        {
            token = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(code));
        }
        catch (FormatException)
        {
            return null;
        }
        return await users.FindByIdAsync(id.ToString()) is { } user ? (user, token) : null;
    }
}
