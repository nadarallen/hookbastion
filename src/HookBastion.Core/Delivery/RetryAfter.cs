using System.Globalization;

namespace HookBastion.Core.Delivery;

/// <summary>
/// Parses HTTP <c>Retry-After</c> header values into a <see cref="TimeSpan"/> delay.
/// </summary>
public static class RetryAfter
{
    private static readonly string[] HttpDateFormats =
    [
        "r",
        "ddd, dd MMM yyyy HH:mm:ss 'GMT'",
        "dddd, dd-MMM-yy HH:mm:ss 'GMT'",
        "ddd MMM d HH:mm:ss yyyy",
        "ddd MMM  d HH:mm:ss yyyy",
    ];

    private static readonly long MaxTimeSpanSeconds = TimeSpan.MaxValue.Ticks / TimeSpan.TicksPerSecond;

    /// <summary>
    /// Attempts to parse a <c>Retry-After</c> header value (delta-seconds or HTTP-date).
    /// The caller is responsible for capping the returned delay at <see cref="BackoffOptions.Cap"/>.
    /// </summary>
    /// <param name="header">The raw <c>Retry-After</c> header value.</param>
    /// <param name="now">The current UTC timestamp used to compute relative delays for HTTP-dates.</param>
    /// <param name="delay">When this method returns <see langword="true"/>, contains the parsed delay.</param>
    /// <returns><see langword="true"/> if the header was valid; otherwise, <see langword="false"/>.</returns>
    public static bool TryParse(string? header, DateTimeOffset now, out TimeSpan delay)
    {
        delay = TimeSpan.Zero;

        if (string.IsNullOrWhiteSpace(header))
        {
            return false;
        }

        ReadOnlySpan<char> trimmed = header.AsSpan().Trim();

        if (IsAllAsciiDigits(trimmed))
        {
            if (long.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out long seconds)
                && seconds <= MaxTimeSpanSeconds)
            {
                delay = TimeSpan.FromSeconds(seconds);
            }
            else
            {
                // Clamp huge digit-only values to TimeSpan.MaxValue; the caller applies BackoffOptions.Cap.
                delay = TimeSpan.MaxValue;
            }

            return true;
        }

        if (DateTimeOffset.TryParseExact(
            trimmed,
            HttpDateFormats,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out DateTimeOffset retryAt))
        {
            delay = retryAt <= now ? TimeSpan.Zero : retryAt - now;
            return true;
        }

        return false;
    }

    private static bool IsAllAsciiDigits(ReadOnlySpan<char> span)
    {
        if (span.IsEmpty)
        {
            return false;
        }

        foreach (char c in span)
        {
            if (!char.IsAsciiDigit(c))
            {
                return false;
            }
        }

        return true;
    }
}
