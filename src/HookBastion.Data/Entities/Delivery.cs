using HookBastion.Core.Delivery;

namespace HookBastion.Data.Entities;

/// <summary>
/// Represents a webhook delivery job for a specific message and endpoint.
/// </summary>
public sealed class Delivery
{
    /// <summary>Unique identifier (UUIDv7).</summary>
    public Guid Id { get; set; }

    /// <summary>Foreign key to the published message.</summary>
    public Guid MessageId { get; set; }

    /// <summary>Foreign key to the target endpoint.</summary>
    public Guid EndpointId { get; set; }

    /// <summary>Current lifecycle status of the delivery.</summary>
    public DeliveryStatus Status { get; set; }

    /// <summary>Number of delivery attempts made so far.</summary>
    public int AttemptCount { get; set; }

    /// <summary>UTC timestamp when the next attempt is scheduled.</summary>
    public DateTimeOffset NextAttemptAt { get; set; }

    /// <summary>UTC timestamp until which a worker holds the lease.</summary>
    public DateTimeOffset? LockedUntil { get; set; }

    /// <summary>Lease token held by the currently executing worker.</summary>
    public Guid? LockToken { get; set; }

    /// <summary>Outcome of the most recent attempt, if any.</summary>
    public AttemptOutcome? LastOutcome { get; set; }

    /// <summary>Truncated error message from the most recent failed attempt.</summary>
    public string? LastError { get; set; }

    /// <summary>Number of times this delivery has been manually replayed.</summary>
    public int ReplayCount { get; set; }

    /// <summary>UTC timestamp when the delivery was created.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>UTC timestamp when the delivery reached a terminal state.</summary>
    public DateTimeOffset? CompletedAt { get; set; }

    /// <summary>Navigation property to the message.</summary>
    public Message? Message { get; set; }

    /// <summary>Navigation property to the endpoint.</summary>
    public Endpoint? Endpoint { get; set; }
}
