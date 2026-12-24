using DocuMind.Application.Common;
using DocuMind.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;

namespace DocuMind.Web.Components.Shared;

/// <summary>Base for interactive pages: provides the signed-in user's id and one place where errors become messages.</summary>
public abstract class UserComponentBase : ComponentBase, IDisposable
{
    private readonly CancellationTokenSource _disposed = new();

    [CascadingParameter]
    private Task<AuthenticationState> AuthenticationState { get; set; } = default!;

    [Inject]
    private ILoggerFactory Loggers { get; set; } = default!;

    protected Guid UserId { get; private set; }
    protected string? Error { get; set; }
    protected bool IsDisposed => _disposed.IsCancellationRequested;

    /// <summary>Cancelled when the user leaves the page.</summary>
    protected CancellationToken Leaving => _disposed.Token;

    protected override async Task OnInitializedAsync()
    {
        UserId = (await AuthenticationState).User.GetUserId();
        await RunAsync(LoadAsync);
    }

    protected virtual Task LoadAsync() => Task.CompletedTask;

    /// <summary>Runs an action and shows its failure, if any. Only messages written for users are displayed.</summary>
    protected async Task<bool> RunAsync(Func<Task> action)
    {
        try
        {
            Error = null;
            await action();
            return true;
        }
        catch (AppException ex)
        {
            Error = ex.Message;
        }
        catch (OperationCanceledException)
        {
            // The user left the page.
        }
        catch (Exception ex)
        {
            Loggers.CreateLogger(GetType()).LogError(ex, "An action on {Page} failed", GetType().Name);
            Error = "Something went wrong. Try again.";
        }
        return false;
    }

    public void Dispose()
    {
        if (!_disposed.IsCancellationRequested)
        {
            _disposed.Cancel();
            Dispose(true);
            GC.SuppressFinalize(this);
        }
    }

    protected virtual void Dispose(bool disposing)
    {
    }
}
