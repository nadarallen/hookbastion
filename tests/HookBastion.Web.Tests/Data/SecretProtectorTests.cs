using HookBastion.Web.Application;
using Microsoft.AspNetCore.DataProtection;
using Xunit;

namespace HookBastion.Web.Tests.Data;

public sealed class SecretProtectorTests
{
    [Fact]
    public void SecretProtector_RoundTrip()
    {
        SecretProtector protector = new(new EphemeralDataProtectionProvider());
        string plaintext = $"whsec_{Guid.NewGuid():N}";

        string protectedValue = protector.Protect(plaintext);
        string roundTripped = protector.Unprotect(protectedValue);

        Assert.Equal(plaintext, roundTripped);
    }

    [Fact]
    public void SecretProtector_StoredValueIsNotPlaintext()
    {
        SecretProtector protector = new(new EphemeralDataProtectionProvider());
        string plaintext = $"whsec_{Guid.NewGuid():N}";

        string protectedValue = protector.Protect(plaintext);

        Assert.NotEqual(plaintext, protectedValue);
        Assert.DoesNotContain(plaintext, protectedValue, StringComparison.Ordinal);
    }
}
