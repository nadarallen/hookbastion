using System.Net;

namespace HookBastion.Core.Ssrf;

/// <summary>
/// Defines the binding SSRF blocked IPv4 and IPv6 ranges and their stable reason codes.
/// </summary>
internal static class BlockedRanges
{
    public const string AllowedReason = "allowed";
    public const string AllowedByOverrideReason = "allowed-by-override";
    public const string MetadataReason = "metadata";
    public const string NoAddressesReason = "no-addresses";
    public const string MixedAnswerReason = "mixed-answer";
    public const string Ipv6NonGlobalReason = "ipv6-non-global";
    public const string UnsupportedAddressFamilyReason = "unsupported-address-family";

    public static readonly IPNetwork MetadataIpv4 = IPNetwork.Parse("169.254.169.254/32");
    public static readonly IPNetwork MetadataIpv6 = IPNetwork.Parse("fd00:ec2::254/128");

    public static readonly IPNetwork Ipv4Compatible = IPNetwork.Parse("::/96");
    public static readonly IPNetwork Nat64WellKnown = IPNetwork.Parse("64:ff9b::/96");
    public static readonly IPNetwork Ipv6GlobalUnicast = IPNetwork.Parse("2000::/3");

    public static readonly IReadOnlyList<(IPNetwork Network, string Reason)> Ipv4 =
    [
        (IPNetwork.Parse("0.0.0.0/8"), "ipv4-this-network"),
        (IPNetwork.Parse("10.0.0.0/8"), "ipv4-private"),
        (IPNetwork.Parse("100.64.0.0/10"), "ipv4-cgnat"),
        (IPNetwork.Parse("127.0.0.0/8"), "ipv4-loopback"),
        (IPNetwork.Parse("169.254.0.0/16"), "ipv4-link-local"),
        (IPNetwork.Parse("172.16.0.0/12"), "ipv4-private"),
        (IPNetwork.Parse("192.0.0.0/24"), "ipv4-ietf-protocol"),
        (IPNetwork.Parse("192.0.2.0/24"), "ipv4-documentation"),
        (IPNetwork.Parse("192.88.99.0/24"), "ipv4-6to4-relay"),
        (IPNetwork.Parse("192.168.0.0/16"), "ipv4-private"),
        (IPNetwork.Parse("198.18.0.0/15"), "ipv4-benchmarking"),
        (IPNetwork.Parse("198.51.100.0/24"), "ipv4-documentation"),
        (IPNetwork.Parse("203.0.113.0/24"), "ipv4-documentation"),
        (IPNetwork.Parse("224.0.0.0/4"), "ipv4-multicast"),
        (IPNetwork.Parse("240.0.0.0/4"), "ipv4-reserved"),
        (IPNetwork.Parse("255.255.255.255/32"), "ipv4-broadcast"),
    ];

    public static readonly IReadOnlyList<(IPNetwork Network, string Reason)> Ipv6 =
    [
        (IPNetwork.Parse("::/128"), "ipv6-unspecified"),
        (IPNetwork.Parse("::1/128"), "ipv6-loopback"),
        (Ipv4Compatible, "ipv6-ipv4-compatible"),
        (IPNetwork.Parse("64:ff9b:1::/48"), "ipv6-nat64-local"),
        (IPNetwork.Parse("100::/64"), "ipv6-discard"),
        (IPNetwork.Parse("2001::/32"), "ipv6-teredo"),
        (IPNetwork.Parse("2001::/23"), "ipv6-ietf-protocol"),
        (IPNetwork.Parse("2001:db8::/32"), "ipv6-documentation"),
        (IPNetwork.Parse("3fff::/20"), "ipv6-documentation"),
        (IPNetwork.Parse("2002::/16"), "ipv6-6to4"),
        (IPNetwork.Parse("fc00::/7"), "ipv6-unique-local"),
        (IPNetwork.Parse("fe80::/10"), "ipv6-link-local"),
        (IPNetwork.Parse("fec0::/10"), "ipv6-site-local"),
        (IPNetwork.Parse("ff00::/8"), "ipv6-multicast"),
    ];
}
