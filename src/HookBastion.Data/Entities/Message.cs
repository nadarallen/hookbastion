namespace HookBastion.Data.Entities;

/// <summary>
/// Represents a published webhook message.
/// </summary>
public sealed class Message
{
    /// <summary>Unique identifier (UUIDv7).</summary>
    public Guid Id { get; set; }

    /// <summary>Event type name.</summary>
    public required string EventType { get; set; }

    /// <summary>Exact envelope bytes to deliver.</summary>
    public required byte[] Body { get; set; }

    /// <summary>Foreign key to the API key that published the message.</summary>
    public Guid ApiKeyId { get; set; }

    /// <summary>Optional client-provided idempotency key.</summary>
    public string? IdempotencyKey { get; set; }

    /// <summary>SHA-256 hash of the canonical publish request.</summary>
    public required byte[] RequestSha256 { get; set; }

    /// <summary>UTC timestamp when the message was created.</summary>
    public DateTimeOffset CreatedAt { get; set; }
}
