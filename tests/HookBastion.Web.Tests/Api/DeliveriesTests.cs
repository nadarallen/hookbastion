using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using HookBastion.Core.Delivery;
using HookBastion.Core.Keys;
using HookBastion.Data;
using HookBastion.Data.Entities;
using HookBastion.Web.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using DeliveryEntity = HookBastion.Data.Entities.Delivery;

namespace HookBastion.Web.Tests.Api;

[Trait("Category", "Integration")]
public sealed class DeliveriesTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly IPAddress PublicIp = IPAddress.Parse("93.184.216.34");
    private static readonly string[] OrderCreated = ["order.created"];
    private static readonly string[] UserDeleted = ["user.deleted"];

    [Fact]
    public async Task Deliveries_FilterByStatus()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Map("hooks.example.com", PublicIp);

        HttpClient admin = await factory.CreateClientAsync(KeyScope.Admin);
        Guid epId = await CreateEndpointAsync(admin, "https://hooks.example.com/hook", OrderCreated);

        HttpClient publisher = await factory.CreateClientAsync(KeyScope.Publish);
        Guid d1 = await PublishSingleAsync(publisher, "order.created");
        Guid d2 = await PublishSingleAsync(publisher, "order.created");
        Guid d3 = await PublishSingleAsync(publisher, "order.created");

        await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
        {
            HookBastionDbContext db = scope.ServiceProvider.GetRequiredService<HookBastionDbContext>();
            await db.Deliveries.Where(d => d.Id == d2).ExecuteUpdateAsync(
                s => s.SetProperty(d => d.Status, DeliveryStatus.Succeeded),
                TestContext.Current.CancellationToken);
            await db.Deliveries.Where(d => d.Id == d3).ExecuteUpdateAsync(
                s => s.SetProperty(d => d.Status, DeliveryStatus.DeadLettered),
                TestContext.Current.CancellationToken);
        }

        HttpResponseMessage resp = await admin.GetAsync(
            $"/api/v1/deliveries?status=Pending&status=DeadLettered&endpointId={epId}",
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        JsonNode body = await resp.ReadNodeAsync();
        Assert.Equal(2, (int)body["totalCount"]!);
        JsonArray items = body["items"]!.AsArray();
        Assert.Equal(2, items.Count);
        Guid[] ids = items.Select(i => Guid.Parse((string)i!["id"]!)).ToArray();
        Assert.Contains(d1, ids);
        Assert.Contains(d3, ids);
        Assert.DoesNotContain(d2, ids);
    }

    [Fact]
    public async Task DeliveryDetail_AttemptsOldestFirst()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Map("hooks.example.com", PublicIp);

        HttpClient admin = await factory.CreateClientAsync(KeyScope.Admin);
        await CreateEndpointAsync(admin, "https://hooks.example.com/hook", OrderCreated);

        HttpClient publisher = await factory.CreateClientAsync(KeyScope.Publish);
        Guid deliveryId = await PublishSingleAsync(publisher, "order.created");

        await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
        {
            HookBastionDbContext db = scope.ServiceProvider.GetRequiredService<HookBastionDbContext>();
            DateTimeOffset t0 = factory.Time.GetUtcNow();
            db.DeliveryAttempts.AddRange(
                new DeliveryAttempt
                {
                    Id = Guid.CreateVersion7(),
                    DeliveryId = deliveryId,
                    AttemptNo = 2,
                    StartedAt = t0.AddSeconds(10),
                    DurationMs = 55,
                    Outcome = AttemptOutcome.HttpError,
                    HttpStatus = 502,
                    TargetHost = "hooks.example.com",
                    TargetPort = 443,
                    ResolvedIp = "93.184.216.34",
                    RedirectHops = 0,
                    Error = "bad gateway",
                },
                new DeliveryAttempt
                {
                    Id = Guid.CreateVersion7(),
                    DeliveryId = deliveryId,
                    AttemptNo = 1,
                    StartedAt = t0,
                    DurationMs = 120,
                    Outcome = AttemptOutcome.Timeout,
                    TargetHost = "hooks.example.com",
                    TargetPort = 443,
                    ResolvedIp = "93.184.216.34",
                    RedirectHops = 0,
                    Error = "timed out",
                });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        HttpResponseMessage resp = await admin.GetAsync($"/api/v1/deliveries/{deliveryId}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        JsonNode body = await resp.ReadNodeAsync();
        JsonArray attempts = body["attempts"]!.AsArray();
        Assert.Equal(2, attempts.Count);
        Assert.Equal(1, (int)attempts[0]!["attemptNo"]!);
        Assert.Equal(2, (int)attempts[1]!["attemptNo"]!);
    }

    [Fact]
    public async Task Replay_DeadLettered_202ResetsAttemptsKeepsHistory()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Map("hooks.example.com", PublicIp);

        HttpClient admin = await factory.CreateClientAsync(KeyScope.Admin);
        await CreateEndpointAsync(admin, "https://hooks.example.com/hook", OrderCreated);

        HttpClient publisher = await factory.CreateClientAsync(KeyScope.Publish);
        Guid deliveryId = await PublishSingleAsync(publisher, "order.created");

        await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
        {
            HookBastionDbContext db = scope.ServiceProvider.GetRequiredService<HookBastionDbContext>();
            DateTimeOffset t0 = factory.Time.GetUtcNow();
            await db.Deliveries.Where(d => d.Id == deliveryId).ExecuteUpdateAsync(
                s => s
                    .SetProperty(d => d.Status, DeliveryStatus.DeadLettered)
                    .SetProperty(d => d.AttemptCount, 8)
                    .SetProperty(d => d.LastError, "max attempts reached")
                    .SetProperty(d => d.CompletedAt, t0),
                TestContext.Current.CancellationToken);

            db.DeliveryAttempts.Add(new DeliveryAttempt
            {
                Id = Guid.CreateVersion7(),
                DeliveryId = deliveryId,
                AttemptNo = 1,
                StartedAt = t0,
                DurationMs = 40,
                Outcome = AttemptOutcome.HttpError,
                HttpStatus = 500,
                TargetHost = "hooks.example.com",
                TargetPort = 443,
                ResolvedIp = "93.184.216.34",
                RedirectHops = 0,
            });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        HttpResponseMessage resp = await admin.PostAsync($"/api/v1/deliveries/{deliveryId}/replay", null, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Accepted, resp.StatusCode);

        JsonNode body = await resp.ReadNodeAsync();
        Assert.Equal("Pending", (string)body["status"]!);
        Assert.Equal(0, (int)body["attemptCount"]!);
        Assert.Equal(1, (int)body["replayCount"]!);
        Assert.Null(body["completedAt"]);
        Assert.Null(body["lastError"]);

        await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
        {
            HookBastionDbContext db = scope.ServiceProvider.GetRequiredService<HookBastionDbContext>();
            int attemptRows = await db.DeliveryAttempts.CountAsync(a => a.DeliveryId == deliveryId, TestContext.Current.CancellationToken);
            Assert.Equal(1, attemptRows);
        }
    }

    [Fact]
    public async Task Replay_Succeeded_409()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Map("hooks.example.com", PublicIp);

        HttpClient admin = await factory.CreateClientAsync(KeyScope.Admin);
        await CreateEndpointAsync(admin, "https://hooks.example.com/hook", OrderCreated);

        HttpClient publisher = await factory.CreateClientAsync(KeyScope.Publish);
        Guid deliveryId = await PublishSingleAsync(publisher, "order.created");

        await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
        {
            HookBastionDbContext db = scope.ServiceProvider.GetRequiredService<HookBastionDbContext>();
            await db.Deliveries.Where(d => d.Id == deliveryId).ExecuteUpdateAsync(
                s => s.SetProperty(d => d.Status, DeliveryStatus.Succeeded),
                TestContext.Current.CancellationToken);
        }

        HttpResponseMessage resp = await admin.PostAsync($"/api/v1/deliveries/{deliveryId}/replay", null, TestContext.Current.CancellationToken);
        await resp.AssertProblemAsync(HttpStatusCode.Conflict, "invalid-state");
    }

    [Fact]
    public async Task Ping_CreatesDeliveryOnlyForThatEndpoint()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Map("hooks.example.com", PublicIp);

        HttpClient admin = await factory.CreateClientAsync(KeyScope.Admin);
        Guid targetEp = await CreateEndpointAsync(admin, "https://hooks.example.com/target", UserDeleted);
        Guid otherEp = await CreateEndpointAsync(admin, "https://hooks.example.com/other", OrderCreated);

        HttpResponseMessage resp = await admin.PostAsync($"/api/v1/endpoints/{targetEp}/test", null, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Accepted, resp.StatusCode);

        JsonNode body = await resp.ReadNodeAsync();
        Guid messageId = Guid.Parse((string)body["messageId"]!);
        JsonArray deliveries = body["deliveries"]!.AsArray();
        Assert.Single(deliveries);
        Assert.Equal(targetEp, Guid.Parse((string)deliveries[0]!["endpointId"]!));
        Assert.NotEqual(otherEp, targetEp);

        HttpResponseMessage msgResp = await admin.GetAsync($"/api/v1/messages/{messageId}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, msgResp.StatusCode);
        JsonNode msgBody = await msgResp.ReadNodeAsync();
        Assert.Equal("hookbastion.ping", (string)msgBody["eventType"]!);
    }

    [Fact]
    public async Task Message_DoesNotReturnBody()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Map("hooks.example.com", PublicIp);

        HttpClient admin = await factory.CreateClientAsync(KeyScope.Admin);
        await CreateEndpointAsync(admin, "https://hooks.example.com/hook", OrderCreated);

        HttpClient publisher = await factory.CreateClientAsync(KeyScope.Publish);
        HttpResponseMessage pubResp = await publisher.PostAsJsonAsync(
            "/api/v1/messages",
            new { eventType = "order.created", payload = new { secretNote = "do-not-expose" } },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Accepted, pubResp.StatusCode);
        Guid messageId = Guid.Parse((string)(await pubResp.ReadNodeAsync())["messageId"]!);

        HttpResponseMessage getResp = await admin.GetAsync($"/api/v1/messages/{messageId}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);

        string raw = await getResp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.DoesNotContain("do-not-expose", raw, StringComparison.Ordinal);

        JsonNode body = JsonNode.Parse(raw)!;
        Assert.Null(body["body"]);
        Assert.Null(body["payload"]);
        Assert.Equal("order.created", (string)body["eventType"]!);
    }

    [Fact]
    public async Task OpenApi_ListsAllV1Routes()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        HttpClient client = factory.CreateClient();

        HttpResponseMessage resp = await client.GetAsync("/openapi/v1.json", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        JsonNode doc = await resp.ReadNodeAsync();
        JsonObject paths = doc["paths"]!.AsObject();

        (string Path, string Method)[] expected =
        [
            ("/api/v1/endpoints", "post"),
            ("/api/v1/endpoints", "get"),
            ("/api/v1/endpoints/{id}", "get"),
            ("/api/v1/endpoints/{id}", "patch"),
            ("/api/v1/endpoints/{id}", "delete"),
            ("/api/v1/endpoints/{id}/test", "post"),
            ("/api/v1/messages", "post"),
            ("/api/v1/messages/{id}", "get"),
            ("/api/v1/deliveries", "get"),
            ("/api/v1/deliveries/{id}", "get"),
            ("/api/v1/deliveries/{id}/replay", "post"),
        ];

        foreach ((string path, string method) in expected)
        {
            Assert.True(paths.ContainsKey(path), $"OpenAPI document is missing path {path}");
            JsonObject pathItem = paths[path]!.AsObject();
            Assert.True(pathItem.ContainsKey(method), $"OpenAPI document is missing {method.ToUpperInvariant()} {path}");
        }

        Assert.False(paths.ContainsKey("/api/v1/endpoints/{id}/stats"));
        Assert.NotNull(doc["components"]?["securitySchemes"]?["Bearer"]);
    }

    [Fact]
    public async Task Deliveries_UnknownStatus_400ValidationFailed()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        HttpClient admin = await factory.CreateClientAsync(KeyScope.Admin);

        HttpResponseMessage resp = await admin.GetAsync("/api/v1/deliveries?status=Bogus", TestContext.Current.CancellationToken);
        await resp.AssertProblemAsync(HttpStatusCode.BadRequest, "validation-failed");
    }

    [Fact]
    public async Task Deliveries_InvalidEndpointId_400ValidationFailed()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        HttpClient admin = await factory.CreateClientAsync(KeyScope.Admin);

        HttpResponseMessage resp = await admin.GetAsync("/api/v1/deliveries?endpointId=not-a-guid", TestContext.Current.CancellationToken);
        await resp.AssertProblemAsync(HttpStatusCode.BadRequest, "validation-failed");
    }

    [Fact]
    public async Task Deliveries_NulCharInQuery_400ValidationFailed()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        HttpClient admin = await factory.CreateClientAsync(KeyScope.Admin);

        HttpResponseMessage resp = await admin.GetAsync("/api/v1/deliveries?status=Pending%00", TestContext.Current.CancellationToken);
        await resp.AssertProblemAsync(HttpStatusCode.BadRequest, "validation-failed");
    }

    [Fact]
    public async Task Deliveries_MaxIntPage_200Empty()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        HttpClient admin = await factory.CreateClientAsync(KeyScope.Admin);

        HttpResponseMessage resp = await admin.GetAsync("/api/v1/deliveries?page=2147483647", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        JsonNode body = await resp.ReadNodeAsync();
        Assert.Empty(body["items"]!.AsArray());
    }

    [Fact]
    public async Task Deliveries_RateLimited_429()
    {
        await postgres.ResetAsync();
        Dictionary<string, string> settings = new() { ["RateLimits:AdminPerMinute"] = "1" };
        await using HookBastionFactory factory = new(postgres.ConnectionString, settings);
        HttpClient admin = await factory.CreateClientAsync(KeyScope.Admin);

        HttpResponseMessage first = await admin.GetAsync("/api/v1/deliveries", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        HttpResponseMessage second = await admin.GetAsync("/api/v1/deliveries", TestContext.Current.CancellationToken);
        await second.AssertProblemAsync(HttpStatusCode.TooManyRequests, "rate-limited");
    }

    [Theory]
    [InlineData(2147483647, 1)]
    [InlineData(2147483647, 50)]
    [InlineData(2147483647, 200)]
    [InlineData(21474838, 200)]
    public async Task Deliveries_PageOverflow_200EmptyWithTotalCount(int page, int pageSize)
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Map("hooks.example.com", PublicIp);

        HttpClient admin = await factory.CreateClientAsync(KeyScope.Admin);
        _ = await CreateEndpointAsync(admin, "https://hooks.example.com/hook", OrderCreated);

        HttpClient publisher = await factory.CreateClientAsync(KeyScope.Publish);
        _ = await PublishSingleAsync(publisher, "order.created");

        HttpResponseMessage resp = await admin.GetAsync(
            $"/api/v1/deliveries?page={page}&pageSize={pageSize}",
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        JsonNode body = await resp.ReadNodeAsync();
        Assert.Empty(body["items"]!.AsArray());
        Assert.Equal(1, (int)body["totalCount"]!);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("Pending,InFlight")]
    [InlineData("pending")]
    [InlineData("%20Pending")]
    [InlineData("")]
    public async Task Deliveries_InvalidStatusQuery_400ValidationFailed(string rawStatus)
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        HttpClient admin = await factory.CreateClientAsync(KeyScope.Admin);

        HttpResponseMessage resp = await admin.GetAsync(
            $"/api/v1/deliveries?status={rawStatus}",
            TestContext.Current.CancellationToken);

        await resp.AssertProblemAsync(HttpStatusCode.BadRequest, "validation-failed");
    }

    [Fact]
    public async Task Replay_LockedEndpointDeletedConcurrently_409AndStillDeadLettered()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Map("hooks.example.com", PublicIp);
        CancellationToken ct = TestContext.Current.CancellationToken;

        HttpClient admin = await factory.CreateClientAsync(KeyScope.Admin);
        Guid epId = await CreateEndpointAsync(admin, "https://hooks.example.com/hook", OrderCreated);

        HttpClient publisher = await factory.CreateClientAsync(KeyScope.Publish);
        Guid deliveryId = await PublishSingleAsync(publisher, "order.created");

        await using (AsyncServiceScope setupScope = factory.Services.CreateAsyncScope())
        {
            HookBastionDbContext setupDb = setupScope.ServiceProvider.GetRequiredService<HookBastionDbContext>();
            await setupDb.Deliveries.Where(d => d.Id == deliveryId).ExecuteUpdateAsync(
                s => s.SetProperty(d => d.Status, DeliveryStatus.DeadLettered),
                ct);
        }

        Task<HttpResponseMessage> replayTask;
        await using (AsyncServiceScope lockScope = factory.Services.CreateAsyncScope())
        {
            HookBastionDbContext lockDb = lockScope.ServiceProvider.GetRequiredService<HookBastionDbContext>();
            await using var tx = await lockDb.Database.BeginTransactionAsync(ct);
            try
            {
                _ = await lockDb.Endpoints
                    .FromSql($"SELECT * FROM endpoints WHERE id = {epId} FOR UPDATE")
                    .FirstOrDefaultAsync(ct);
                await lockDb.Database.ExecuteSqlAsync(
                    $"UPDATE endpoints SET deleted_at = NOW() WHERE id = {epId}",
                    ct);

                replayTask = admin.PostAsync($"/api/v1/deliveries/{deliveryId}/replay", null, ct);

                Task finished = await Task.WhenAny(replayTask, Task.Delay(500, ct));
                Assert.NotSame(replayTask, finished);

                await tx.CommitAsync(ct);
            }
            finally
            {
                await tx.DisposeAsync();
            }
        }

        HttpResponseMessage replayResp = await replayTask;
        await replayResp.AssertProblemAsync(HttpStatusCode.Conflict, "invalid-state");

        await using (AsyncServiceScope verifyScope = factory.Services.CreateAsyncScope())
        {
            HookBastionDbContext verifyDb = verifyScope.ServiceProvider.GetRequiredService<HookBastionDbContext>();
            DeliveryEntity? delivery = await verifyDb.Deliveries.AsNoTracking().FirstOrDefaultAsync(d => d.Id == deliveryId, ct);
            Assert.NotNull(delivery);
            Assert.Equal(DeliveryStatus.DeadLettered, delivery.Status);
        }
    }

    [Fact]
    public async Task Ping_EndpointDeletedConcurrently_404AndNoPendingDelivery()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Map("hooks.example.com", PublicIp);
        CancellationToken ct = TestContext.Current.CancellationToken;
        HttpClient admin = await factory.CreateClientAsync(KeyScope.Admin);
        Guid epId = await CreateEndpointAsync(admin, "https://hooks.example.com/hook", OrderCreated);

        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        HookBastionDbContext db = scope.ServiceProvider.GetRequiredService<HookBastionDbContext>();
        Task<HttpResponseMessage> pingTask;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            await db.Database.ExecuteSqlAsync($"UPDATE endpoints SET deleted_at = NOW() WHERE id = {epId}", ct);
            pingTask = admin.PostAsync($"/api/v1/endpoints/{epId}/test", null, ct);
            Assert.NotSame(pingTask, await Task.WhenAny(pingTask, Task.Delay(500, ct)));
            await tx.CommitAsync(ct);
        }

        await (await pingTask).AssertProblemAsync(HttpStatusCode.NotFound, "not-found");
        Assert.False(await db.Deliveries.AnyAsync(ct));
        Assert.False(await db.Messages.AnyAsync(ct));
    }

    private static async Task<Guid> CreateEndpointAsync(HttpClient admin, string url, string[] eventTypes)
    {
        HttpResponseMessage resp = await admin.PostAsJsonAsync(
            "/api/v1/endpoints",
            new { url, eventTypes },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        JsonNode body = await resp.ReadNodeAsync();
        return Guid.Parse((string)body["id"]!);
    }

    private static async Task<Guid> PublishSingleAsync(HttpClient publisher, string eventType)
    {
        HttpResponseMessage resp = await publisher.PostAsJsonAsync(
            "/api/v1/messages",
            new { eventType, payload = new { ok = true } },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Accepted, resp.StatusCode);
        JsonNode body = await resp.ReadNodeAsync();
        return Guid.Parse((string)body["deliveries"]![0]!["id"]!);
    }
}
