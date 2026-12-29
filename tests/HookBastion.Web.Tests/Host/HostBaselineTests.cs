using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using HookBastion.Web.Observability;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Xunit;

namespace HookBastion.Web.Tests.Host;

[Trait("Category", "Integration")]
public sealed class HostBaselineTests : IClassFixture<WebApplicationFactory<Program>>, IDisposable
{
    private readonly WebApplicationFactory<Program> _factory;
    private readonly string _keysPath = Path.Combine(Path.GetTempPath(), $"hb-host-tests-{Guid.NewGuid():N}");

    public HostBaselineTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory;
    }

    public void Dispose()
    {
        if (Directory.Exists(_keysPath))
        {
            Directory.Delete(_keysPath, recursive: true);
        }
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

        Assert.Equal("https://hookbastion.dev/problems/not-found", root.GetProperty("type").GetString());
        Assert.True(root.TryGetProperty("traceId", out JsonElement traceId));
        Assert.False(string.IsNullOrWhiteSpace(traceId.GetString()));
    }

    [Fact]
    public async Task UnhandledException_Production_NoStackTrace()
    {
        using WebApplicationFactory<Program> factory = _factory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("DataProtection:KeysPath", _keysPath);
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
        Assert.Equal("https://hookbastion.dev/problems/internal", doc.RootElement.GetProperty("type").GetString());
        Assert.False(doc.RootElement.TryGetProperty("detail", out JsonElement detail) && detail.ValueKind != JsonValueKind.Null);
        Assert.True(doc.RootElement.TryGetProperty("traceId", out JsonElement traceId));
        Assert.False(string.IsNullOrWhiteSpace(traceId.GetString()));
    }

    [Fact]
    public async Task Problem_WithHookBastionType_PreservesType()
    {
        using WebApplicationFactory<Program> factory = _factory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
                services.AddSingleton<IStartupFilter, TestEndpointsStartupFilter>()));

        using HttpClient client = factory.CreateClient();
        HttpResponseMessage response = await client.GetAsync(
            "/test/ssrf-blocked",
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);

        string json = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using JsonDocument doc = JsonDocument.Parse(json);
        Assert.Equal("https://hookbastion.dev/problems/ssrf-blocked", doc.RootElement.GetProperty("type").GetString());
        Assert.True(doc.RootElement.TryGetProperty("traceId", out JsonElement traceId));
        Assert.False(string.IsNullOrWhiteSpace(traceId.GetString()));
    }

    [Fact]
    public async Task ErrorResponses_WithAcceptTextHtml_ReturnProblemJson()
    {
        using WebApplicationFactory<Program> factory = _factory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("DataProtection:KeysPath", _keysPath);
            builder.ConfigureServices(services =>
                services.AddSingleton<IStartupFilter, TestEndpointsStartupFilter>());
        });

        using HttpClient client = factory.CreateClient();

        using HttpRequestMessage notFoundRequest = new(HttpMethod.Get, "/does-not-exist");
        notFoundRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/html"));
        HttpResponseMessage notFoundResponse = await client.SendAsync(
            notFoundRequest,
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, notFoundResponse.StatusCode);
        Assert.Equal("application/problem+json", notFoundResponse.Content.Headers.ContentType?.MediaType);
        using (JsonDocument doc = JsonDocument.Parse(await notFoundResponse.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)))
        {
            Assert.Equal("https://hookbastion.dev/problems/not-found", doc.RootElement.GetProperty("type").GetString());
            Assert.True(doc.RootElement.TryGetProperty("traceId", out JsonElement traceId));
            Assert.False(string.IsNullOrWhiteSpace(traceId.GetString()));
        }

        using HttpRequestMessage boomRequest = new(HttpMethod.Get, "/test/boom");
        boomRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/html"));
        HttpResponseMessage boomResponse = await client.SendAsync(
            boomRequest,
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.InternalServerError, boomResponse.StatusCode);
        Assert.Equal("application/problem+json", boomResponse.Content.Headers.ContentType?.MediaType);
        using (JsonDocument doc = JsonDocument.Parse(await boomResponse.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)))
        {
            Assert.Equal("https://hookbastion.dev/problems/internal", doc.RootElement.GetProperty("type").GetString());
            Assert.True(doc.RootElement.TryGetProperty("traceId", out JsonElement traceId));
            Assert.False(string.IsNullOrWhiteSpace(traceId.GetString()));
        }
    }

    [Fact]
    public async Task BadHttpRequestException_KeepsOwnStatusCode()
    {
        using WebApplicationFactory<Program> factory = _factory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
                services.AddSingleton<IStartupFilter, TestEndpointsStartupFilter>()));

        using HttpClient client = factory.CreateClient();
        HttpResponseMessage response = await client.GetAsync(
            "/test/bad-request-413",
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);

        string json = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using JsonDocument doc = JsonDocument.Parse(json);
        Assert.Equal("https://hookbastion.dev/problems/payload-too-large", doc.RootElement.GetProperty("type").GetString());
    }

    [Fact]
    public async Task UnhandledException_UnderApi_HasNosniffAndNoStore()
    {
        using WebApplicationFactory<Program> factory = _factory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("DataProtection:KeysPath", _keysPath);
            builder.ConfigureServices(services =>
                services.AddSingleton<IStartupFilter, TestEndpointsStartupFilter>());
        });

        using HttpClient client = factory.CreateClient();
        HttpResponseMessage response = await client.GetAsync(
            "/api/test-boom",
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        AssertSecurityHeaders(response, expectNoStore: true);
    }

    [Fact]
    public void Host_ProductionWithoutKeysPath_ThrowsOnStart()
    {
        using WebApplicationFactory<Program> factory = _factory.WithWebHostBuilder(builder =>
            builder.UseEnvironment("Production"));

        Assert.Throws<InvalidOperationException>(() => factory.CreateClient());
    }

    [Fact]
    public void Container_ResolvesTimeProviderSystem()
    {
        TimeProvider resolved = _factory.Services.GetRequiredService<TimeProvider>();
        Assert.Same(TimeProvider.System, resolved);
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
        using HttpClient client = _factory.CreateClient();
        using ActivitySource httpSource = new("System.Net.Http");

        Assert.False(httpSource.HasListeners());
        Assert.True(Telemetry.ActivitySource.HasListeners());
    }

    [Fact]
    public void Telemetry_ReportsTheServiceName()
    {
        BaseProvider[] providers =
        [
            _factory.Services.GetRequiredService<TracerProvider>(),
            _factory.Services.GetRequiredService<MeterProvider>(),
        ];

        Assert.All(providers, provider => Assert.Contains(
            new KeyValuePair<string, object>("service.name", "HookBastion"),
            provider.GetResource().Attributes));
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
                app.Map("/api/test-boom", branch => branch.Run(_ =>
                    throw new InvalidOperationException("secret-api-boom-message")));
                app.Map("/test/bad-request-413", branch => branch.Run(_ =>
                    throw new BadHttpRequestException("Payload too large", StatusCodes.Status413PayloadTooLarge)));
                app.Map("/test/ssrf-blocked", branch => branch.Run(context =>
                    Results.Problem(
                        title: "SSRF blocked",
                        statusCode: StatusCodes.Status422UnprocessableEntity,
                        type: "https://hookbastion.dev/problems/ssrf-blocked")
                    .ExecuteAsync(context)));
                app.Map("/api/test-ping", branch => branch.Run(context =>
                {
                    context.Response.StatusCode = StatusCodes.Status200OK;
                    return Task.CompletedTask;
                }));
            };
        }
    }
}
