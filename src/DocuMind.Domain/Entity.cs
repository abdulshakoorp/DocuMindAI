namespace DocuMind.Domain;

/// <summary>Base for all persisted records: identity, UTC audit timestamps, and an app-managed concurrency token.</summary>
public abstract class Entity
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }

    /// <summary>Optimistic concurrency token. Application-managed because "rowversion" does not exist on every provider.</summary>
    public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();
}

/// <summary>A record that belongs to exactly one user. Every query over an owned entity must filter by <see cref="OwnerId"/>.</summary>
public interface IOwned
{
    Guid OwnerId { get; }
}

public abstract class OwnedEntity : Entity, IOwned
{
    public Guid OwnerId { get; set; }
}
