using HookBastion.Core.Delivery;
using Xunit;

namespace HookBastion.Core.Tests.Delivery;

public sealed class BackoffTests
{
    private readonly BackoffOptions _options = new();

    [Fact]
    public void NextDelay_Attempt1_Between5And10s()
    {
        TimeSpan min = Backoff.NextDelay(1, _options, 0.0);
        TimeSpan mid = Backoff.NextDelay(1, _options, 0.5);
        TimeSpan max = Backoff.NextDelay(1, _options, 1.0);

        Assert.Equal(TimeSpan.FromSeconds(5), min);
        Assert.Equal(TimeSpan.FromSeconds(7.5), mid);
        Assert.Equal(TimeSpan.FromSeconds(10), max);
    }

    [Fact]
    public void NextDelay_Grows_Exponentially()
    {
        TimeSpan a1 = Backoff.NextDelay(1, _options, 1.0);
        TimeSpan a2 = Backoff.NextDelay(2, _options, 1.0);
        TimeSpan a3 = Backoff.NextDelay(3, _options, 1.0);
        TimeSpan a4 = Backoff.NextDelay(4, _options, 1.0);

        Assert.Equal(TimeSpan.FromSeconds(10), a1);
        Assert.Equal(TimeSpan.FromSeconds(20), a2);
        Assert.Equal(TimeSpan.FromSeconds(40), a3);
        Assert.Equal(TimeSpan.FromSeconds(80), a4);
    }

    [Theory]
    [InlineData(20)]
    [InlineData(100)]
    [InlineData(int.MaxValue)]
    public void NextDelay_NeverExceedsCap(int attempt)
    {
        TimeSpan delay = Backoff.NextDelay(attempt, _options, 1.0);

        Assert.Equal(_options.Cap, delay);
    }

    [Fact]
    public void NextDelay_Random0And1_Bounds()
    {
        TimeSpan low = Backoff.NextDelay(3, _options, 0.0);
        TimeSpan high = Backoff.NextDelay(3, _options, 1.0);

        Assert.Equal(TimeSpan.FromSeconds(20), low);
        Assert.Equal(TimeSpan.FromSeconds(40), high);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void NextDelay_InvalidAttempt_Throws(int attempt)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Backoff.NextDelay(attempt, _options, 0.5));
    }

    [Theory]
    [InlineData(-0.01)]
    [InlineData(1.01)]
    [InlineData(double.NaN)]
    public void NextDelay_InvalidRandom_Throws(double random01)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Backoff.NextDelay(1, _options, random01));
    }

    [Fact]
    public void NextDelay_NonPositiveBaseOrCap_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            Backoff.NextDelay(1, new BackoffOptions { Base = TimeSpan.Zero }, 0.5));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            Backoff.NextDelay(1, new BackoffOptions { Cap = TimeSpan.FromSeconds(-1) }, 0.5));
    }
}
