namespace HookBastion.Core.Delivery;

/// <summary>
/// Computes retry delays using exponential backoff with equal jitter.
/// </summary>
public static class Backoff
{
    /// <summary>
    /// Computes the next retry delay for a 1-based attempt number using equal jitter:
    /// <c>d = min(Cap, Base * 2^(attempt - 1))</c>, then <c>d/2 + random01 * d/2</c>.
    /// </summary>
    /// <param name="attempt">The 1-based attempt number that just failed.</param>
    /// <param name="options">The backoff configuration options.</param>
    /// <param name="random01">A uniform random value in the inclusive range [0, 1].</param>
    /// <returns>The delay to wait before the next attempt.</returns>
    public static TimeSpan NextDelay(int attempt, BackoffOptions options, double random01)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (attempt < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(attempt), attempt, "Attempt must be at least 1.");
        }

        if (options.Base <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.Base, "Base delay must be positive.");
        }

        if (options.Cap <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.Cap, "Cap delay must be positive.");
        }

        if (double.IsNaN(random01) || random01 < 0.0 || random01 > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(random01), random01, "Random value must be between 0 and 1.");
        }

        // Compare in double against Cap.Ticks before converting to TimeSpan so large attempts never overflow.
        double capTicks = options.Cap.Ticks;
        double expTicks = options.Base.Ticks * Math.Pow(2.0, attempt - 1);
        double dTicks = double.IsInfinity(expTicks) || expTicks >= capTicks ? capTicks : expTicks;

        double half = dTicks * 0.5;
        double jitteredTicks = half + (random01 * half);
        return TimeSpan.FromTicks((long)Math.Round(jitteredTicks, MidpointRounding.AwayFromZero));
    }
}
