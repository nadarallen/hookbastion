using System.Net;

namespace HookBastion.Web.Delivery;

/// <summary>
/// Registers the hardened outgoing HTTP client used for webhook deliveries.
/// </summary>
public static class DeliveryServiceCollectionExtensions
{
    /// <summary>
    /// Configures the named <see cref="DeliveryClient.HttpClientName"/> client with SSRF-safe handler settings.
    /// </summary>
    public static IServiceCollection AddDeliveryHttpClient(this IServiceCollection services)
    {
        services.AddHttpClient(DeliveryClient.HttpClientName, client =>
        {
            client.Timeout = Timeout.InfiniteTimeSpan;
        })
        .ConfigurePrimaryHttpMessageHandler(sp => new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            MaxResponseHeadersLength = 16,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ActivityHeadersPropagator = null,
            ConnectCallback = sp.GetRequiredService<PinnedConnectionFactory>().ConnectAsync,
        })
        .RemoveAllLoggers();

        return services;
    }
}
