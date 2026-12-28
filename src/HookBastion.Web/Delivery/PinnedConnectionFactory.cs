using System.Net;
using System.Net.Sockets;
using HookBastion.Core.Ssrf;

namespace HookBastion.Web.Delivery;

/// <summary>
/// Establishes outbound TCP connections for <see cref="SocketsHttpHandler"/> after validating
/// every resolved IP address against <see cref="IpPolicy"/> and pinning the socket to the vetted IP.
/// </summary>
public sealed class PinnedConnectionFactory(IDnsResolver dnsResolver, IpPolicy ipPolicy)
{
    /// <summary>
    /// Request option key used to record the vetted <see cref="IPAddress"/> connected for an attempt.
    /// </summary>
    public static readonly HttpRequestOptionsKey<IPAddress> ResolvedIpOptionKey = new("HookBastion.ResolvedIp");

    /// <summary>
    /// Resolves the target host (or parses an IP literal), validates all addresses against
    /// <see cref="IpPolicy"/>, and connects a TCP socket directly to the first vetted address.
    /// </summary>
    public async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        string host = context.DnsEndPoint.Host;
        string trimmedHost = host.Trim('[', ']');

        IReadOnlyList<IPAddress> addresses;
        if (IPAddress.TryParse(trimmedHost, out IPAddress? literal))
        {
            addresses = [literal];
        }
        else
        {
            addresses = await dnsResolver.ResolveAsync(host, ct);
            if (addresses.Count == 0)
            {
                throw new SocketException((int)SocketError.HostNotFound);
            }
        }

        foreach (IPAddress address in addresses)
        {
            SsrfDecision decision = ipPolicy.Evaluate(address);
            if (!decision.Allowed)
            {
                throw new SsrfBlockedException(decision.Reason);
            }
        }

        IPAddress target = addresses[0];
        Socket socket = new(target.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true,
        };

        try
        {
            await socket.ConnectAsync(target, context.DnsEndPoint.Port, ct);
        }
        catch
        {
            socket.Dispose();
            throw;
        }

        context.InitialRequestMessage.Options.Set(ResolvedIpOptionKey, target);
        return new NetworkStream(socket, ownsSocket: true);
    }
}
