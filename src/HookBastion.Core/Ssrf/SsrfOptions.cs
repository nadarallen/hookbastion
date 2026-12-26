namespace HookBastion.Core.Ssrf;

/// <summary>
/// Configuration options controlling SSRF URL and IP address validation.
/// </summary>
public sealed class SsrfOptions
{
    /// <summary>
    /// Gets or sets a value indicating whether plain HTTP URLs are permitted (for tests and local demo only).
    /// </summary>
    public bool AllowHttp { get; set; }

    /// <summary>
    /// Gets or sets the set of destination TCP ports permitted for webhook delivery.
    /// </summary>
    public IReadOnlyList<int> AllowedPorts { get; set; } = [80, 443, 8080, 8443];

    /// <summary>
    /// Gets or sets the maximum number of HTTP redirects followed during delivery.
    /// </summary>
    public int MaxRedirects { get; set; } = 3;

    /// <summary>
    /// Gets or sets CIDR ranges re-allowed after the blocked-range table (for tests and local demo only).
    /// Metadata addresses remain blocked regardless of this setting.
    /// </summary>
    public IReadOnlyList<string> AllowedCidrs { get; set; } = [];
}
