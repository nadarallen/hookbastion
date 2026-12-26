using System.Buffers.Text;
using System.Security.Cryptography;

namespace HookBastion.Core.Keys;

/// <summary>
/// Represents a newly generated API key, its identifier, and the SHA-256 hash of its secret.
/// </summary>
/// <param name="FullKey">The full API key to show to the caller once.</param>
/// <param name="KeyId">The 8-character public identifier of the key.</param>
/// <param name="SecretHash">The 32-byte SHA-256 hash of the secret bytes.</param>
public readonly record struct GeneratedApiKey(string FullKey, string KeyId, byte[] SecretHash);

/// <summary>
/// Generates, parses, and verifies API keys in the format <c>hb_&lt;keyId&gt;_&lt;secret&gt;</c>.
/// </summary>
public static class ApiKeyFormat
{
    private const string Prefix = "hb_";
    private const char Separator = '_';
    private const string KeyIdAlphabet = "abcdefghijklmnopqrstuvwxyz234567";
    private const int KeyIdLength = 8;
    private const int SecretByteLength = 32;
    private const int SecretCharLength = 43;
    private const int TotalLength = 3 + KeyIdLength + 1 + SecretCharLength;
    private const int HashByteLength = 32;

    /// <summary>
    /// Generates a new API key with a random 8-character identifier and 32-byte secret.
    /// </summary>
    public static GeneratedApiKey Generate()
    {
        string keyId = RandomNumberGenerator.GetString(KeyIdAlphabet, KeyIdLength);
        Span<byte> secretBytes = stackalloc byte[SecretByteLength];
        RandomNumberGenerator.Fill(secretBytes);

        string secret = Base64Url.EncodeToString(secretBytes);
        byte[] secretHash = SHA256.HashData(secretBytes);
        string fullKey = string.Create(TotalLength, (keyId, secret), static (span, state) =>
        {
            Prefix.CopyTo(span);
            state.keyId.CopyTo(span[3..]);
            span[11] = Separator;
            state.secret.CopyTo(span[12..]);
        });

        return new GeneratedApiKey(fullKey, keyId, secretHash);
    }

    /// <summary>
    /// Attempts to parse a presented API key into its identifier and secret hash without throwing.
    /// </summary>
    /// <remarks>
    /// Rejects non-canonical base64url encodings where unused trailing bits are non-zero so each key has a single valid spelling.
    /// </remarks>
    public static bool TryParse(string? presented, out string keyId, out byte[] secretHash)
    {
        keyId = string.Empty;
        secretHash = [];

        if (presented is null || presented.Length != TotalLength)
        {
            return false;
        }

        ReadOnlySpan<char> span = presented.AsSpan();
        if (!span.StartsWith(Prefix, StringComparison.Ordinal) || span[11] != Separator)
        {
            return false;
        }

        ReadOnlySpan<char> idSpan = span.Slice(3, KeyIdLength);
        foreach (char c in idSpan)
        {
            if (!IsKeyIdChar(c))
            {
                return false;
            }
        }

        ReadOnlySpan<char> secretSpan = span.Slice(12, SecretCharLength);
        if (!IsCanonicalLastBase64UrlChar(secretSpan[^1]))
        {
            return false;
        }

        Span<byte> secretBytes = stackalloc byte[SecretByteLength];
        if (!Base64Url.TryDecodeFromChars(secretSpan, secretBytes, out int bytesWritten) || bytesWritten != SecretByteLength)
        {
            return false;
        }

        keyId = new string(idSpan);
        secretHash = SHA256.HashData(secretBytes);
        return true;
    }

    /// <summary>
    /// Compares two 32-byte secret hashes in constant time.
    /// </summary>
    public static bool Verify(ReadOnlySpan<byte> stored, ReadOnlySpan<byte> presented)
    {
        if (stored.Length != HashByteLength || presented.Length != HashByteLength)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(stored, presented);
    }

    private static bool IsKeyIdChar(char c) =>
        (c >= 'a' && c <= 'z') || (c >= '2' && c <= '7');

    private static bool IsCanonicalLastBase64UrlChar(char c)
    {
        int value = c switch
        {
            >= 'A' and <= 'Z' => c - 'A',
            >= 'a' and <= 'z' => c - 'a' + 26,
            >= '0' and <= '9' => c - '0' + 52,
            '-' => 62,
            '_' => 63,
            _ => -1,
        };

        // 32 bytes = 256 bits; 43 base64url chars = 258 bits, so the lowest 2 bits of the last char must be 0.
        return value >= 0 && (value & 0b11) == 0;
    }
}
