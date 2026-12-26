namespace HookBastion.Core.Ssrf;

/// <summary>
/// Exception thrown when a webhook delivery is blocked by the SSRF policy.
/// The exception message intentionally omits the target URL to avoid leaking sensitive endpoints.
/// </summary>
public sealed class SsrfBlockedException : Exception
{
    /// <summary>
    /// Initializes a new instance of the <see cref="SsrfBlockedException"/> class.
    /// </summary>
    /// <param name="reason">A short machine-readable reason describing why the request was blocked.</param>
    public SsrfBlockedException(string reason)
        : base($"Request blocked by SSRF policy: {reason}.")
    {
        Reason = reason;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SsrfBlockedException"/> class with an inner exception.
    /// </summary>
    /// <param name="reason">A short machine-readable reason describing why the request was blocked.</param>
    /// <param name="innerException">The underlying exception that caused the block.</param>
    public SsrfBlockedException(string reason, Exception? innerException)
        : base($"Request blocked by SSRF policy: {reason}.", innerException)
    {
        Reason = reason;
    }

    /// <summary>
    /// Gets the reason the request was blocked by the SSRF policy.
    /// </summary>
    public string Reason { get; }
}
