namespace HookBastion.Core.Delivery;

/// <summary>
/// Represents the outcome of a single webhook delivery attempt.
/// </summary>
public enum AttemptOutcome
{
    /// <summary>
    /// The subscriber returned a 2xx HTTP status code.
    /// </summary>
    Success,

    /// <summary>
    /// The subscriber returned a non-2xx, non-3xx HTTP status code.
    /// </summary>
    HttpError,

    /// <summary>
    /// The delivery attempt timed out.
    /// </summary>
    Timeout,

    /// <summary>
    /// A network, DNS, or TLS error occurred before a response was received.
    /// </summary>
    NetworkError,

    /// <summary>
    /// The delivery was blocked by the SSRF policy.
    /// </summary>
    SsrfBlocked,

    /// <summary>
    /// The subscriber returned a disallowed redirect or exceeded the redirect hop limit.
    /// </summary>
    RedirectRejected,
}
