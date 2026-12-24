using System.Net;
using System.Text.Json;
using HookBastion.Web.Observability;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HookBastion.Web.Tests.Host;

[Trait("Category", "Integration")]
public sealed class HostBaselineTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;

    public HostBaselineTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task Problem_HasTypeUriAndTraceId()
    {
        using HttpClient client = _factory.CreateClient();
        HttpResponseMessage response = await client.GetAsync(
            "/does-not-exist",
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);

        string json = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;

        Assert.Equal("https://hookbastion.dev/problems/404", root.GetProperty("type").GetString());
        Assert.True(root.TryGetProperty("traceId", out JsonElement traceId));
        Assert.False(string.IsNullOrWhiteSpace(traceId.GetString()));
    }

    [Fact]
    public async Task UnhandledException_Production_NoStackTrace()
    {
        using WebApplicationFactory<Program> factory = _factory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.ConfigureServices(services =>
                services.AddSingleton<IStartupFilter, TestEndpointsStartupFilter>());
        });

        using HttpClient client = factory.CreateClient();
        HttpResponseMessage response = await client.GetAsync(
            "/test/boom",
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);

        string body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.DoesNotContain("secret-boom-message", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("StackTrace", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("InvalidOperationException", body, StringComparison.OrdinalIgnoreCase);

        using JsonDocument doc = JsonDocument.Parse(body);
        Assert.Equal("https://hookbastion.dev/problems/500", doc.RootElement.GetProperty("type").GetString());
        Assert.True(doc.RootElement.TryGetProperty("traceId", out JsonElement traceId));
        Assert.False(string.IsNullOrWhiteSpace(traceId.GetString()));
    }

    [Fact]
    public async Task ApiResponse_HasNoStoreAndNosniff()
    {
        using WebApplicationFactory<Program> factory = _factory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
                services.AddSingleton<IStartupFilter, TestEndpointsStartupFilter>()));

        using HttpClient client = factory.CreateClient();

        HttpResponseMessage okResponse = await client.GetAsync(
            "/api/test-ping",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, okResponse.StatusCode);
        AssertSecurityHeaders(okResponse, expectNoStore: true);

        HttpResponseMessage notFoundResponse = await client.GetAsync(
            "/api/does-not-exist",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, notFoundResponse.StatusCode);
        AssertSecurityHeaders(notFoundResponse, expectNoStore: true);
    }

    [Fact]
    public void Telemetry_DoesNotListenToSystemNetHttp()
    {
        Assert.Contains(Telemetry.ServiceName, Telemetry.TracerSourceNames);
        Assert.DoesNotContain("System.Net.Http", Telemetry.TracerSourceNames);
    }

    [Fact]
    public async Task ServerHeader_IsAbsent()
    {
        using WebApplicationFactory<Program> factory = _factory.WithWebHostBuilder(builder =>
        {
            builder.UseKestrel();
            builder.UseUrls("http://127.0.0.1:0");
        });

        factory.UseKestrel(0);
        factory.StartServer();

        Uri baseAddress = factory.ClientOptions.BaseAddress;
        using HttpClient client = new() { BaseAddress = baseAddress };
        HttpResponseMessage response = await client.GetAsync(
            "/health/live",
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(response.Headers.Contains("Server"));
    }

    private static void AssertSecurityHeaders(HttpResponseMessage response, bool expectNoStore)
    {
        Assert.True(response.Headers.TryGetValues("X-Content-Type-Options", out IEnumerable<string>? nosniff));
        Assert.Contains("nosniff", nosniff);

        Assert.True(response.Headers.TryGetValues("Referrer-Policy", out IEnumerable<string>? referrer));
        Assert.Contains("no-referrer", referrer);

        if (expectNoStore)
        {
            Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        }
    }

    private sealed class TestEndpointsStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
        {
            return app =>
            {
                next(app);
                app.Map("/test/boom", branch => branch.Run(_ =>
                    throw new InvalidOperationException("secret-boom-message")));
                app.Map("/api/test-ping", branch => branch.Run(context =>
                {
                    context.Response.StatusCode = StatusCodes.Status200OK;
                    return Task.CompletedTask;
                }));
            };
        }
    }
}
