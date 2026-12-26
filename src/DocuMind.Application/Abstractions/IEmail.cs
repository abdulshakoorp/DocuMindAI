namespace DocuMind.Application.Abstractions;

/// <summary>A plain-text message to one person.</summary>
public sealed record EmailMessage(string To, string Subject, string Body);

/// <summary>
/// Accepts messages for delivery in the background, so that a request takes the same time whether or not a message is sent.
/// </summary>
public interface IEmailOutbox
{
    /// <returns>False when the queue is full and the message was dropped.</returns>
    bool TryQueue(EmailMessage message);
}

/// <summary>Delivers one message. A new way of sending mail needs only a new implementation.</summary>
public interface IEmailTransport
{
    Task SendAsync(EmailMessage message, CancellationToken ct);
}
