namespace HookBastion.Data.Entities;

/// <summary>
/// Represents a registered webhook subscriber endpoint.
/// </summary>
public sealed class Endpoint
{
    /// <summary>Unique identifier (UUIDv7).</summary>
    public Guid Id { get; set; }

    /// <summary>Destination URL for webhook deliveries.</summary>
    public required string Url { get; set; }

    /// <summary>Optional human-readable description.</summary>
    public string? Description { get; set; }

    /// <summary>Subscribed event types (empty means all events).</summary>
    public string[] EventTypes { get; set; } = [];

    /// <summary>Whether the endpoint is currently active.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Data Protection encrypted signing secret.</summary>
    public required string SecretProtected { get; set; }

    /// <summary>UTC timestamp when the endpoint was created.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>UTC timestamp when the endpoint was last updated.</summary>
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>UTC timestamp when the endpoint was soft-deleted, if deleted.</summary>
    public DateTimeOffset? DeletedAt { get; set; }
}
