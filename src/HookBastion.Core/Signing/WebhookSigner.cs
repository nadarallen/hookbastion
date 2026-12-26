using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace HookBastion.Core.Signing;

/// <summary>
/// Signs webhook payloads according to the Standard Webhooks v1 specification.
/// </summary>
public static class WebhookSigner
{
    /// <summary>
    /// Computes a Standard Webhooks v1 signature (<c>v1,&lt;base64&gt;</c>) over <c>{id}.{timestamp}.{body}</c>.
    /// </summary>
    /// <param name="secret">Decoded 32-byte signing key.</param>
    /// <param name="id">Unique message identifier; must not be empty or contain <c>'.'</c>.</param>
    /// <param name="timestamp">Unix timestamp in seconds.</param>
    /// <param name="body">Raw UTF-8/binary request body bytes.</param>
    public static string Sign(byte[] secret, string id, long timestamp, ReadOnlySpan<byte> body)
    {
        ArgumentNullException.ThrowIfNull(secret);
        if (secret.Length == 0)
        {
            throw new ArgumentException("Secret must not be empty.", nameof(secret));
        }

        ArgumentException.ThrowIfNullOrEmpty(id);
        if (id.Contains('.', StringComparison.Ordinal))
        {
            throw new ArgumentException("Message id must not contain '.'.", nameof(id));
        }

        Span<byte> hash = stackalloc byte[HMACSHA256.HashSizeInBytes];
        ComputeHash(secret, id, timestamp, body, hash);
        return "v1," + Convert.ToBase64String(hash);
    }

    internal static void ComputeHash(
        ReadOnlySpan<byte> secret,
        string id,
        long timestamp,
        ReadOnlySpan<byte> body,
        Span<byte> destination)
    {
        string prefix = string.Concat(id, ".", timestamp.ToString(CultureInfo.InvariantCulture), ".");
        int prefixByteCount = Encoding.UTF8.GetByteCount(prefix);
        byte[] signedContent = new byte[prefixByteCount + body.Length];
        Encoding.UTF8.GetBytes(prefix, signedContent);
        body.CopyTo(signedContent.AsSpan(prefixByteCount));

        HMACSHA256.HashData(secret, signedContent, destination);
    }
}
