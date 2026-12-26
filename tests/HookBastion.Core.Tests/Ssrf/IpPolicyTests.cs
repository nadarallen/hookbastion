using System.Net;
using HookBastion.Core.Ssrf;
using Xunit;

namespace HookBastion.Core.Tests.Ssrf;

public sealed class IpPolicyTests
{
    private readonly IpPolicy _policy = new(new SsrfOptions());

    [Theory]
    [InlineData("0.0.0.0", "ipv4-this-network")]
    [InlineData("0.1.2.3", "ipv4-this-network")]
    [InlineData("0.255.255.255", "ipv4-this-network")]
    [InlineData("10.0.0.0", "ipv4-private")]
    [InlineData("10.0.0.1", "ipv4-private")]
    [InlineData("10.255.255.255", "ipv4-private")]
    [InlineData("100.64.0.0", "ipv4-cgnat")]
    [InlineData("100.64.0.1", "ipv4-cgnat")]
    [InlineData("100.127.255.255", "ipv4-cgnat")]
    [InlineData("127.0.0.0", "ipv4-loopback")]
    [InlineData("127.0.0.1", "ipv4-loopback")]
    [InlineData("127.255.255.254", "ipv4-loopback")]
    [InlineData("127.255.255.255", "ipv4-loopback")]
    [InlineData("169.254.0.0", "ipv4-link-local")]
    [InlineData("169.254.0.1", "ipv4-link-local")]
    [InlineData("169.254.169.254", "metadata")]
    [InlineData("169.254.255.255", "ipv4-link-local")]
    [InlineData("172.16.0.0", "ipv4-private")]
    [InlineData("172.16.0.1", "ipv4-private")]
    [InlineData("172.31.255.255", "ipv4-private")]
    [InlineData("192.0.0.0", "ipv4-ietf-protocol")]
    [InlineData("192.0.0.1", "ipv4-ietf-protocol")]
    [InlineData("192.0.0.255", "ipv4-ietf-protocol")]
    [InlineData("192.0.2.0", "ipv4-documentation")]
    [InlineData("192.0.2.1", "ipv4-documentation")]
    [InlineData("192.0.2.255", "ipv4-documentation")]
    [InlineData("192.88.99.0", "ipv4-6to4-relay")]
    [InlineData("192.88.99.1", "ipv4-6to4-relay")]
    [InlineData("192.88.99.255", "ipv4-6to4-relay")]
    [InlineData("192.168.0.0", "ipv4-private")]
    [InlineData("192.168.1.1", "ipv4-private")]
    [InlineData("192.168.255.255", "ipv4-private")]
    [InlineData("198.18.0.0", "ipv4-benchmarking")]
    [InlineData("198.18.0.1", "ipv4-benchmarking")]
    [InlineData("198.19.255.255", "ipv4-benchmarking")]
    [InlineData("198.51.100.0", "ipv4-documentation")]
    [InlineData("198.51.100.1", "ipv4-documentation")]
    [InlineData("198.51.100.255", "ipv4-documentation")]
    [InlineData("203.0.113.0", "ipv4-documentation")]
    [InlineData("203.0.113.1", "ipv4-documentation")]
    [InlineData("203.0.113.255", "ipv4-documentation")]
    [InlineData("224.0.0.0", "ipv4-multicast")]
    [InlineData("224.0.0.1", "ipv4-multicast")]
    [InlineData("239.255.255.255", "ipv4-multicast")]
    [InlineData("240.0.0.0", "ipv4-reserved")]
    [InlineData("240.0.0.1", "ipv4-reserved")]
    [InlineData("255.255.255.254", "ipv4-reserved")]
    [InlineData("255.255.255.255", "ipv4-reserved")]
    [InlineData("::", "ipv6-unspecified")]
    [InlineData("::1", "ipv6-loopback")]
    [InlineData("::ffff:127.0.0.1", "ipv4-loopback")]
    [InlineData("::ffff:169.254.169.254", "metadata")]
    [InlineData("::ffff:10.0.0.1", "ipv4-private")]
    [InlineData("::127.0.0.1", "ipv6-ipv4-compatible")]
    [InlineData("::8.8.8.8", "ipv6-ipv4-compatible")]
    [InlineData("64:ff9b::7f00:1", "ipv4-loopback")]
    [InlineData("64:ff9b::a9fe:a9fe", "metadata")]
    [InlineData("64:ff9b:1::1", "ipv6-nat64-local")]
    [InlineData("100::1", "ipv6-discard")]
    [InlineData("2001::", "ipv6-teredo")]
    [InlineData("2001::1", "ipv6-teredo")]
    [InlineData("2001:100::", "ipv6-ietf-protocol")]
    [InlineData("2001:1ff:ffff:ffff:ffff:ffff:ffff:ffff", "ipv6-ietf-protocol")]
    [InlineData("2001:db8::1", "ipv6-documentation")]
    [InlineData("3fff::", "ipv6-documentation")]
    [InlineData("3fff:fff:ffff:ffff:ffff:ffff:ffff:ffff", "ipv6-documentation")]
    [InlineData("2002:7f00:1::1", "ipv6-6to4")]
    [InlineData("fc00::1", "ipv6-unique-local")]
    [InlineData("fd00:ec2::254", "metadata")]
    [InlineData("fe80::1", "ipv6-link-local")]
    [InlineData("fe80::1%3", "ipv6-link-local")]
    [InlineData("fec0::1", "ipv6-site-local")]
    [InlineData("ff02::1", "ipv6-multicast")]
    public void Evaluate_Blocked_ReturnsReason(string ip, string expectedReason)
    {
        SsrfDecision decision = _policy.Evaluate(IPAddress.Parse(ip));

        Assert.False(decision.Allowed);
        Assert.Equal(expectedReason, decision.Reason);
    }

    [Theory]
    [InlineData("1.1.1.1")]
    [InlineData("8.8.8.8")]
    [InlineData("172.15.255.255")]
    [InlineData("172.32.0.0")]
    [InlineData("100.63.255.255")]
    [InlineData("100.128.0.0")]
    [InlineData("169.253.255.255")]
    [InlineData("192.167.255.255")]
    [InlineData("2001:200::")]
    [InlineData("3fff:1000::")]
    [InlineData("2606:4700:4700::1111")]
    [InlineData("::ffff:8.8.8.8")]
    [InlineData("64:ff9b::808:808")]
    public void Evaluate_Allowed_Boundaries(string ip)
    {
        SsrfDecision decision = _policy.Evaluate(IPAddress.Parse(ip));

        Assert.True(decision.Allowed);
    }

    [Fact]
    public void Evaluate_AllowedCidrs_Reallows127()
    {
        var policy = new IpPolicy(new SsrfOptions { AllowedCidrs = ["127.0.0.1/32"] });

        Assert.True(policy.Evaluate(IPAddress.Parse("127.0.0.1")).Allowed);
        Assert.True(policy.Evaluate(IPAddress.Parse("::ffff:127.0.0.1")).Allowed);
        Assert.False(policy.Evaluate(IPAddress.Parse("127.0.0.2")).Allowed);
        Assert.False(policy.Evaluate(IPAddress.Parse("::8.8.8.8")).Allowed);
    }

    [Fact]
    public void Evaluate_AllowedCidrs_NeverReallowsMetadata()
    {
        var policy = new IpPolicy(new SsrfOptions { AllowedCidrs = ["169.254.0.0/16", "fd00::/8"] });

        SsrfDecision v4Metadata = policy.Evaluate(IPAddress.Parse("169.254.169.254"));
        SsrfDecision mappedMetadata = policy.Evaluate(IPAddress.Parse("::ffff:169.254.169.254"));
        SsrfDecision nat64Metadata = policy.Evaluate(IPAddress.Parse("64:ff9b::a9fe:a9fe"));
        SsrfDecision v6Metadata = policy.Evaluate(IPAddress.Parse("fd00:ec2::254"));

        Assert.False(v4Metadata.Allowed);
        Assert.Equal("metadata", v4Metadata.Reason);
        Assert.False(mappedMetadata.Allowed);
        Assert.Equal("metadata", mappedMetadata.Reason);
        Assert.False(nat64Metadata.Allowed);
        Assert.Equal("metadata", nat64Metadata.Reason);
        Assert.False(v6Metadata.Allowed);
        Assert.Equal("metadata", v6Metadata.Reason);

        Assert.True(policy.Evaluate(IPAddress.Parse("169.254.1.1")).Allowed);
    }

    [Fact]
    public void EvaluateAll_Empty_Blocked()
    {
        SsrfDecision decision = _policy.EvaluateAll([]);

        Assert.False(decision.Allowed);
        Assert.Equal("no-addresses", decision.Reason);
    }

    [Fact]
    public void EvaluateAll_PublicAndPrivate_Blocked()
    {
        SsrfDecision decision = _policy.EvaluateAll([IPAddress.Parse("1.1.1.1"), IPAddress.Parse("10.0.0.1")]);

        Assert.False(decision.Allowed);
        Assert.Equal("mixed-answer", decision.Reason);
    }

    [Fact]
    public void EvaluateAll_AllPublic_Allowed()
    {
        SsrfDecision decision = _policy.EvaluateAll([IPAddress.Parse("1.1.1.1"), IPAddress.Parse("8.8.8.8")]);

        Assert.True(decision.Allowed);
    }

    [Fact]
    public void Constructor_InvalidCidr_ThrowsArgumentException()
    {
        Assert.Throws<ArgumentException>(() => new IpPolicy(new SsrfOptions { AllowedCidrs = ["not-a-cidr"] }));
        Assert.Throws<ArgumentException>(() => new IpPolicy(new SsrfOptions { AllowedCidrs = ["   "] }));
    }

    [Fact]
    public void Evaluate_Ipv6NonGlobal_BlockedUnlessOverridden()
    {
        SsrfDecision blocked = _policy.Evaluate(IPAddress.Parse("4000::1"));
        Assert.False(blocked.Allowed);
        Assert.Equal("ipv6-non-global", blocked.Reason);

        var overridePolicy = new IpPolicy(new SsrfOptions { AllowedCidrs = ["4000::/16"] });
        SsrfDecision allowed = overridePolicy.Evaluate(IPAddress.Parse("4000::1"));
        Assert.True(allowed.Allowed);
        Assert.Equal("allowed-by-override", allowed.Reason);
    }

    [Fact]
    public void EvaluateAll_AllBlocked_ReturnsFirstBlockedReason()
    {
        SsrfDecision decision = _policy.EvaluateAll([IPAddress.Parse("10.0.0.1"), IPAddress.Parse("192.168.1.1")]);

        Assert.False(decision.Allowed);
        Assert.Equal("ipv4-private", decision.Reason);
    }
}
