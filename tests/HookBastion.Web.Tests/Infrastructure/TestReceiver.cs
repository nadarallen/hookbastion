using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HookBastion.Web.Tests.Infrastructure;

/// <summary>
/// Recorded HTTP request received by <see cref="TestReceiver"/>.
/// </summary>
public sealed record ReceivedRequest(
    string Method,
    string Path,
    string QueryString,
    IReadOnlyDictionary<string, string> Headers,
    byte[] Body);

/// <summary>
/// In-test Kestrel HTTP/HTTPS receiver bound to <c>127.0.0.1:0</c> for delivery tests.
/// </summary>
public sealed class TestReceiver : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly ConcurrentQueue<ReceivedRequest> _requests = new();
    private int _requestCount;

    private TestReceiver(WebApplication app, int port, bool useHttps)
    {
        _app = app;
        Port = port;
        BaseUrl = $"{(useHttps ? "https" : "http")}://127.0.0.1:{port}";
    }

    /// <summary>Gets the ephemeral TCP port Kestrel is listening on.</summary>
    public int Port { get; }

    /// <summary>Gets the base URL (<c>http(s)://127.0.0.1:&lt;port&gt;</c>).</summary>
    public string BaseUrl { get; }

    /// <summary>Gets the total number of requests received.</summary>
    public int RequestCount => Volatile.Read(ref _requestCount);

    /// <summary>Gets all recorded requests in arrival order.</summary>
    public IReadOnlyList<ReceivedRequest> Requests => [.. _requests];

    /// <summary>
    /// Starts a new <see cref="TestReceiver"/> on <c>127.0.0.1:0</c>.
    /// </summary>
    public static async Task<TestReceiver> StartAsync(
        Func<HttpContext, Task> handler,
        bool useHttps = false,
        CancellationToken ct = default)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();

        X509Certificate2? cert = useHttps ? CreateSelfSignedCert() : null;
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, 0, listenOptions =>
            {
                if (cert is not null)
                {
                    listenOptions.UseHttps(cert);
                }
            });
        });

        WebApplication app = builder.Build();
        TestReceiver? receiver = null;

        app.Run(async context =>
        {
            Interlocked.Increment(ref receiver!._requestCount);

            using MemoryStream ms = new();
            await context.Request.Body.CopyToAsync(ms, context.RequestAborted);

            Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase);
            foreach (var header in context.Request.Headers)
            {
                headers[header.Key] = header.Value.ToString();
            }

            receiver._requests.Enqueue(new ReceivedRequest(
                context.Request.Method,
                context.Request.Path.Value ?? string.Empty,
                context.Request.QueryString.Value ?? string.Empty,
                headers,
                ms.ToArray()));

            await handler(context);
        });

        await app.StartAsync(ct);

        IServerAddressesFeature addresses = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!;
        Uri boundUri = new(addresses.Addresses.Single());

        receiver = new TestReceiver(app, boundUri.Port, useHttps);
        return receiver;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    private static X509Certificate2 CreateSelfSignedCert()
    {
        using RSA rsa = RSA.Create(2048);
        CertificateRequest request = new(
            "CN=receiver.test",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);

        SubjectAlternativeNameBuilder san = new();
        san.AddDnsName("receiver.test");
        san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());

        return request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddDays(7));
    }
}
