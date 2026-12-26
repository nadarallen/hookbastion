using System.Net;
using System.Net.Sockets;

namespace HookBastion.Core.Ssrf;

/// <summary>
/// Evaluates resolved IP addresses against the SSRF blocked-range policy and optional allowlist overrides.
/// </summary>
public sealed class IpPolicy
{
    private readonly IPNetwork[] _allowedCidrs;

    /// <summary>
    /// Initializes a new instance of the <see cref="IpPolicy"/> class.
    /// </summary>
    /// <param name="options">SSRF configuration options.</param>
    public IpPolicy(SsrfOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        _allowedCidrs = new IPNetwork[options.AllowedCidrs.Count];
        for (int i = 0; i < options.AllowedCidrs.Count; i++)
        {
            string cidr = options.AllowedCidrs[i];
            if (string.IsNullOrWhiteSpace(cidr) || !IPNetwork.TryParse(cidr, out IPNetwork network))
            {
                throw new ArgumentException($"Invalid CIDR in SsrfOptions.AllowedCidrs: '{cidr}'.", nameof(options));
            }

            _allowedCidrs[i] = network;
        }
    }

    /// <summary>
    /// Evaluates a single IP address, normalising IPv4-mapped, IPv4-compatible, and NAT64 forms.
    /// </summary>
    /// <param name="address">The IP address to evaluate.</param>
    /// <returns>A decision indicating whether the address is allowed and the reason code.</returns>
    public SsrfDecision Evaluate(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            return EvaluateIpv4(address);
        }

        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return new SsrfDecision(false, BlockedRanges.UnsupportedAddressFamilyReason);
        }

        // Strip any IPv6 scope id (e.g. fe80::1%3) so range checks are unaffected.
        IPAddress normalized = StripScopeId(address);

        if (normalized.IsIPv4MappedToIPv6)
        {
            return EvaluateIpv4(normalized.MapToIPv4());
        }

        // IPv4-compatible (::/96) is always blocked, even if the embedded IPv4 is public.
        if (BlockedRanges.Ipv4Compatible.Contains(normalized))
        {
            return EvaluateBlockedTable(normalized, BlockedRanges.Ipv6, allowOverride: false);
        }

        if (BlockedRanges.Nat64WellKnown.Contains(normalized))
        {
            Span<byte> bytes = stackalloc byte[16];
            normalized.TryWriteBytes(bytes, out _);
            return EvaluateIpv4(new IPAddress(bytes[12..]));
        }

        if (BlockedRanges.MetadataIpv6.Contains(normalized))
        {
            return new SsrfDecision(false, BlockedRanges.MetadataReason);
        }

        SsrfDecision tableDecision = EvaluateBlockedTable(normalized, BlockedRanges.Ipv6, allowOverride: true);
        if (!tableDecision.Allowed)
        {
            return tableDecision;
        }

        if (!BlockedRanges.Ipv6GlobalUnicast.Contains(normalized))
        {
            return IsAllowedByOverride(normalized)
                ? new SsrfDecision(true, BlockedRanges.AllowedByOverrideReason)
                : new SsrfDecision(false, BlockedRanges.Ipv6NonGlobalReason);
        }

        return new SsrfDecision(true, BlockedRanges.AllowedReason);
    }

    /// <summary>
    /// Evaluates all resolved IP addresses for a host. Blocks if the list is empty or any address is blocked.
    /// </summary>
    /// <param name="addresses">The resolved IP addresses.</param>
    /// <returns>A combined decision for the address list.</returns>
    public SsrfDecision EvaluateAll(IReadOnlyList<IPAddress> addresses)
    {
        ArgumentNullException.ThrowIfNull(addresses);

        if (addresses.Count == 0)
        {
            return new SsrfDecision(false, BlockedRanges.NoAddressesReason);
        }

        bool anyAllowed = false;
        string? firstBlockedReason = null;

        for (int i = 0; i < addresses.Count; i++)
        {
            SsrfDecision decision = Evaluate(addresses[i]);
            if (decision.Allowed)
            {
                anyAllowed = true;
            }
            else
            {
                firstBlockedReason ??= decision.Reason;
            }
        }

        if (firstBlockedReason is null)
        {
            return new SsrfDecision(true, BlockedRanges.AllowedReason);
        }

        return anyAllowed
            ? new SsrfDecision(false, BlockedRanges.MixedAnswerReason)
            : new SsrfDecision(false, firstBlockedReason);
    }

    private SsrfDecision EvaluateIpv4(IPAddress ipv4)
    {
        if (BlockedRanges.MetadataIpv4.Contains(ipv4))
        {
            return new SsrfDecision(false, BlockedRanges.MetadataReason);
        }

        SsrfDecision tableDecision = EvaluateBlockedTable(ipv4, BlockedRanges.Ipv4, allowOverride: true);
        return tableDecision.Allowed
            ? new SsrfDecision(true, BlockedRanges.AllowedReason)
            : tableDecision;
    }

    private SsrfDecision EvaluateBlockedTable(
        IPAddress address,
        IReadOnlyList<(IPNetwork Network, string Reason)> table,
        bool allowOverride)
    {
        for (int i = 0; i < table.Count; i++)
        {
            (IPNetwork network, string reason) = table[i];
            if (network.Contains(address))
            {
                if (allowOverride && IsAllowedByOverride(address))
                {
                    return new SsrfDecision(true, BlockedRanges.AllowedByOverrideReason);
                }

                return new SsrfDecision(false, reason);
            }
        }

        return new SsrfDecision(true, BlockedRanges.AllowedReason);
    }

    private bool IsAllowedByOverride(IPAddress address)
    {
        for (int i = 0; i < _allowedCidrs.Length; i++)
        {
            if (_allowedCidrs[i].Contains(address))
            {
                return true;
            }
        }

        return false;
    }

    private static IPAddress StripScopeId(IPAddress address)
    {
        if (address.ScopeId == 0)
        {
            return address;
        }

        Span<byte> bytes = stackalloc byte[16];
        address.TryWriteBytes(bytes, out _);
        return new IPAddress(bytes);
    }
}
