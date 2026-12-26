namespace HookBastion.Core.Delivery;

/// <summary>
/// Represents the lifecycle state of a webhook delivery.
/// </summary>
public enum DeliveryStatus
{
    /// <summary>
    /// The delivery is queued and waiting for its next attempt.
    /// </summary>
    Pending,

    /// <summary>
    /// A worker is currently executing a delivery attempt.
    /// </summary>
    InFlight,

    /// <summary>
    /// The subscriber accepted the webhook with a 2xx response.
    /// </summary>
    Succeeded,

    /// <summary>
    /// The delivery failed permanently or exhausted its maximum attempts.
    /// </summary>
    DeadLettered,

    /// <summary>
    /// The delivery was cancelled before completion.
    /// </summary>
    Cancelled,
}
