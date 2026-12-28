using HookBastion.Core.Delivery;

namespace HookBastion.Data.Entities;

/// <summary>
/// Represents a single HTTP delivery attempt for a <see cref="Delivery"/>.
/// </summary>
public sealed class DeliveryAttempt
{
    /// <summary>Unique identifier (UUIDv7).</summary>
    public Guid Id { get; set; }

    /// <summary>Foreign key to the parent delivery.</summary>
    public Guid DeliveryId { get; set; }

    /// <summary>1-based attempt number.</summary>
    public int AttemptNo { get; set; }

    /// <summary>UTC timestamp when the attempt started.</summary>
    public DateTimeOffset StartedAt { get; set; }

    /// <summary>Duration of the attempt in milliseconds.</summary>
    public int DurationMs { get; set; }

    /// <summary>Outcome of the attempt.</summary>
    public AttemptOutcome Outcome { get; set; }

    /// <summary>HTTP status code returned by the subscriber, if any.</summary>
    public int? HttpStatus { get; set; }

    /// <summary>Target host name.</summary>
    public required string TargetHost { get; set; }

    /// <summary>Target TCP port.</summary>
    public int TargetPort { get; set; }

    /// <summary>Resolved IP address connected to, if any.</summary>
    public string? ResolvedIp { get; set; }

    /// <summary>Number of redirect hops encountered.</summary>
    public int RedirectHops { get; set; }

    /// <summary>Truncated response body snippet, if any.</summary>
    public string? ResponseSnippet { get; set; }

    /// <summary>Error message if the attempt failed.</summary>
    public string? Error { get; set; }

    /// <summary>Navigation property to the parent delivery.</summary>
    public Delivery? Delivery { get; set; }
}
