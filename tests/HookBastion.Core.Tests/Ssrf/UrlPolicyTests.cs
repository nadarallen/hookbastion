using HookBastion.Core.Ssrf;
using Xunit;

namespace HookBastion.Core.Tests.Ssrf;

public sealed class UrlPolicyTests
{
    private readonly UrlPolicy _policy = new(new SsrfOptions());
    private readonly UrlPolicy _allowHttpPolicy = new(new SsrfOptions { AllowHttp = true });

    [Theory]
    [InlineData("ftp://a.example", "invalid-url")]
    [InlineData("file:///etc/passwd", "invalid-url")]
    [InlineData("https://user:pw@a.example/", "invalid-url")]
    [InlineData("https://@a.example/", "invalid-url")]
    [InlineData("https://a.example/#x", "invalid-url")]
    [InlineData("https://a.example/#", "invalid-url")]
    [InlineData("https://a.example:22/", "invalid-url")]
    [InlineData("https://a.example:0/", "invalid-url")]
    [InlineData("http://a.example/", "invalid-url")]
    [InlineData("/hook", "invalid-url")]
    [InlineData("https://a.example\\path", "invalid-url")]
    [InlineData("https://a.example/ space", "invalid-url")]
    [InlineData(" https://a.example/", "invalid-url")]
    [InlineData("https://a.example/\n", "invalid-url")]
    [InlineData("https://a%2eexample/", "invalid-url")]
    [InlineData("https://localhost../", "invalid-url")]
    [InlineData("https://localhost/", "ssrf-blocked")]
    [InlineData("https://LOCALHOST./", "ssrf-blocked")]
    [InlineData("https://foo.localhost/", "ssrf-blocked")]
    [InlineData("https://127.0.0.1/", "ssrf-blocked")]
    [InlineData("https://[::1]/", "ssrf-blocked")]
    [InlineData("https://[::ffff:169.254.169.254]/", "ssrf-blocked")]
    [InlineData("https://2130706433/", "ssrf-blocked")]
    [InlineData("https://134744072/", "ssrf-blocked")]
    [InlineData("https://0x7f000001/", "ssrf-blocked")]
    [InlineData("https://0177.0.0.1/", "ssrf-blocked")]
    [InlineData("https://127.1/", "ssrf-blocked")]
    [InlineData("https://127\u30020\u30020\u30021/", "ssrf-blocked")]
    public void Check_RejectedUrl_ReturnsExpectedErrorCode(string url, string expectedErrorCode)
    {
        SsrfUrlResult result = _policy.Check(url);

        Assert.False(result.Ok);
        Assert.Equal(expectedErrorCode, result.ErrorCode);
        Assert.False(string.IsNullOrWhiteSpace(result.Reason));
        Assert.Null(result.Uri);
    }

    [Fact]
    public void Check_UrlExceeding2048Chars_ReturnsInvalidUrl()
    {
        string url = "https://hooks.example.com/" + new string('a', 2049 - "https://hooks.example.com/".Length);
        Assert.Equal(2049, url.Length);

        SsrfUrlResult result = _policy.Check(url);

        Assert.False(result.Ok);
        Assert.Equal("invalid-url", result.ErrorCode);
        Assert.Equal("url-too-long", result.Reason);
    }

    [Fact]
    public void Check_UrlExactly2048Chars_IsAccepted()
    {
        string url = "https://hooks.example.com/" + new string('a', 2048 - "https://hooks.example.com/".Length);
        Assert.Equal(2048, url.Length);

        SsrfUrlResult result = _policy.Check(url);

        Assert.True(result.Ok);
        Assert.NotNull(result.Uri);
    }

    [Theory]
    [InlineData("https://hooks.example.com/x?y=1")]
    [InlineData("https://hooks.example.com:8443/")]
    [InlineData("https://a.example:443/")]
    [InlineData("https://bücher.example/")]
    public void Check_AllowedHttpsUrl_ReturnsSuccess(string url)
    {
        SsrfUrlResult result = _policy.Check(url);

        Assert.True(result.Ok);
        Assert.Null(result.ErrorCode);
        Assert.Null(result.Reason);
        Assert.NotNull(result.Uri);
    }

    [Fact]
    public void Check_HttpUrlWhenAllowHttpTrue_ReturnsSuccess()
    {
        SsrfUrlResult result = _allowHttpPolicy.Check("http://a.example:8080/");

        Assert.True(result.Ok);
        Assert.NotNull(result.Uri);
    }

    [Theory]
    [InlineData("https://2130706433/")]
    [InlineData("https://0x7f000001/")]
    [InlineData("https://0177.0.0.1/")]
    [InlineData("https://127.1/")]
    public void CheckUri_AmbiguousNumericHost_UsesOriginalStringAndBlocks(string rawUrl)
    {
        Uri uri = new(rawUrl, UriKind.Absolute);

        SsrfUrlResult result = _policy.Check(uri);

        Assert.False(result.Ok);
        Assert.Equal("ssrf-blocked", result.ErrorCode);
    }
}
