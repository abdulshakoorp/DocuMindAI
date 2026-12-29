namespace DocuMind.Domain;

/// <summary>A user's read-only access to one cloud storage service. There is at most one per user and service.</summary>
public class CloudConnection : OwnedEntity
{
    /// <summary>The key of the service, for example "onedrive".</summary>
    public required string Provider { get; set; }

    /// <summary>The connected account as the service names it, usually an email address.</summary>
    public required string AccountName { get; set; }

    /// <summary>Ciphertext. Access tokens are short-lived and are never stored.</summary>
    public required string EncryptedRefreshToken { get; set; }
    public DateTime ConnectedAtUtc { get; set; }

    /// <summary>The service no longer accepts the stored token. The user has to connect again.</summary>
    public bool NeedsReconnect { get; set; }
}
