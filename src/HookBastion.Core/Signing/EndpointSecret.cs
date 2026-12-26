using System.Security.Cryptography;

namespace HookBastion.Core.Signing;

/// <summary>
/// Generates and decodes Standard Webhooks endpoint signing secrets (<c>whsec_…</c>).
/// </summary>
public static class EndpointSecret
{
    /// <summary>
    /// Prefix for all generated endpoint signing secrets.
    /// </summary>
    public const string Prefix = "whsec_";

    /// <summary>
    /// Required length of a decoded signing secret in bytes.
    /// </summary>
    public const int KeyLengthBytes = 32;

    /// <summary>
    /// Generates a new 32-byte random signing secret formatted as <c>whsec_&lt;base64&gt;</c>.
    /// </summary>
    public static string Generate()
    {
        Span<byte> key = stackalloc byte[KeyLengthBytes];
        RandomNumberGenerator.Fill(key);
        return Prefix + Convert.ToBase64String(key);
    }

    /// <summary>
    /// Decodes a <c>whsec_&lt;base64&gt;</c> signing secret into its raw 32-byte key.
    /// </summary>
    /// <exception cref="FormatException">
    /// Thrown when the secret is null, lacks the <c>whsec_</c> prefix, is not valid base64, or is not 32 bytes.
    /// </exception>
    public static byte[] Decode(string secret)
    {
        if (string.IsNullOrEmpty(secret) || !secret.StartsWith(Prefix, StringComparison.Ordinal))
        {
            throw new FormatException("Invalid endpoint secret prefix.");
        }

        byte[] decoded;
        try
        {
            decoded = Convert.FromBase64String(secret[Prefix.Length..]);
        }
        catch (FormatException)
        {
            throw new FormatException("Invalid endpoint secret encoding.");
        }

        if (decoded.Length != KeyLengthBytes)
        {
            throw new FormatException("Invalid endpoint secret length.");
        }

        return decoded;
    }
}
