using HookBastion.Core.Signing;
using Xunit;

namespace HookBastion.Core.Tests.Signing;

public sealed class EndpointSecretTests
{
    [Fact]
    public void Generate_Is32BytesAndPrefixed()
    {
        string secret = EndpointSecret.Generate();

        Assert.StartsWith("whsec_", secret, StringComparison.Ordinal);
        byte[] decoded = EndpointSecret.Decode(secret);
        Assert.Equal(32, decoded.Length);
    }

    [Theory]
    [InlineData("sec_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    [InlineData("")]
    public void Decode_BadPrefix_Throws(string secret)
    {
        Assert.Throws<FormatException>(() => EndpointSecret.Decode(secret));
    }

    [Fact]
    public void Decode_BadBase64_ThrowsWithoutLeakingSecret()
    {
        const string badSecret = "whsec_not-valid-base64!!!";
        FormatException ex = Assert.Throws<FormatException>(() => EndpointSecret.Decode(badSecret));
        Assert.DoesNotContain(badSecret, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Decode_WrongLength_Throws()
    {
        string shortSecret = "whsec_" + Convert.ToBase64String(new byte[16]);
        Assert.Throws<FormatException>(() => EndpointSecret.Decode(shortSecret));
    }
}
