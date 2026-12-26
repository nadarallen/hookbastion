using HookBastion.Core.Delivery;
using Xunit;

namespace HookBastion.Core.Tests.Delivery;

public sealed class RetryAfterTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("0", 0)]
    [InlineData("120", 120)]
    [InlineData("  45  ", 45)]
    public void RetryAfter_Seconds(string header, int expectedSeconds)
    {
        bool parsed = RetryAfter.TryParse(header, Now, out TimeSpan delay);

        Assert.True(parsed);
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), delay);
    }

    [Fact]
    public void RetryAfter_HugeSeconds_DoesNotOverflow()
    {
        bool parsed = RetryAfter.TryParse("99999999999999999999999", Now, out TimeSpan delay);

        Assert.True(parsed);
        Assert.Equal(TimeSpan.MaxValue, delay);
    }

    [Fact]
    public void RetryAfter_HttpDate()
    {
        bool parsedFuture = RetryAfter.TryParse("Sat, 26 Dec 2026 12:02:30 GMT", Now, out TimeSpan futureDelay);
        bool parsedPast = RetryAfter.TryParse("Sat, 26 Dec 2026 11:59:00 GMT", Now, out TimeSpan pastDelay);

        Assert.True(parsedFuture);
        Assert.Equal(TimeSpan.FromSeconds(150), futureDelay);
        Assert.True(parsedPast);
        Assert.Equal(TimeSpan.Zero, pastDelay);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("-5")]
    [InlineData("+5")]
    [InlineData("1.5")]
    [InlineData("not-a-date")]
    public void RetryAfter_Garbage_False(string? header)
    {
        bool parsed = RetryAfter.TryParse(header, Now, out TimeSpan delay);

        Assert.False(parsed);
        Assert.Equal(TimeSpan.Zero, delay);
    }
}
