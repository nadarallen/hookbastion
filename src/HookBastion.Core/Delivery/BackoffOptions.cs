namespace HookBastion.Core.Delivery;

/// <summary>
/// Configuration options for exponential backoff with equal jitter.
/// </summary>
public sealed class BackoffOptions
{
    /// <summary>
    /// Gets or sets the base delay for the first retry attempt. Defaults to 10 seconds.
    /// </summary>
    public TimeSpan Base { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Gets or sets the maximum delay cap before jitter. Defaults to 1 hour.
    /// </summary>
    public TimeSpan Cap { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// Gets or sets the maximum number of delivery attempts before dead-lettering. Defaults to 8.
    /// </summary>
    public int MaxAttempts { get; set; } = 8;
}
