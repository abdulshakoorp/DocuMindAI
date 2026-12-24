using System.Security.Cryptography;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Common;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;

namespace DocuMind.Infrastructure.Security;

internal sealed class SecretProtector(IDataProtectionProvider provider) : ISecretProtector
{
    public string Protect(Guid ownerId, string plaintext) => For(ownerId).Protect(plaintext);

    public string Unprotect(Guid ownerId, string ciphertext)
    {
        try
        {
            return For(ownerId).Unprotect(ciphertext);
        }
        catch (CryptographicException)
        {
            throw new ValidationException("The stored API key can no longer be decrypted, probably because the key folder was replaced. Enter the API key again in Settings.");
        }
    }

    // The owner is part of the purpose, so ciphertext copied to another user's record cannot be decrypted.
    private IDataProtector For(Guid ownerId) => provider.CreateProtector("DocuMind.ApiKey", "v1", ownerId.ToString("N"));
}

/// <summary>Writes audit events to the structured log, marked so that they are routed to their own file.</summary>
internal sealed class AuditLog(ILogger<AuditLog> logger) : IAuditLog
{
    public const string Marker = "Audit";

    public void Record(string action, Guid? userId, string? target = null, bool succeeded = true)
    {
        using (logger.BeginScope(new Dictionary<string, object> { [Marker] = true }))
        {
            logger.LogInformation("Audit {Action} user={UserId} target={Target} succeeded={Succeeded}", action, userId, target, succeeded);
        }
    }
}
