namespace HookBastion.Core.Signing;

/// <summary>
/// Represents the outcome of verifying a Standard Webhooks signature.
/// </summary>
/// <param name="IsValid">Whether a valid signature was found within the timestamp tolerance.</param>
/// <param name="Reason">Short, stable failure reason code, or <c>null</c> when valid.</param>
public readonly record struct VerifyResult(bool IsValid, string? Reason = null);
