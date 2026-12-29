namespace DocuMind.Application.Common;

/// <summary>An expected failure whose message is safe to show to the user.</summary>
public class AppException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Also used for records that exist but belong to someone else, so existence is never disclosed.</summary>
public sealed class NotFoundException(string what) : AppException($"{what} was not found.");

public sealed class ValidationException(string message) : AppException(message);

public sealed class ConflictException(string message, Exception? inner = null) : AppException(message, inner);

public sealed class RateLimitedException(string message) : AppException(message);

/// <summary>The file cannot be processed no matter how often it is retried.</summary>
public sealed class DocumentUnreadableException(string message, Exception? inner = null) : AppException(message, inner);

public enum AiFailure
{
    Authentication,
    ModelUnavailable,
    RateLimited,
    QuotaExceeded,
    Timeout,
    Unavailable,
    InvalidRequest,
    BlockedEndpoint,
}

public sealed class AiProviderException(AiFailure failure, string message, Exception? inner = null) : AppException(message, inner)
{
    public AiFailure Failure { get; } = failure;
    public bool IsTransient => Failure is AiFailure.RateLimited or AiFailure.Timeout or AiFailure.Unavailable;
}

public enum CloudFailure
{
    NotConfigured,
    NotConnected,
    SignInExpired,
    Declined,

    /// <summary>The service refused the token. The user has to connect again if a new token is refused as well.</summary>
    ReconnectNeeded,
    NotFound,
    NotPermitted,
    RateLimited,
    Timeout,
    Unavailable,
    Rejected,
}

public sealed class CloudStorageException(CloudFailure failure, string message, Exception? inner = null) : AppException(message, inner)
{
    public CloudFailure Failure { get; } = failure;
}
