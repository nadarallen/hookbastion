using System.Net;

namespace HookBastion.Web.Delivery;

/// <summary>
/// Resolves a hostname to its IP addresses for SSRF validation and delivery.
/// </summary>
public interface IDnsResolver
{
    /// <summary>
    /// Resolves <paramref name="host"/> to one or more IP addresses.
    /// </summary>
    Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken ct);
}
