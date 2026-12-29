using HookBastion.Core.Delivery;

namespace HookBastion.Web.Delivery;

/// <summary>
/// Configuration options for webhook delivery, retries, and worker polling.
/// </summary>
public sealed class DeliveryOptions
{
    /// <summary>
    /// Gets or sets the base delay for exponential backoff. Defaults to 10 seconds.
    /// </summary>
    public TimeSpan Base { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Gets or sets the maximum delay cap for exponential backoff. Defaults to 1 hour.
    /// </summary>
    public TimeSpan Cap { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// Gets or sets the maximum number of delivery attempts before dead-lettering. Defaults to 8.
    /// </summary>
    public int MaxAttempts { get; set; } = 8;

    /// <summary>
    /// Gets or sets the per-attempt timeout across all redirect hops. Defaults to 10 seconds.
    /// </summary>
    public TimeSpan AttemptTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Gets or sets the worker lease duration for claimed deliveries. Defaults to 60 seconds.
    /// </summary>
    public TimeSpan Lease { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Gets or sets the maximum number of deliveries claimed per poll. Defaults to 20.
    /// </summary>
    public int BatchSize { get; set; } = 20;

    /// <summary>
    /// Gets or sets the maximum number of concurrent delivery attempts. Defaults to 8.
    /// </summary>
    public int MaxConcurrency { get; set; } = 8;

    /// <summary>
    /// Gets or sets the polling interval when no deliveries are due. Defaults to 1 second.
    /// </summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Converts the backoff-related properties to <see cref="BackoffOptions"/>.
    /// </summary>
    public BackoffOptions ToBackoffOptions() => new()
    {
        Base = Base,
        Cap = Cap,
        MaxAttempts = MaxAttempts,
    };

    /// <summary>
    /// Validates that all configured values are positive and internally consistent.
    /// </summary>
    public void Validate()
    {
        if (Base <= TimeSpan.Zero)
        {
            throw new InvalidOperationException("Delivery:Base must be positive.");
        }

        if (Cap < Base)
        {
            throw new InvalidOperationException("Delivery:Cap must be greater than or equal to Delivery:Base.");
        }

        if (MaxAttempts <= 0)
        {
            throw new InvalidOperationException("Delivery:MaxAttempts must be positive.");
        }

        if (AttemptTimeout <= TimeSpan.Zero)
        {
            throw new InvalidOperationException("Delivery:AttemptTimeout must be positive.");
        }

        if (Lease <= AttemptTimeout)
        {
            throw new InvalidOperationException("Delivery:Lease must be greater than Delivery:AttemptTimeout.");
        }

        if (BatchSize <= 0)
        {
            throw new InvalidOperationException("Delivery:BatchSize must be positive.");
        }

        if (MaxConcurrency <= 0)
        {
            throw new InvalidOperationException("Delivery:MaxConcurrency must be positive.");
        }

        if (PollInterval <= TimeSpan.Zero)
        {
            throw new InvalidOperationException("Delivery:PollInterval must be positive.");
        }

        // The last delivery of a batch waits for all the ones before it, and its own attempt must still fit.
        long rounds = ((long)BatchSize + MaxConcurrency - 1) / MaxConcurrency;
        if (rounds * AttemptTimeout.TotalSeconds >= Lease.TotalSeconds)
        {
            throw new InvalidOperationException(
                "Delivery:Lease is too short for a full batch: it must exceed Delivery:AttemptTimeout times "
                + "Delivery:BatchSize divided by Delivery:MaxConcurrency (rounded up).");
        }
    }
}
