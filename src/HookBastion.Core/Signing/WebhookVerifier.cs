using System.Globalization;
using System.Security.Cryptography;

namespace HookBastion.Core.Signing;

/// <summary>
/// Verifies incoming Standard Webhooks v1 signatures with constant-time comparison and replay protection.
/// </summary>
public static class WebhookVerifier
{
    private const string HeaderId = "webhook-id";
    private const string HeaderTimestamp = "webhook-timestamp";
    private const string HeaderSignature = "webhook-signature";
    private const string VersionPrefix = "v1,";

    /// <summary>
    /// Verifies the <c>webhook-id</c>, <c>webhook-timestamp</c>, and <c>webhook-signature</c> headers
    /// against the raw request body and current time.
    /// </summary>
    public static VerifyResult Verify(
        string secret,
        IReadOnlyDictionary<string, string> headers,
        ReadOnlySpan<byte> body,
        DateTimeOffset now,
        TimeSpan tolerance)
    {
        ArgumentNullException.ThrowIfNull(headers);

        byte[] key;
        try
        {
            key = EndpointSecret.Decode(secret);
        }
        catch (FormatException)
        {
            return new VerifyResult(false, "bad-secret");
        }

        if (!TryGetHeader(headers, HeaderId, out string id) ||
            !TryGetHeader(headers, HeaderTimestamp, out string timestampHeader) ||
            !TryGetHeader(headers, HeaderSignature, out string signatureHeader))
        {
            return new VerifyResult(false, "missing-header");
        }

        if (!IsDigitsOnly(timestampHeader) ||
            !long.TryParse(timestampHeader, NumberStyles.None, CultureInfo.InvariantCulture, out long timestamp))
        {
            return new VerifyResult(false, "bad-timestamp");
        }

        DateTimeOffset signedAt;
        try
        {
            signedAt = DateTimeOffset.FromUnixTimeSeconds(timestamp);
        }
        catch (ArgumentOutOfRangeException)
        {
            return new VerifyResult(false, "timestamp-out-of-range");
        }

        if ((now - signedAt).Duration() > tolerance)
        {
            return new VerifyResult(false, "timestamp-out-of-range");
        }

        if (id.Contains('.', StringComparison.Ordinal))
        {
            return new VerifyResult(false, "no-match");
        }

        Span<byte> expectedHash = stackalloc byte[HMACSHA256.HashSizeInBytes];
        WebhookSigner.ComputeHash(key, id, timestamp, body, expectedHash);

        Span<byte> candidateHash = stackalloc byte[HMACSHA256.HashSizeInBytes];
        foreach (string token in signatureHeader.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!token.StartsWith(VersionPrefix, StringComparison.Ordinal))
            {
                continue;
            }

            if (!Convert.TryFromBase64Chars(token.AsSpan(VersionPrefix.Length), candidateHash, out int bytesWritten) ||
                bytesWritten != HMACSHA256.HashSizeInBytes)
            {
                continue;
            }

            if (CryptographicOperations.FixedTimeEquals(expectedHash, candidateHash))
            {
                return new VerifyResult(true);
            }
        }

        return new VerifyResult(false, "no-match");
    }

    private static bool TryGetHeader(IReadOnlyDictionary<string, string> headers, string name, out string value)
    {
        if (headers.TryGetValue(name, out string? exact) && !string.IsNullOrWhiteSpace(exact))
        {
            value = exact;
            return true;
        }

        foreach (KeyValuePair<string, string> entry in headers)
        {
            if (string.Equals(entry.Key, name, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(entry.Value))
            {
                value = entry.Value;
                return true;
            }
        }

        value = string.Empty;
        return false;
    }

    private static bool IsDigitsOnly(string value)
    {
        foreach (char c in value)
        {
            if (c < '0' || c > '9')
            {
                return false;
            }
        }

        return value.Length > 0;
    }
}
