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

    /// <summary>Maps <paramref name="host"/> to a sequence of DNS answers returned on successive lookups.</summary>
    public void MapSequence(string host, params IPAddress[][] answers)
    {
        int index = -1;
        _handlers[host] = _ =>
        {
            int next = Interlocked.Increment(ref index);
            IPAddress[] selected = answers[Math.Min(next, answers.Length - 1)];
            return Task.FromResult<IReadOnlyList<IPAddress>>(selected);
        };
    }

    /// <summary>Configures <paramref name="host"/> to throw <paramref name="exception"/>.</summary>
    public void Throw(string host, Exception exception) =>
        _handlers[host] = _ => throw exception;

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
