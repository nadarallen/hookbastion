using HookBastion.Web.Delivery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;

namespace HookBastion.Web.Tests.Infrastructure;

/// <summary>
/// Web host factory pointed at the test database, with a controllable clock and ephemeral Data Protection.
/// </summary>
public sealed class HookBastionFactory(
    string connectionString,
    IReadOnlyDictionary<string, string>? settings = null,
    bool useSystemTime = false,
    IDataProtectionProvider? dataProtectionProvider = null)
    : WebApplicationFactory<Program>
{
    /// <summary>Controllable clock injected into the host.</summary>
    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 1, 5, 9, 0, 0, TimeSpan.Zero));

    /// <summary>Fake DNS resolver injected into the host so tests never touch real DNS.</summary>
    public FakeDnsResolver Dns { get; } = new();

    /// <inheritdoc />
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("ConnectionStrings:HookBastion", connectionString);
        builder.UseSetting("RateLimits:PublishPerMinute", "100000");
        builder.UseSetting("RateLimits:AdminPerMinute", "100000");
        builder.UseSetting("RateLimits:AuthFailuresPerMinute", "100000");
        builder.UseSetting("Worker:Enabled", "false");

        foreach (var (key, value) in settings ?? new Dictionary<string, string>())
        {
            builder.UseSetting(key, value);
        }

        builder.ConfigureServices(services =>
        {
            if (!useSystemTime)
            {
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(Time));
            }
            services.Replace(ServiceDescriptor.Singleton<IDnsResolver>(Dns));
            if (dataProtectionProvider is not null)
            {
                services.Replace(ServiceDescriptor.Singleton(dataProtectionProvider));
            }
            else
            {
                services.AddDataProtection().UseEphemeralDataProtectionProvider();
            }
        });
    }
}
