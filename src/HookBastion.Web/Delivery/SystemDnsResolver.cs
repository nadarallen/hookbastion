using System.Net;

namespace HookBastion.Web.Delivery;

/// <summary>
/// Default <see cref="IDnsResolver"/> backed by <see cref="Dns.GetHostAddressesAsync(string, CancellationToken)"/>.
/// </summary>
public sealed class SystemDnsResolver : IDnsResolver
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken ct) =>
        await Dns.GetHostAddressesAsync(host, ct);
}
