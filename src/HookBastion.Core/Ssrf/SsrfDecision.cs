namespace HookBastion.Core.Ssrf;

/// <summary>
/// Represents the result of evaluating an IP address or address list against the SSRF policy.
/// </summary>
/// <param name="Allowed">Whether the address is permitted for outbound delivery.</param>
/// <param name="Reason">Short, stable reason code for logs and delivery attempts.</param>
public readonly record struct SsrfDecision(bool Allowed, string Reason);
