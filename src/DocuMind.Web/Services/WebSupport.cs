using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using DocuMind.Infrastructure.Identity;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace DocuMind.Web.Services;

public sealed class RateLimitOptions
{
    public const string Section = "RateLimits";

    [Range(1, 100_000)]
    public int RequestsPerMinute { get; set; } = 600;

    [Range(1, 100_000)]
    public int SignInAttemptsPerMinute { get; set; } = 10;

    [Range(1, 100_000)]
    public int UploadsPerMinute { get; set; } = 60;
}

public sealed class AuthOptions
{
    public const string Section = "Auth";

    /// <summary>Turn off once your own account exists if the app is reachable by others.</summary>
    public bool AllowRegistration { get; set; } = true;
}

public static class ClaimsPrincipalExtensions
{
    public static Guid GetUserId(this ClaimsPrincipal user) =>
        Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : throw new UnauthorizedAccessException("No user is signed in.");
}

/// <summary>
/// A Blazor circuit can outlive the sign-in cookie. This re-checks the user's security stamp, so that changing a password or
/// deleting a user ends open sessions.
/// </summary>
internal sealed class RevalidatingAuthenticationStateProvider(ILoggerFactory loggers, IServiceScopeFactory scopes, IOptions<IdentityOptions> options)
    : RevalidatingServerAuthenticationStateProvider(loggers)
{
    protected override TimeSpan RevalidationInterval => TimeSpan.FromMinutes(5);

    protected override async Task<bool> ValidateAuthenticationStateAsync(AuthenticationState state, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await users.GetUserAsync(state.User);
        return user != null
            && state.User.FindFirstValue(options.Value.ClaimsIdentity.SecurityStampClaimType) == await users.GetSecurityStampAsync(user);
    }
}

/// <summary>State shared by the sidebar and the page within one browser tab.</summary>
public sealed class UiState
{
    public IReadOnlyList<Guid> SelectedKnowledgeBaseIds { get; private set; } = [];
    public bool SelectionInitialized { get; private set; }

    public event Action? SelectionChanged;
    public event Action? ConversationsChanged;
    public event Action? KnowledgeBasesChanged;

    public void Select(IEnumerable<Guid> ids)
    {
        SelectedKnowledgeBaseIds = ids.Distinct().ToList();
        SelectionInitialized = true;
        SelectionChanged?.Invoke();
    }

    public void NotifyConversationsChanged() => ConversationsChanged?.Invoke();
    public void NotifyKnowledgeBasesChanged() => KnowledgeBasesChanged?.Invoke();
}

public static class Format
{
    public static string Bytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.#} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):0.##} GB",
    };

    public static string Compact(long value) => value switch
    {
        < 1000 => value.ToString("N0"),
        < 1_000_000 => $"{value / 1000.0:0.#}K",
        _ => $"{value / 1_000_000.0:0.##}M",
    };

    /// <summary>Small amounts keep enough digits to stay meaningful.</summary>
    public static string Usd(double value) => value switch
    {
        0 => "$0.00",
        < 0.01 => $"${value:0.0000}",
        _ => $"${value:N2}",
    };

    public static string Date(DateTime utc) => utc.ToLocalTime().ToString("d MMM yyyy, HH:mm");
}
