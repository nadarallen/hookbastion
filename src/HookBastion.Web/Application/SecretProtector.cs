using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;

namespace HookBastion.Web.Application;

/// <summary>
/// Encrypts and decrypts webhook endpoint signing secrets using ASP.NET Core Data Protection.
/// </summary>
public sealed class SecretProtector(IDataProtectionProvider provider)
{
    private readonly IDataProtector _protector = provider.CreateProtector("HookBastion.EndpointSecret.v1");

    /// <summary>
    /// Encrypts a plaintext signing secret for database storage.
    /// </summary>
    public string Protect(string plaintextSecret)
    {
        ArgumentException.ThrowIfNullOrEmpty(plaintextSecret);
        return _protector.Protect(plaintextSecret);
    }

    /// <summary>
    /// Decrypts a stored signing secret.
    /// </summary>
    public string Unprotect(string protectedSecret)
    {
        ArgumentException.ThrowIfNullOrEmpty(protectedSecret);

        try
        {
            return _protector.Unprotect(protectedSecret);
        }
        catch (CryptographicException ex)
        {
            throw new InvalidOperationException("Failed to decrypt endpoint signing secret.", ex);
        }
    }
}
