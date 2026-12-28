using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using HookBastion.Core.Delivery;
using HookBastion.Core.Keys;
using HookBastion.Data;
using HookBastion.Web.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HookBastion.Web.Tests.Api;

[Trait("Category", "Integration")]
public sealed class ContractCoverageTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly IPAddress PublicIp = IPAddress.Parse("93.184.216.34");
    private static readonly string[] OrderCreated = ["order.created"];

    public static IEnumerable<object[]> RouteErrorCases()
    {
        yield return ["POST /api/v1/endpoints", HttpStatusCode.BadRequest, "validation-failed"];
        yield return ["POST /api/v1/endpoints", HttpStatusCode.Unauthorized, "unauthenticated"];
        yield return ["POST /api/v1/endpoints", HttpStatusCode.Forbidden, "forbidden"];
        yield return ["POST /api/v1/endpoints", HttpStatusCode.Conflict, "limit-reached"];

        yield return ["GET /api/v1/endpoints", HttpStatusCode.Unauthorized, "unauthenticated"];
        yield return ["GET /api/v1/endpoints", HttpStatusCode.Forbidden, "forbidden"];

        yield return ["GET /api/v1/endpoints/{id}", HttpStatusCode.Unauthorized, "unauthenticated"];
        yield return ["GET /api/v1/endpoints/{id}", HttpStatusCode.Forbidden, "forbidden"];
        yield return ["GET /api/v1/endpoints/{id}", HttpStatusCode.NotFound, "not-found"];

        yield return ["PATCH /api/v1/endpoints/{id}", HttpStatusCode.BadRequest, "validation-failed"];
        yield return ["PATCH /api/v1/endpoints/{id}", HttpStatusCode.Unauthorized, "unauthenticated"];
        yield return ["PATCH /api/v1/endpoints/{id}", HttpStatusCode.Forbidden, "forbidden"];
        yield return ["PATCH /api/v1/endpoints/{id}", HttpStatusCode.NotFound, "not-found"];

        yield return ["DELETE /api/v1/endpoints/{id}", HttpStatusCode.Unauthorized, "unauthenticated"];
        yield return ["DELETE /api/v1/endpoints/{id}", HttpStatusCode.Forbidden, "forbidden"];
        yield return ["DELETE /api/v1/endpoints/{id}", HttpStatusCode.NotFound, "not-found"];

        yield return ["POST /api/v1/endpoints/{id}/test", HttpStatusCode.Unauthorized, "unauthenticated"];
        yield return ["POST /api/v1/endpoints/{id}/test", HttpStatusCode.Forbidden, "forbidden"];
        yield return ["POST /api/v1/endpoints/{id}/test", HttpStatusCode.NotFound, "not-found"];

        yield return ["POST /api/v1/messages", HttpStatusCode.BadRequest, "invalid-payload"];
        yield return ["POST /api/v1/messages", HttpStatusCode.Unauthorized, "unauthenticated"];
        yield return ["POST /api/v1/messages", HttpStatusCode.Forbidden, "forbidden"];
        yield return ["POST /api/v1/messages", HttpStatusCode.RequestEntityTooLarge, "payload-too-large"];
        yield return ["POST /api/v1/messages", HttpStatusCode.UnsupportedMediaType, "unsupported-media-type"];
        yield return ["POST /api/v1/messages", HttpStatusCode.UnprocessableEntity, "idempotency-key-reused"];
        yield return ["POST /api/v1/messages", HttpStatusCode.TooManyRequests, "rate-limited"];

        yield return ["GET /api/v1/messages/{id}", HttpStatusCode.Unauthorized, "unauthenticated"];
        yield return ["GET /api/v1/messages/{id}", HttpStatusCode.Forbidden, "forbidden"];
        yield return ["GET /api/v1/messages/{id}", HttpStatusCode.NotFound, "not-found"];

        yield return ["GET /api/v1/deliveries", HttpStatusCode.BadRequest, "validation-failed"];
        yield return ["GET /api/v1/deliveries", HttpStatusCode.Unauthorized, "unauthenticated"];
        yield return ["GET /api/v1/deliveries", HttpStatusCode.Forbidden, "forbidden"];

        yield return ["GET /api/v1/deliveries/{id}", HttpStatusCode.Unauthorized, "unauthenticated"];
        yield return ["GET /api/v1/deliveries/{id}", HttpStatusCode.Forbidden, "forbidden"];
        yield return ["GET /api/v1/deliveries/{id}", HttpStatusCode.NotFound, "not-found"];

        yield return ["POST /api/v1/deliveries/{id}/replay", HttpStatusCode.Unauthorized, "unauthenticated"];
        yield return ["POST /api/v1/deliveries/{id}/replay", HttpStatusCode.Forbidden, "forbidden"];
        yield return ["POST /api/v1/deliveries/{id}/replay", HttpStatusCode.NotFound, "not-found"];
        yield return ["POST /api/v1/deliveries/{id}/replay", HttpStatusCode.Conflict, "invalid-state"];
    }

    [Theory]
    [MemberData(nameof(RouteErrorCases))]
    public async Task RouteError_MatchesContract(string route, HttpStatusCode expectedStatus, string expectedCode)
    {
        await postgres.ResetAsync();
        Dictionary<string, string>? settings = expectedStatus == HttpStatusCode.TooManyRequests
            ? new Dictionary<string, string> { ["RateLimits:PublishPerMinute"] = "1" }
            : null;

        await using HookBastionFactory factory = new(postgres.ConnectionString, settings);
        factory.Dns.Map("hooks.example.com", PublicIp);

        HttpClient anon = factory.CreateClient();
        HttpClient admin = await factory.CreateClientAsync(KeyScope.Admin);
        HttpClient publisher = await factory.CreateClientAsync(KeyScope.Publish);
        Guid missingId = Guid.CreateVersion7();

        HttpResponseMessage resp = (route, expectedStatus) switch
        {
            ("POST /api/v1/endpoints", HttpStatusCode.BadRequest) =>
                await admin.PostAsJsonAsync("/api/v1/endpoints", new { url = "https://hooks.example.com/h", eventTypes = Array.Empty<string>() }, TestContext.Current.CancellationToken),
            ("POST /api/v1/endpoints", HttpStatusCode.Unauthorized) =>
                await anon.PostAsJsonAsync("/api/v1/endpoints", new { }, TestContext.Current.CancellationToken),
            ("POST /api/v1/endpoints", HttpStatusCode.Forbidden) =>
                await publisher.PostAsJsonAsync("/api/v1/endpoints", new { }, TestContext.Current.CancellationToken),
            ("POST /api/v1/endpoints", HttpStatusCode.Conflict) =>
                await TriggerEndpointLimitAsync(factory, admin),

            ("GET /api/v1/endpoints", HttpStatusCode.Unauthorized) =>
                await anon.GetAsync("/api/v1/endpoints", TestContext.Current.CancellationToken),
            ("GET /api/v1/endpoints", HttpStatusCode.Forbidden) =>
                await publisher.GetAsync("/api/v1/endpoints", TestContext.Current.CancellationToken),

            ("GET /api/v1/endpoints/{id}", HttpStatusCode.Unauthorized) =>
                await anon.GetAsync($"/api/v1/endpoints/{missingId}", TestContext.Current.CancellationToken),
            ("GET /api/v1/endpoints/{id}", HttpStatusCode.Forbidden) =>
                await publisher.GetAsync($"/api/v1/endpoints/{missingId}", TestContext.Current.CancellationToken),
            ("GET /api/v1/endpoints/{id}", HttpStatusCode.NotFound) =>
                await admin.GetAsync($"/api/v1/endpoints/{missingId}", TestContext.Current.CancellationToken),

            ("PATCH /api/v1/endpoints/{id}", HttpStatusCode.BadRequest) =>
                await TriggerEndpointPatchBadRequestAsync(admin),
            ("PATCH /api/v1/endpoints/{id}", HttpStatusCode.Unauthorized) =>
                await anon.PatchAsJsonAsync($"/api/v1/endpoints/{missingId}", new { }, TestContext.Current.CancellationToken),
            ("PATCH /api/v1/endpoints/{id}", HttpStatusCode.Forbidden) =>
                await publisher.PatchAsJsonAsync($"/api/v1/endpoints/{missingId}", new { }, TestContext.Current.CancellationToken),
            ("PATCH /api/v1/endpoints/{id}", HttpStatusCode.NotFound) =>
                await admin.PatchAsJsonAsync($"/api/v1/endpoints/{missingId}", new { enabled = false }, TestContext.Current.CancellationToken),

            ("DELETE /api/v1/endpoints/{id}", HttpStatusCode.Unauthorized) =>
                await anon.DeleteAsync($"/api/v1/endpoints/{missingId}", TestContext.Current.CancellationToken),
            ("DELETE /api/v1/endpoints/{id}", HttpStatusCode.Forbidden) =>
                await publisher.DeleteAsync($"/api/v1/endpoints/{missingId}", TestContext.Current.CancellationToken),
            ("DELETE /api/v1/endpoints/{id}", HttpStatusCode.NotFound) =>
                await admin.DeleteAsync($"/api/v1/endpoints/{missingId}", TestContext.Current.CancellationToken),

            ("POST /api/v1/endpoints/{id}/test", HttpStatusCode.Unauthorized) =>
                await anon.PostAsync($"/api/v1/endpoints/{missingId}/test", null, TestContext.Current.CancellationToken),
            ("POST /api/v1/endpoints/{id}/test", HttpStatusCode.Forbidden) =>
                await publisher.PostAsync($"/api/v1/endpoints/{missingId}/test", null, TestContext.Current.CancellationToken),
            ("POST /api/v1/endpoints/{id}/test", HttpStatusCode.NotFound) =>
                await admin.PostAsync($"/api/v1/endpoints/{missingId}/test", null, TestContext.Current.CancellationToken),

            ("POST /api/v1/messages", HttpStatusCode.BadRequest) =>
                await publisher.PostAsync("/api/v1/messages", new StringContent("{not-json", Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken),
            ("POST /api/v1/messages", HttpStatusCode.Unauthorized) =>
                await anon.PostAsJsonAsync("/api/v1/messages", new { }, TestContext.Current.CancellationToken),
            ("POST /api/v1/messages", HttpStatusCode.Forbidden) =>
                await admin.PostAsJsonAsync("/api/v1/messages", new { }, TestContext.Current.CancellationToken),
            ("POST /api/v1/messages", HttpStatusCode.RequestEntityTooLarge) =>
                await publisher.PostAsync("/api/v1/messages", new StringContent(new string('a', (256 * 1024) + 10), Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken),
            ("POST /api/v1/messages", HttpStatusCode.UnsupportedMediaType) =>
                await publisher.PostAsync("/api/v1/messages", new StringContent("{}", Encoding.UTF8, "text/plain"), TestContext.Current.CancellationToken),
            ("POST /api/v1/messages", HttpStatusCode.UnprocessableEntity) =>
                await TriggerIdempotencyConflictAsync(publisher),
            ("POST /api/v1/messages", HttpStatusCode.TooManyRequests) =>
                await TriggerPublishRateLimitAsync(publisher),

            ("GET /api/v1/messages/{id}", HttpStatusCode.Unauthorized) =>
                await anon.GetAsync($"/api/v1/messages/{missingId}", TestContext.Current.CancellationToken),
            ("GET /api/v1/messages/{id}", HttpStatusCode.Forbidden) =>
                await publisher.GetAsync($"/api/v1/messages/{missingId}", TestContext.Current.CancellationToken),
            ("GET /api/v1/messages/{id}", HttpStatusCode.NotFound) =>
                await admin.GetAsync($"/api/v1/messages/{missingId}", TestContext.Current.CancellationToken),

            ("GET /api/v1/deliveries", HttpStatusCode.BadRequest) =>
                await admin.GetAsync("/api/v1/deliveries?status=Bogus", TestContext.Current.CancellationToken),
            ("GET /api/v1/deliveries", HttpStatusCode.Unauthorized) =>
                await anon.GetAsync("/api/v1/deliveries", TestContext.Current.CancellationToken),
            ("GET /api/v1/deliveries", HttpStatusCode.Forbidden) =>
                await publisher.GetAsync("/api/v1/deliveries", TestContext.Current.CancellationToken),

            ("GET /api/v1/deliveries/{id}", HttpStatusCode.Unauthorized) =>
                await anon.GetAsync($"/api/v1/deliveries/{missingId}", TestContext.Current.CancellationToken),
            ("GET /api/v1/deliveries/{id}", HttpStatusCode.Forbidden) =>
                await publisher.GetAsync($"/api/v1/deliveries/{missingId}", TestContext.Current.CancellationToken),
            ("GET /api/v1/deliveries/{id}", HttpStatusCode.NotFound) =>
                await admin.GetAsync($"/api/v1/deliveries/{missingId}", TestContext.Current.CancellationToken),

            ("POST /api/v1/deliveries/{id}/replay", HttpStatusCode.Unauthorized) =>
                await anon.PostAsync($"/api/v1/deliveries/{missingId}/replay", null, TestContext.Current.CancellationToken),
            ("POST /api/v1/deliveries/{id}/replay", HttpStatusCode.Forbidden) =>
                await publisher.PostAsync($"/api/v1/deliveries/{missingId}/replay", null, TestContext.Current.CancellationToken),
            ("POST /api/v1/deliveries/{id}/replay", HttpStatusCode.NotFound) =>
                await admin.PostAsync($"/api/v1/deliveries/{missingId}/replay", null, TestContext.Current.CancellationToken),
            ("POST /api/v1/deliveries/{id}/replay", HttpStatusCode.Conflict) =>
                await TriggerReplayConflictAsync(admin, publisher),

            _ => throw new InvalidOperationException($"Unhandled case {route} {expectedStatus}"),
        };

        await resp.AssertProblemAsync(expectedStatus, expectedCode);
    }

    private static async Task<HttpResponseMessage> TriggerEndpointLimitAsync(HookBastionFactory factory, HttpClient admin)
    {
        await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
        {
            HookBastionDbContext db = scope.ServiceProvider.GetRequiredService<HookBastionDbContext>();
            DateTimeOffset now = factory.Time.GetUtcNow();
            for (int i = 0; i < 100; i++)
            {
                db.Endpoints.Add(new HookBastion.Data.Entities.Endpoint
                {
                    Id = Guid.CreateVersion7(),
                    Url = $"https://hooks.example.com/{i}",
                    EventTypes = OrderCreated,
                    SecretProtected = "test",
                    Enabled = true,
                    CreatedAt = now,
                    UpdatedAt = now,
                });
            }
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        return await admin.PostAsJsonAsync(
            "/api/v1/endpoints",
            new { url = "https://hooks.example.com/over", eventTypes = OrderCreated },
            TestContext.Current.CancellationToken);
    }

    private static async Task<HttpResponseMessage> TriggerEndpointPatchBadRequestAsync(HttpClient admin)
    {
        HttpResponseMessage createResp = await admin.PostAsJsonAsync(
            "/api/v1/endpoints",
            new { url = "https://hooks.example.com/h", eventTypes = OrderCreated },
            TestContext.Current.CancellationToken);
        string id = (string)(await createResp.ReadNodeAsync())["id"]!;
        return await admin.PatchAsJsonAsync(
            $"/api/v1/endpoints/{id}",
            new { eventTypes = Array.Empty<string>() },
            TestContext.Current.CancellationToken);
    }

    private static async Task<HttpResponseMessage> TriggerIdempotencyConflictAsync(HttpClient publisher)
    {
        using HttpRequestMessage first = new(HttpMethod.Post, "/api/v1/messages")
        {
            Content = JsonContent.Create(new { eventType = "order.created", payload = new { a = 1 } }),
        };
        first.Headers.Add("Idempotency-Key", "cov-key-1");
        _ = await publisher.SendAsync(first, TestContext.Current.CancellationToken);

        using HttpRequestMessage second = new(HttpMethod.Post, "/api/v1/messages")
        {
            Content = JsonContent.Create(new { eventType = "order.created", payload = new { a = 2 } }),
        };
        second.Headers.Add("Idempotency-Key", "cov-key-1");
        return await publisher.SendAsync(second, TestContext.Current.CancellationToken);
    }

    private static async Task<HttpResponseMessage> TriggerPublishRateLimitAsync(HttpClient publisher)
    {
        _ = await publisher.PostAsJsonAsync("/api/v1/messages", new { eventType = "order.created", payload = new { a = 1 } }, TestContext.Current.CancellationToken);
        return await publisher.PostAsJsonAsync("/api/v1/messages", new { eventType = "order.created", payload = new { a = 2 } }, TestContext.Current.CancellationToken);
    }

    private static async Task<HttpResponseMessage> TriggerReplayConflictAsync(HttpClient admin, HttpClient publisher)
    {
        _ = await admin.PostAsJsonAsync("/api/v1/endpoints", new { url = "https://hooks.example.com/h", eventTypes = OrderCreated }, TestContext.Current.CancellationToken);
        HttpResponseMessage pubResp = await publisher.PostAsJsonAsync("/api/v1/messages", new { eventType = "order.created", payload = new { a = 1 } }, TestContext.Current.CancellationToken);
        string deliveryId = (string)(await pubResp.ReadNodeAsync())["deliveries"]![0]!["id"]!;
        return await admin.PostAsync($"/api/v1/deliveries/{deliveryId}/replay", null, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task UnhandledException_Returns500ProblemWithoutDetails()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Throw("boom.example.com", new InvalidOperationException("sensitive-internal-failure-marker"));

        string adminKey = await TestKeys.CreateKeyAsync(factory, KeyScope.Admin);
        using HttpClient admin = factory.CreateClient();
        admin.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", adminKey);

        using HttpResponseMessage response = await admin.PostAsJsonAsync(
            "/api/v1/endpoints",
            new { url = "https://boom.example.com/hooks", eventTypes = OrderCreated },
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);

        string raw = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.DoesNotContain("sensitive-internal-failure-marker", raw, StringComparison.Ordinal);
        Assert.DoesNotContain("InvalidOperationException", raw, StringComparison.Ordinal);
        Assert.DoesNotContain("StackTrace", raw, StringComparison.OrdinalIgnoreCase);

        JsonNode? body = JsonNode.Parse(raw);
        Assert.Equal("https://hookbastion.dev/problems/internal", (string?)body?["type"]);
        Assert.False(string.IsNullOrWhiteSpace((string?)body?["traceId"]));
    }
}
