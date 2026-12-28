using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using HookBastion.Web.Delivery;

namespace HookBastion.Web.Tests.Infrastructure;

/// <summary>
/// Deterministic in-memory <see cref="IDnsResolver"/> for tests; never touches real DNS.
/// </summary>
public sealed class FakeDnsResolver : IDnsResolver
{
    private readonly ConcurrentDictionary<string, Func<CancellationToken, Task<IReadOnlyList<IPAddress>>>> _handlers =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Maps <paramref name="host"/> to the given IP addresses.</summary>
    public void Map(string host, params IPAddress[] addresses) =>
        _handlers[host] = _ => Task.FromResult<IReadOnlyList<IPAddress>>(addresses);

    /// <summary>Configures <paramref name="host"/> to fail with <see cref="SocketException"/>.</summary>
    public void Fail(string host) =>
        _handlers[host] = _ => throw new SocketException((int)SocketError.HostNotFound);

    /// <summary>Configures <paramref name="host"/> to hang until <see cref="CancellationToken"/> fires.</summary>
    public void Hang(string host) =>
        _handlers[host] = async ct =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return [];
        };

    /// <inheritdoc />
    public Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken ct)
    {
        if (_handlers.TryGetValue(host, out var handler))
        {
            return handler(ct);
        }

        throw new SocketException((int)SocketError.HostNotFound);
    }
}
