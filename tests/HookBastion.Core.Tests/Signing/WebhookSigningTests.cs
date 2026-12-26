using System.Text;
using HookBastion.Core.Signing;
using Xunit;

namespace HookBastion.Core.Tests.Signing;

public sealed class WebhookSigningTests
{
    private static readonly byte[] TestKey =
    [
        0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07,
        0x08, 0x09, 0x0a, 0x0b, 0x0c, 0x0d, 0x0e, 0x0f,
        0x10, 0x11, 0x12, 0x13, 0x14, 0x15, 0x16, 0x17,
        0x18, 0x19, 0x1a, 0x1b, 0x1c, 0x1d, 0x1e, 0x1f
    ];

    private static string TestSecret => "whsec_" + Convert.ToBase64String(TestKey);

    [Fact]
    public void Sign_KnownAnswer_MatchesHardCodedValue()
    {
        // Independent calculation:
        // echo -n 'msg_test_001.1700000000.{"event":"ping"}' | openssl dgst -sha256 -mac HMAC -macopt hexkey:000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f
        // -> 34040dc23c8d642d53d60f9aef8c3a8d0eecff31e518daeab6eb941e6b3d2718
        // Base64 of that 32-byte digest: NAQNwjyNZC1T1g+a74w6jQ7s/zHlGNrqtuuUHms9Jxg=
        byte[] body = "{\"event\":\"ping\"}"u8.ToArray();

        string signature = WebhookSigner.Sign(TestKey, "msg_test_001", 1700000000, body);

        Assert.Equal("v1,NAQNwjyNZC1T1g+a74w6jQ7s/zHlGNrqtuuUHms9Jxg=", signature);
    }

    [Fact]
    public void Sign_IdWithDot_Throws()
    {
        byte[] body = "{}"u8.ToArray();
        Assert.Throws<ArgumentException>(() => WebhookSigner.Sign(TestKey, "msg.1", 1700000000, body));
    }

    [Fact]
    public void Verify_RoundTrip_Ok()
    {
        string secret = EndpointSecret.Generate();
        byte[] key = EndpointSecret.Decode(secret);
        byte[] body = Encoding.UTF8.GetBytes("{\"ok\":true}");
        DateTimeOffset now = DateTimeOffset.FromUnixTimeSeconds(1700000000);
        string sig = WebhookSigner.Sign(key, "msg_1", now.ToUnixTimeSeconds(), body);

        var headers = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Webhook-Id"] = "msg_1",
            ["Webhook-Timestamp"] = "1700000000",
            ["Webhook-Signature"] = sig
        };

        VerifyResult result = WebhookVerifier.Verify(secret, headers, body, now, TimeSpan.FromMinutes(5));

        Assert.True(result.IsValid);
        Assert.Null(result.Reason);
    }

    [Fact]
    public void Verify_TamperedBody_Fails()
    {
        DateTimeOffset now = DateTimeOffset.FromUnixTimeSeconds(1700000000);
        string sig = WebhookSigner.Sign(TestKey, "msg_1", 1700000000, "{\"ok\":true}"u8);
        var headers = new Dictionary<string, string>
        {
            ["webhook-id"] = "msg_1",
            ["webhook-timestamp"] = "1700000000",
            ["webhook-signature"] = sig
        };

        VerifyResult result = WebhookVerifier.Verify(
            TestSecret,
            headers,
            "{\"ok\":false}"u8,
            now,
            TimeSpan.FromMinutes(5));

        Assert.False(result.IsValid);
        Assert.Equal("no-match", result.Reason);
    }

    [Fact]
    public void Verify_OldTimestamp_Fails()
    {
        DateTimeOffset now = DateTimeOffset.FromUnixTimeSeconds(1700000301);
        byte[] body = "{}"u8.ToArray();
        string sig = WebhookSigner.Sign(TestKey, "msg_1", 1700000000, body);
        var headers = new Dictionary<string, string>
        {
            ["webhook-id"] = "msg_1",
            ["webhook-timestamp"] = "1700000000",
            ["webhook-signature"] = sig
        };

        VerifyResult result = WebhookVerifier.Verify(TestSecret, headers, body, now, TimeSpan.FromMinutes(5));

        Assert.False(result.IsValid);
        Assert.Equal("timestamp-out-of-range", result.Reason);
    }

    [Fact]
    public void Verify_FutureTimestampBeyondTolerance_Fails()
    {
        DateTimeOffset now = DateTimeOffset.FromUnixTimeSeconds(1700000000);
        byte[] body = "{}"u8.ToArray();
        string sig = WebhookSigner.Sign(TestKey, "msg_1", 1700000301, body);
        var headers = new Dictionary<string, string>
        {
            ["webhook-id"] = "msg_1",
            ["webhook-timestamp"] = "1700000301",
            ["webhook-signature"] = sig
        };

        VerifyResult result = WebhookVerifier.Verify(TestSecret, headers, body, now, TimeSpan.FromMinutes(5));

        Assert.False(result.IsValid);
        Assert.Equal("timestamp-out-of-range", result.Reason);
    }

    [Fact]
    public void Verify_MultipleSignaturesOneValid_Ok()
    {
        DateTimeOffset now = DateTimeOffset.FromUnixTimeSeconds(1700000000);
        byte[] body = "{}"u8.ToArray();
        string validSig = WebhookSigner.Sign(TestKey, "msg_1", 1700000000, body);
        var headers = new Dictionary<string, string>
        {
            ["webhook-id"] = "msg_1",
            ["webhook-timestamp"] = "1700000000",
            ["webhook-signature"] = $"v1a,ignored v1,not_base64!!! {validSig}"
        };

        VerifyResult result = WebhookVerifier.Verify(TestSecret, headers, body, now, TimeSpan.FromMinutes(5));

        Assert.True(result.IsValid);
    }

    [Fact]
    public void Verify_MissingHeader_Fails()
    {
        DateTimeOffset now = DateTimeOffset.FromUnixTimeSeconds(1700000000);
        var headers = new Dictionary<string, string>
        {
            ["webhook-id"] = "msg_1",
            ["webhook-timestamp"] = "1700000000"
        };

        VerifyResult result = WebhookVerifier.Verify(TestSecret, headers, "{}"u8, now, TimeSpan.FromMinutes(5));

        Assert.False(result.IsValid);
        Assert.Equal("missing-header", result.Reason);
    }

    [Fact]
    public void Sign_EmptySecret_ThrowsArgumentException()
    {
        Assert.Throws<ArgumentException>(() => WebhookSigner.Sign([], "msg_1", 1700000000, "{}"u8));
    }

    [Fact]
    public void Verify_BadSecret_Fails()
    {
        DateTimeOffset now = DateTimeOffset.FromUnixTimeSeconds(1700000000);
        var headers = new Dictionary<string, string>
        {
            ["webhook-id"] = "msg_1",
            ["webhook-timestamp"] = "1700000000",
            ["webhook-signature"] = "v1,AAAA"
        };

        VerifyResult result = WebhookVerifier.Verify("not-a-valid-secret", headers, "{}"u8, now, TimeSpan.FromMinutes(5));

        Assert.False(result.IsValid);
        Assert.Equal("bad-secret", result.Reason);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("-1700000000")]
    [InlineData("99999999999999999999999999")]
    public void Verify_BadTimestamp_Fails(string timestampHeader)
    {
        DateTimeOffset now = DateTimeOffset.FromUnixTimeSeconds(1700000000);
        var headers = new Dictionary<string, string>
        {
            ["webhook-id"] = "msg_1",
            ["webhook-timestamp"] = timestampHeader,
            ["webhook-signature"] = "v1,AAAA"
        };

        VerifyResult result = WebhookVerifier.Verify(TestSecret, headers, "{}"u8, now, TimeSpan.FromMinutes(5));

        Assert.False(result.IsValid);
        Assert.Equal("bad-timestamp", result.Reason);
    }

    [Fact]
    public void Verify_TimestampOutOfDateTimeOffsetRange_Fails()
    {
        DateTimeOffset now = DateTimeOffset.FromUnixTimeSeconds(1700000000);
        var headers = new Dictionary<string, string>
        {
            ["webhook-id"] = "msg_1",
            ["webhook-timestamp"] = "9999999999999999",
            ["webhook-signature"] = "v1,AAAA"
        };

        VerifyResult result = WebhookVerifier.Verify(TestSecret, headers, "{}"u8, now, TimeSpan.FromMinutes(5));

        Assert.False(result.IsValid);
        Assert.Equal("timestamp-out-of-range", result.Reason);
    }

    [Fact]
    public void Verify_IdWithDot_Fails()
    {
        DateTimeOffset now = DateTimeOffset.FromUnixTimeSeconds(1700000000);
        var headers = new Dictionary<string, string>
        {
            ["webhook-id"] = "msg.1",
            ["webhook-timestamp"] = "1700000000",
            ["webhook-signature"] = "v1,AAAA"
        };

        VerifyResult result = WebhookVerifier.Verify(TestSecret, headers, "{}"u8, now, TimeSpan.FromMinutes(5));

        Assert.False(result.IsValid);
        Assert.Equal("no-match", result.Reason);
    }

    [Fact]
    public void Verify_WrongLengthSignature_Fails()
    {
        DateTimeOffset now = DateTimeOffset.FromUnixTimeSeconds(1700000000);
        string shortSig = "v1," + Convert.ToBase64String(new byte[16]);
        var headers = new Dictionary<string, string>
        {
            ["webhook-id"] = "msg_1",
            ["webhook-timestamp"] = "1700000000",
            ["webhook-signature"] = shortSig
        };

        VerifyResult result = WebhookVerifier.Verify(TestSecret, headers, "{}"u8, now, TimeSpan.FromMinutes(5));

        Assert.False(result.IsValid);
        Assert.Equal("no-match", result.Reason);
    }
}
