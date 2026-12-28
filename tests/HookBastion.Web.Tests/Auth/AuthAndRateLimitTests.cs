using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using HookBastion.Core.Keys;
using HookBastion.Web.Api;
using HookBastion.Web.Application;
using HookBastion.Web.Auth;
using HookBastion.Web.Tests.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace HookBastion.Web.Tests.Auth;

[Trait("Category", "Integration")]
public sealed class AuthAndRateLimitTests : IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _postgres;

    public AuthAndRateLimitTests(PostgresFixture postgres)
    {
        _postgres = postgres;
    }

    [Fact]
    public async Task NoHeader_401()
    {
        await using HookBastionFactory factory = new(_postgres.ConnectionString);
        using WebApplicationFactory<Program> testFactory = WithTestRoutes(factory);
        using HttpClient client = testFactory.CreateClient();

        using HttpResponseMessage response = await client.PostAsync(
            "/api/v1/_test/publish",
            content: null,
            TestContext.Current.CancellationToken);

        await response.AssertProblemAsync(HttpStatusCode.Unauthorized, "unauthenticated");
    }

    [Fact]
    public async Task RevokedKey_401SameBody()
    {
        await using HookBastionFactory factory = new(_postgres.ConnectionString);
        using WebApplicationFactory<Program> testFactory = WithTestRoutes(factory);

        string fullKey = await factory.CreateKeyAsync(KeyScope.Publish);
        string keyId = fullKey.Split('_', 3)[1];
        await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
        {
            bool revoked = await scope.ServiceProvider.GetRequiredService<KeyService>()
                .RevokeAsync(keyId, TestContext.Current.CancellationToken);
            Assert.True(revoked);
        }

        using HttpClient noHeaderClient = testFactory.CreateClient();
        using HttpResponseMessage noHeaderResponse = await noHeaderClient.PostAsync(
            "/api/v1/_test/publish",
            content: null,
            TestContext.Current.CancellationToken);
        JsonNode noHeaderBody = await noHeaderResponse.AssertProblemAsync(HttpStatusCode.Unauthorized, "unauthenticated");

        using HttpClient revokedClient = testFactory.CreateClient();
        revokedClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fullKey);
        using HttpResponseMessage revokedResponse = await revokedClient.PostAsync(
            "/api/v1/_test/publish",
            content: null,
            TestContext.Current.CancellationToken);
        JsonNode revokedBody = await revokedResponse.AssertProblemAsync(HttpStatusCode.Unauthorized, "unauthenticated");

        Assert.Equal((string?)noHeaderBody["type"], (string?)revokedBody["type"]);
        Assert.Equal((int?)noHeaderBody["status"], (int?)revokedBody["status"]);
        Assert.Equal((string?)noHeaderBody["title"], (string?)revokedBody["title"]);
        Assert.Equal((string?)noHeaderBody["detail"], (string?)revokedBody["detail"]);
    }

    [Fact]
    public async Task PublishKeyOnAdminRoute_403()
    {
        await using HookBastionFactory factory = new(_postgres.ConnectionString);
        using WebApplicationFactory<Program> testFactory = WithTestRoutes(factory);

        string key = await factory.CreateKeyAsync(KeyScope.Publish);
        using HttpClient client = testFactory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);

        using HttpResponseMessage response = await client.GetAsync(
            "/api/v1/_test/admin",
            TestContext.Current.CancellationToken);

        await response.AssertProblemAsync(HttpStatusCode.Forbidden, "forbidden");
    }

    [Fact]
    public async Task Publish_601stInWindow_429WithRetryAfter()
    {
        Dictionary<string, string> settings = new()
        {
            ["RateLimits:PublishPerMinute"] = "3",
        };
        await using HookBastionFactory factory = new(_postgres.ConnectionString, settings);
        using WebApplicationFactory<Program> testFactory = WithTestRoutes(factory);

        string key = await factory.CreateKeyAsync(KeyScope.Publish);
        using HttpClient client = testFactory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);

        for (int i = 0; i < 3; i++)
        {
            using HttpResponseMessage ok = await client.PostAsync(
                "/api/v1/_test/publish",
                content: null,
                TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }

        using HttpResponseMessage limited = await client.PostAsync(
            "/api/v1/_test/publish",
            content: null,
            TestContext.Current.CancellationToken);

        await limited.AssertProblemAsync(HttpStatusCode.TooManyRequests, "rate-limited");
        Assert.True(limited.Headers.TryGetValues("Retry-After", out IEnumerable<string>? values));
        Assert.True(int.TryParse(values.Single(), out int retryAfter) && retryAfter >= 1);
    }

    [Fact]
    public async Task Logs_NeverContainBearerSecret()
    {
        CapturingLoggerProvider loggerProvider = new();
        await using HookBastionFactory factory = new(_postgres.ConnectionString);
        using WebApplicationFactory<Program> testFactory = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureLogging(logging =>
            {
                logging.SetMinimumLevel(LogLevel.Trace);
                logging.AddProvider(loggerProvider);
            });
            builder.ConfigureServices(services =>
                services.AddSingleton<IStartupFilter, TestRoutesStartupFilter>());
        });

        string validKey = await factory.CreateKeyAsync(KeyScope.Publish);
        string validSecret = validKey.Split('_', 3)[2];

        string wrongKey = ApiKeyFormat.Generate().FullKey;
        string wrongSecret = wrongKey.Split('_', 3)[2];

        string malformedSecret = "not-a-valid-secret-token";

        using HttpClient client = testFactory.CreateClient();

        using (HttpRequestMessage req = new(HttpMethod.Post, "/api/v1/_test/publish"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", validKey);
            using HttpResponseMessage res = await client.SendAsync(req, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        }

        using (HttpRequestMessage req = new(HttpMethod.Post, "/api/v1/_test/publish"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", wrongKey);
            using HttpResponseMessage res = await client.SendAsync(req, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        }

        using (HttpRequestMessage req = new(HttpMethod.Post, "/api/v1/_test/publish"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", malformedSecret);
            using HttpResponseMessage res = await client.SendAsync(req, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        }

        string allLogs = string.Join('\n', loggerProvider.Messages);
        Assert.DoesNotContain(validSecret, allLogs, StringComparison.Ordinal);
        Assert.DoesNotContain(wrongSecret, allLogs, StringComparison.Ordinal);
        Assert.DoesNotContain(malformedSecret, allLogs, StringComparison.Ordinal);
    }

    private static WebApplicationFactory<Program> WithTestRoutes(HookBastionFactory factory) =>
        factory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
                services.AddSingleton<IStartupFilter, TestRoutesStartupFilter>()));

    private sealed class TestRoutesStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            next(app);
            app.UseRouting();
            app.UseMiddleware<AuthFailureLimiter>();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseRateLimiter();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapPost("/api/v1/_test/publish", () => Results.Ok())
                    .RequireAuthorization(ScopePolicies.Publish)
                    .RequireRateLimiting(RateLimiting.Publish);

                endpoints.MapGet("/api/v1/_test/admin", () => Results.Ok())
                    .RequireAuthorization(ScopePolicies.Admin)
                    .RequireRateLimiting(RateLimiting.Admin);
            });
        };
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(Messages);

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(ConcurrentQueue<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                messages.Enqueue(formatter(state, exception));
            }
        }
    }
}
