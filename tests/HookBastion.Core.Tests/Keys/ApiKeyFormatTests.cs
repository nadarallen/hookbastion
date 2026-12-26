using System.Security.Cryptography;
using System.Text.RegularExpressions;
using HookBastion.Core.Keys;
using Xunit;

namespace HookBastion.Core.Tests.Keys;

public sealed partial class ApiKeyFormatTests
{
    [GeneratedRegex("^hb_[a-z2-7]{8}_[A-Za-z0-9_-]{43}$")]
    private static partial Regex KeyPattern();

    [Fact]
    public void Generate_Format_MatchesPattern()
    {
        GeneratedApiKey generated = ApiKeyFormat.Generate();

        Assert.Matches(KeyPattern(), generated.FullKey);
        Assert.Equal(8, generated.KeyId.Length);
        Assert.Equal(32, generated.SecretHash.Length);
        Assert.StartsWith($"hb_{generated.KeyId}_", generated.FullKey, StringComparison.Ordinal);
    }

    [Fact]
    public void TryParse_WrongPrefix_False()
    {
        GeneratedApiKey generated = ApiKeyFormat.Generate();
        string wrongPrefix = string.Concat("xx_", generated.FullKey.AsSpan(3));

        bool ok = ApiKeyFormat.TryParse(wrongPrefix, out string keyId, out byte[] secretHash);

        Assert.False(ok);
        Assert.Equal(string.Empty, keyId);
        Assert.Empty(secretHash);
    }

    [Fact]
    public void TryParse_Valid_ReturnsHash()
    {
        GeneratedApiKey generated = ApiKeyFormat.Generate();

        bool ok = ApiKeyFormat.TryParse(generated.FullKey, out string keyId, out byte[] secretHash);

        Assert.True(ok);
        Assert.Equal(generated.KeyId, keyId);
        Assert.True(ApiKeyFormat.Verify(generated.SecretHash, secretHash));
    }

    [Fact]
    public void TryParse_NonCanonicalBase64Url_False()
    {
        GeneratedApiKey generated = ApiKeyFormat.Generate();
        char[] chars = generated.FullKey.ToCharArray();
        // 'A' (0) -> 'B' (1) sets an unused trailing bit while still decoding to 32 bytes.
        chars[^1] = chars[^1] == 'A' ? 'B' : (char)(chars[^1] ^ 1);
        string nonCanonical = new(chars);

        bool ok = ApiKeyFormat.TryParse(nonCanonical, out _, out _);

        Assert.False(ok);
    }

    [Fact]
    public void TryParse_InvalidLengthOrKeyId_False()
    {
        GeneratedApiKey generated = ApiKeyFormat.Generate();

        Assert.False(ApiKeyFormat.TryParse(null, out _, out _));
        Assert.False(ApiKeyFormat.TryParse(string.Empty, out _, out _));
        Assert.False(ApiKeyFormat.TryParse(generated.FullKey[..^1], out _, out _));
        Assert.False(ApiKeyFormat.TryParse(generated.FullKey + "A", out _, out _));

        char[] badId = generated.FullKey.ToCharArray();
        badId[3] = '1';
        Assert.False(ApiKeyFormat.TryParse(new string(badId), out _, out _));
    }

    [Fact]
    public void Verify_ConstantTime_DifferentLengthFalse()
    {
        byte[] valid = RandomNumberGenerator.GetBytes(32);
        byte[] shorter = RandomNumberGenerator.GetBytes(31);
        byte[] longer = RandomNumberGenerator.GetBytes(33);
        byte[] different = RandomNumberGenerator.GetBytes(32);

        Assert.False(ApiKeyFormat.Verify(valid, shorter));
        Assert.False(ApiKeyFormat.Verify(shorter, valid));
        Assert.False(ApiKeyFormat.Verify(valid, longer));
        Assert.False(ApiKeyFormat.Verify(valid, different));
        Assert.True(ApiKeyFormat.Verify(valid, valid));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("unknown")]
    [InlineData("Publish")]
    [InlineData("ADMIN")]
    [InlineData("3")]
    [InlineData("0")]
    [InlineData("none")]
    public void Scope_Parse_Unknown_Throws(string? value)
    {
        Assert.Throws<ArgumentException>(() => KeyScopeFormat.Parse(value));
    }

    [Theory]
    [InlineData("publish", KeyScope.Publish)]
    [InlineData("admin", KeyScope.Admin)]
    public void Scope_Parse_Valid_ReturnsExpected(string value, KeyScope expected)
    {
        Assert.Equal(expected, KeyScopeFormat.Parse(value));
    }

    [Fact]
    public void Scope_Format_Valid_ReturnsExpected()
    {
        Assert.Equal("publish", KeyScopeFormat.Format(KeyScope.Publish));
        Assert.Equal("admin", KeyScopeFormat.Format(KeyScope.Admin));
        Assert.Equal("publish,admin", KeyScopeFormat.Format(KeyScope.Publish | KeyScope.Admin));
        Assert.Throws<ArgumentException>(() => KeyScopeFormat.Format(KeyScope.None));
    }
}
