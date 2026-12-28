namespace HookBastion.Data.Entities;

/// <summary>
/// Represents an API key for authenticating requests.
/// </summary>
public sealed class ApiKey
{
    /// <summary>Unique identifier (UUIDv7).</summary>
    public Guid Id { get; set; }

    /// <summary>Short public key identifier (8 characters).</summary>
    public required string KeyId { get; set; }

    /// <summary>Human-readable name for the key.</summary>
    public required string Name { get; set; }

    /// <summary>SHA-256 hash of the API key secret.</summary>
    public required byte[] SecretSha256 { get; set; }

    /// <summary>Granted permission scopes.</summary>
    public string[] Scopes { get; set; } = [];

    /// <summary>UTC timestamp when the key was created.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>UTC timestamp when the key was last used, if ever.</summary>
    public DateTimeOffset? LastUsedAt { get; set; }

    /// <summary>UTC timestamp when the key was revoked, if revoked.</summary>
    public DateTimeOffset? RevokedAt { get; set; }
}
