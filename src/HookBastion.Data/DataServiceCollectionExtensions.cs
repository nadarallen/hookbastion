using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace HookBastion.Data;

/// <summary>
/// Database registration shared by the web host and administrative commands.
/// </summary>
public static class DataServiceCollectionExtensions
{
    /// <summary>
    /// Name of the connection string (<c>ConnectionStrings__HookBastion</c>).
    /// </summary>
    public const string ConnectionStringName = "HookBastion";

    /// <summary>
    /// Registers <see cref="HookBastionDbContext"/>. The connection string is read when a context is first
    /// created, so the host can start and answer liveness checks without a database.
    /// </summary>
    public static IServiceCollection AddHookBastionData(this IServiceCollection services) =>
        services.AddDbContext<HookBastionDbContext>((provider, options) =>
            options.UseNpgsql(provider.GetRequiredService<IConfiguration>().GetConnectionString(ConnectionStringName)));
}
