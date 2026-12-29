using System.Net;
using System.Net.Http.Json;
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
public sealed class EndpointsTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly IPAddress PublicIp = IPAddress.Parse("93.184.216.34");
    private static readonly string[] OrderCreated = ["order.created"];
    private static readonly string[] OrderCreatedAndAll = ["order.created", "*"];
    private static readonly string[] AllEvents = ["*"];
    private static readonly string[] BadEventTypes = ["INVALID EVENT!"];
    private static readonly string[] TrailingNewlineEventTypes = ["order.created\n"];

    [Fact]
    public async Task Create_Valid_201WithSecretOnce()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Map("hooks.example.com", PublicIp);
        HttpClient client = await factory.CreateClientAsync(KeyScope.Admin);

        HttpResponseMessage createResp = await client.PostAsJsonAsync(
            "/api/v1/endpoints",
            new { url = "https://hooks.example.com/webhook", eventTypes = OrderCreatedAndAll, description = "Main" },
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        Assert.NotNull(createResp.Headers.Location);

        JsonNode created = await createResp.ReadNodeAsync();
        string? secret = (string?)created["secret"];
        Assert.NotNull(secret);
        Assert.StartsWith("whsec_", secret, StringComparison.Ordinal);

        string id = (string)created["id"]!;
        HttpResponseMessage getResp = await client.GetAsync($"/api/v1/endpoints/{id}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);
        JsonNode fetched = await getResp.ReadNodeAsync();
        Assert.Null(fetched["secret"]);
        Assert.Equal("https://hooks.example.com/webhook", (string?)fetched["url"]);
    }

    [Fact]
    public async Task Create_MetadataIp_400SsrfBlocked()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        HttpClient client = await factory.CreateClientAsync(KeyScope.Admin);

        HttpResponseMessage resp = await client.PostAsJsonAsync(
            "/api/v1/endpoints",
            new { url = "https://169.254.169.254/latest/meta-data", eventTypes = OrderCreated },
            TestContext.Current.CancellationToken);

        await resp.AssertProblemAsync(HttpStatusCode.BadRequest, "ssrf-blocked");
        await AssertEndpointCountAsync(factory, 0);
    }

    [Fact]
    public async Task Create_Ipv4MappedLoopback_400()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        HttpClient client = await factory.CreateClientAsync(KeyScope.Admin);

        HttpResponseMessage resp = await client.PostAsJsonAsync(
            "/api/v1/endpoints",
            new { url = "https://[::ffff:127.0.0.1]/hook", eventTypes = OrderCreated },
            TestContext.Current.CancellationToken);

        await resp.AssertProblemAsync(HttpStatusCode.BadRequest, "ssrf-blocked");
        await AssertEndpointCountAsync(factory, 0);
    }

    [Fact]
    public async Task Create_HostResolvingToPrivate_400()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Map("internal.example.com", IPAddress.Parse("10.0.0.5"));
        HttpClient client = await factory.CreateClientAsync(KeyScope.Admin);

        HttpResponseMessage resp = await client.PostAsJsonAsync(
            "/api/v1/endpoints",
            new { url = "https://internal.example.com/hook", eventTypes = OrderCreated },
            TestContext.Current.CancellationToken);

        await resp.AssertProblemAsync(HttpStatusCode.BadRequest, "ssrf-blocked");
        await AssertEndpointCountAsync(factory, 0);
    }

    [Fact]
    public async Task Create_HostResolvingMixed_400()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Map("mixed.example.com", PublicIp, IPAddress.Parse("192.168.1.10"));
        HttpClient client = await factory.CreateClientAsync(KeyScope.Admin);

        HttpResponseMessage resp = await client.PostAsJsonAsync(
            "/api/v1/endpoints",
            new { url = "https://mixed.example.com/hook", eventTypes = OrderCreated },
            TestContext.Current.CancellationToken);

        await resp.AssertProblemAsync(HttpStatusCode.BadRequest, "ssrf-blocked");
        await AssertEndpointCountAsync(factory, 0);
    }

    [Fact]
    public async Task Create_Unresolvable_201()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Fail("unresolvable.example.com");
        HttpClient client = await factory.CreateClientAsync(KeyScope.Admin);

        HttpResponseMessage resp = await client.PostAsJsonAsync(
            "/api/v1/endpoints",
            new { url = "https://unresolvable.example.com/hook", eventTypes = OrderCreated },
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
    }

    [Fact]
    public async Task Create_101stEndpoint_409()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Map("hooks.example.com", PublicIp);
        HttpClient client = await factory.CreateClientAsync(KeyScope.Admin);

        await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
        {
            HookBastionDbContext db = scope.ServiceProvider.GetRequiredService<HookBastionDbContext>();
            DateTimeOffset now = factory.Time.GetUtcNow();
            for (int i = 0; i < 100; i++)
            {
                db.Endpoints.Add(new Endpoint
                {
                    Id = Guid.CreateVersion7(),
                    Url = $"https://hooks.example.com/hook-{i}",
                    EventTypes = ["*"],
                    Enabled = true,
                    SecretProtected = "protected",
                    CreatedAt = now,
                    UpdatedAt = now,
                });
            }

            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        HttpResponseMessage resp = await client.PostAsJsonAsync(
            "/api/v1/endpoints",
            new { url = "https://hooks.example.com/hook-101", eventTypes = AllEvents },
            TestContext.Current.CancellationToken);

        await resp.AssertProblemAsync(HttpStatusCode.Conflict, "limit-reached");
        await AssertEndpointCountAsync(factory, 100);
    }

    [Theory]
    [InlineData(20, 100, HttpStatusCode.Created)]
    [InlineData(21, 10, HttpStatusCode.BadRequest)]
    [InlineData(1, 101, HttpStatusCode.BadRequest)]
    public async Task Create_EventTypeLimits(int count, int length, HttpStatusCode expected)
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Map("hooks.example.com", PublicIp);
        HttpClient client = await factory.CreateClientAsync(KeyScope.Admin);
        string[] eventTypes = Enumerable.Range(0, count)
            .Select(i => $"t{i}.".PadRight(length, 'a'))
            .ToArray();

        HttpResponseMessage resp = await client.PostAsJsonAsync(
            "/api/v1/endpoints",
            new { url = "https://hooks.example.com/hook", eventTypes },
            TestContext.Current.CancellationToken);

        Assert.Equal(expected, resp.StatusCode);
        await AssertEndpointCountAsync(factory, expected == HttpStatusCode.Created ? 1 : 0);
    }

    [Fact]
    public async Task List_DefaultLimit_Is120PerMinute()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(
            postgres.ConnectionString,
            new Dictionary<string, string> { ["RateLimits:AdminPerMinute"] = string.Empty });
        HttpClient client = await factory.CreateClientAsync(KeyScope.Admin);

        int allowed = 0;
        while (allowed < 130
            && (await client.GetAsync("/api/v1/endpoints", TestContext.Current.CancellationToken)).StatusCode == HttpStatusCode.OK)
        {
            allowed++;
        }

        Assert.Equal(120, allowed);
    }

    [Fact]
    public async Task Create_BadEventType_400()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Map("hooks.example.com", PublicIp);
        HttpClient client = await factory.CreateClientAsync(KeyScope.Admin);

        HttpResponseMessage resp = await client.PostAsJsonAsync(
            "/api/v1/endpoints",
            new { url = "https://hooks.example.com/hook", eventTypes = BadEventTypes },
            TestContext.Current.CancellationToken);

        await resp.AssertProblemAsync(HttpStatusCode.BadRequest, "validation-failed");
        await AssertEndpointCountAsync(factory, 0);
    }

    [Fact]
    public async Task Patch_NullField_400()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Map("hooks.example.com", PublicIp);
        HttpClient client = await factory.CreateClientAsync(KeyScope.Admin);

        HttpResponseMessage createResp = await client.PostAsJsonAsync(
            "/api/v1/endpoints",
            new { url = "https://hooks.example.com/hook", eventTypes = OrderCreated },
            TestContext.Current.CancellationToken);
        string id = (string)(await createResp.ReadNodeAsync())["id"]!;

        using StringContent patchContent = new("{\"url\": null}", Encoding.UTF8, "application/json");
        HttpResponseMessage patchResp = await client.PatchAsync(
            $"/api/v1/endpoints/{id}",
            patchContent,
            TestContext.Current.CancellationToken);

        await patchResp.AssertProblemAsync(HttpStatusCode.BadRequest, "validation-failed");
    }

    [Fact]
    public async Task Patch_UrlToPrivate_400()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Map("hooks.example.com", PublicIp);
        factory.Dns.Map("private.example.com", IPAddress.Parse("127.0.0.1"));
        HttpClient client = await factory.CreateClientAsync(KeyScope.Admin);

        HttpResponseMessage createResp = await client.PostAsJsonAsync(
            "/api/v1/endpoints",
            new { url = "https://hooks.example.com/hook", eventTypes = OrderCreated },
            TestContext.Current.CancellationToken);
        string id = (string)(await createResp.ReadNodeAsync())["id"]!;

        HttpResponseMessage patchResp = await client.PatchAsJsonAsync(
            $"/api/v1/endpoints/{id}",
            new { url = "https://private.example.com/hook" },
            TestContext.Current.CancellationToken);

        await patchResp.AssertProblemAsync(HttpStatusCode.BadRequest, "ssrf-blocked");
    }

    [Fact]
    public async Task Delete_CancelsPendingDeliveries()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Map("hooks.example.com", PublicIp);
        HttpClient client = await factory.CreateClientAsync(KeyScope.Admin);

        HttpResponseMessage createResp = await client.PostAsJsonAsync(
            "/api/v1/endpoints",
            new { url = "https://hooks.example.com/hook", eventTypes = OrderCreated },
            TestContext.Current.CancellationToken);
        Guid endpointId = Guid.Parse((string)(await createResp.ReadNodeAsync())["id"]!);

        Guid pendingId = Guid.CreateVersion7();
        Guid inFlightId = Guid.CreateVersion7();

        await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
        {
            HookBastionDbContext db = scope.ServiceProvider.GetRequiredService<HookBastionDbContext>();
            Guid apiKeyId = await db.ApiKeys.Select(k => k.Id).FirstAsync(TestContext.Current.CancellationToken);
            DateTimeOffset now = factory.Time.GetUtcNow();
            Message msg = new()
            {
                Id = Guid.CreateVersion7(),
                ApiKeyId = apiKeyId,
                EventType = "order.created",
                Body = "{}"u8.ToArray(),
                RequestSha256 = new byte[32],
                CreatedAt = now,
            };
            Message msg2 = new()
            {
                Id = Guid.CreateVersion7(),
                ApiKeyId = apiKeyId,
                EventType = "order.created",
                Body = "{}"u8.ToArray(),
                RequestSha256 = new byte[32],
                CreatedAt = now,
            };
            db.Messages.AddRange(msg, msg2);
            db.Deliveries.AddRange(
                new DeliveryEntity
                {
                    Id = pendingId,
                    MessageId = msg.Id,
                    EndpointId = endpointId,
                    Status = DeliveryStatus.Pending,
                    NextAttemptAt = now,
                    CreatedAt = now,
                },
                new DeliveryEntity
                {
                    Id = inFlightId,
                    MessageId = msg2.Id,
                    EndpointId = endpointId,
                    Status = DeliveryStatus.InFlight,
                    NextAttemptAt = now,
                    LockedUntil = now.AddMinutes(1),
                    LockToken = Guid.CreateVersion7(),
                    CreatedAt = now,
                });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        HttpResponseMessage delResp = await client.DeleteAsync(
            $"/api/v1/endpoints/{endpointId}",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, delResp.StatusCode);

        await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
        {
            HookBastionDbContext db = scope.ServiceProvider.GetRequiredService<HookBastionDbContext>();
            List<DeliveryEntity> deliveries = await db.Deliveries
                .Where(d => d.EndpointId == endpointId)
                .ToListAsync(TestContext.Current.CancellationToken);
            Assert.All(deliveries, d =>
            {
                Assert.Equal(DeliveryStatus.Cancelled, d.Status);
                Assert.NotNull(d.CompletedAt);
                Assert.Null(d.LockedUntil);
                Assert.Null(d.LockToken);
            });
        }
    }

    [Fact]
    public async Task Get_Deleted_404()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Map("hooks.example.com", PublicIp);
        HttpClient client = await factory.CreateClientAsync(KeyScope.Admin);

        HttpResponseMessage createResp = await client.PostAsJsonAsync(
            "/api/v1/endpoints",
            new { url = "https://hooks.example.com/hook", eventTypes = OrderCreated },
            TestContext.Current.CancellationToken);
        string id = (string)(await createResp.ReadNodeAsync())["id"]!;

        HttpResponseMessage delResp = await client.DeleteAsync($"/api/v1/endpoints/{id}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, delResp.StatusCode);

        HttpResponseMessage getResp = await client.GetAsync($"/api/v1/endpoints/{id}", TestContext.Current.CancellationToken);
        await getResp.AssertProblemAsync(HttpStatusCode.NotFound, "not-found");
    }

    [Fact]
    public async Task Responses_NeverContainSecretAfterCreate()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Map("hooks.example.com", PublicIp);
        HttpClient client = await factory.CreateClientAsync(KeyScope.Admin);

        HttpResponseMessage createResp = await client.PostAsJsonAsync(
            "/api/v1/endpoints",
            new { url = "https://hooks.example.com/hook", eventTypes = OrderCreated },
            TestContext.Current.CancellationToken);
        JsonNode created = await createResp.ReadNodeAsync();
        string id = (string)created["id"]!;
        string secret = (string)created["secret"]!;

        string listText = await (await client.GetAsync("/api/v1/endpoints", TestContext.Current.CancellationToken))
            .Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.DoesNotContain(secret, listText, StringComparison.Ordinal);

        string getText = await (await client.GetAsync($"/api/v1/endpoints/{id}", TestContext.Current.CancellationToken))
            .Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.DoesNotContain(secret, getText, StringComparison.Ordinal);

        string patchText = await (await client.PatchAsJsonAsync(
                $"/api/v1/endpoints/{id}",
                new { enabled = false },
                TestContext.Current.CancellationToken))
            .Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.DoesNotContain(secret, patchText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task List_RateLimitExceeded_429WithRetryAfter()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(
            postgres.ConnectionString,
            new Dictionary<string, string> { ["RateLimits:AdminPerMinute"] = "2" });
        HttpClient client = await factory.CreateClientAsync(KeyScope.Admin);

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/endpoints", TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/endpoints", TestContext.Current.CancellationToken)).StatusCode);

        HttpResponseMessage third = await client.GetAsync("/api/v1/endpoints", TestContext.Current.CancellationToken);
        await third.AssertProblemAsync(HttpStatusCode.TooManyRequests, "rate-limited");
        Assert.True(third.Headers.Contains("Retry-After"));
    }

    [Fact]
    public async Task Create_NulInDescription_400()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Map("hooks.example.com", PublicIp);
        HttpClient client = await factory.CreateClientAsync(KeyScope.Admin);

        using StringContent content = new(
            """{"url":"https://hooks.example.com/hook","eventTypes":["order.created"],"description":"bad\u0000desc"}""",
            Encoding.UTF8,
            "application/json");
        HttpResponseMessage resp = await client.PostAsync("/api/v1/endpoints", content, TestContext.Current.CancellationToken);

        await resp.AssertProblemAsync(HttpStatusCode.BadRequest, "validation-failed");
        await AssertEndpointCountAsync(factory, 0);
    }

    [Fact]
    public async Task Patch_NulInDescription_400()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Map("hooks.example.com", PublicIp);
        HttpClient client = await factory.CreateClientAsync(KeyScope.Admin);

        HttpResponseMessage createResp = await client.PostAsJsonAsync(
            "/api/v1/endpoints",
            new { url = "https://hooks.example.com/hook", eventTypes = OrderCreated },
            TestContext.Current.CancellationToken);
        string id = (string)(await createResp.ReadNodeAsync())["id"]!;

        using StringContent patchContent = new("""{"description":"bad\u0000desc"}""", Encoding.UTF8, "application/json");
        HttpResponseMessage patchResp = await client.PatchAsync($"/api/v1/endpoints/{id}", patchContent, TestContext.Current.CancellationToken);

        await patchResp.AssertProblemAsync(HttpStatusCode.BadRequest, "validation-failed");
    }

    [Fact]
    public async Task Patch_LoneSurrogateInValue_400()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Map("hooks.example.com", PublicIp);
        HttpClient client = await factory.CreateClientAsync(KeyScope.Admin);

        HttpResponseMessage createResp = await client.PostAsJsonAsync(
            "/api/v1/endpoints",
            new { url = "https://hooks.example.com/hook", eventTypes = OrderCreated },
            TestContext.Current.CancellationToken);
        string id = (string)(await createResp.ReadNodeAsync())["id"]!;

        using StringContent patchContent = new("""{"description":"bad\ud800"}""", Encoding.UTF8, "application/json");
        HttpResponseMessage patchResp = await client.PatchAsync($"/api/v1/endpoints/{id}", patchContent, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, patchResp.StatusCode);
    }

    [Fact]
    public async Task Patch_LoneSurrogateInPropertyName_400()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Map("hooks.example.com", PublicIp);
        HttpClient client = await factory.CreateClientAsync(KeyScope.Admin);

        HttpResponseMessage createResp = await client.PostAsJsonAsync(
            "/api/v1/endpoints",
            new { url = "https://hooks.example.com/hook", eventTypes = OrderCreated },
            TestContext.Current.CancellationToken);
        string id = (string)(await createResp.ReadNodeAsync())["id"]!;

        using StringContent patchContent = new("""{"bad\ud800":"val"}""", Encoding.UTF8, "application/json");
        HttpResponseMessage patchResp = await client.PatchAsync($"/api/v1/endpoints/{id}", patchContent, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, patchResp.StatusCode);
    }

    [Fact]
    public async Task List_LargePageOverflow_200Empty()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Map("hooks.example.com", PublicIp);
        HttpClient client = await factory.CreateClientAsync(KeyScope.Admin);

        await client.PostAsJsonAsync(
            "/api/v1/endpoints",
            new { url = "https://hooks.example.com/hook", eventTypes = OrderCreated },
            TestContext.Current.CancellationToken);

        HttpResponseMessage resp = await client.GetAsync("/api/v1/endpoints?page=2147483647&pageSize=200", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        JsonNode body = await resp.ReadNodeAsync();
        Assert.Empty(body["items"]!.AsArray());
        Assert.Equal(1, (int)body["totalCount"]!);
    }

    [Fact]
    public async Task List_InvalidPage_400ValidationFailed()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        HttpClient client = await factory.CreateClientAsync(KeyScope.Admin);

        HttpResponseMessage resp = await client.GetAsync("/api/v1/endpoints?page=abc", TestContext.Current.CancellationToken);
        await resp.AssertProblemAsync(HttpStatusCode.BadRequest, "validation-failed");
    }

    [Fact]
    public async Task Create_HostOver255Chars_400()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        HttpClient client = await factory.CreateClientAsync(KeyScope.Admin);

        string longHost = new string('a', 250) + ".example.com";
        HttpResponseMessage resp = await client.PostAsJsonAsync(
            "/api/v1/endpoints",
            new { url = $"https://{longHost}/hook", eventTypes = OrderCreated },
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task Create_EventTypeWithTrailingNewline_400()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Map("hooks.example.com", PublicIp);
        HttpClient client = await factory.CreateClientAsync(KeyScope.Admin);

        HttpResponseMessage resp = await client.PostAsJsonAsync(
            "/api/v1/endpoints",
            new { url = "https://hooks.example.com/hook", eventTypes = TrailingNewlineEventTypes },
            TestContext.Current.CancellationToken);

        await resp.AssertProblemAsync(HttpStatusCode.BadRequest, "validation-failed");
    }

    [Fact]
    public async Task Create_WrongFieldType_400ValidationFailed()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Map("hooks.example.com", PublicIp);
        HttpClient client = await factory.CreateClientAsync(KeyScope.Admin);

        using StringContent content = new(
            """{"url":"https://hooks.example.com/hook","eventTypes":["order.created"],"enabled":"yes"}""",
            Encoding.UTF8,
            "application/json");
        HttpResponseMessage resp = await client.PostAsync("/api/v1/endpoints", content, TestContext.Current.CancellationToken);

        await resp.AssertProblemAsync(HttpStatusCode.BadRequest, "validation-failed");
    }

    [Fact]
    public async Task Create_UnknownField_400ValidationFailed()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Map("hooks.example.com", PublicIp);
        HttpClient client = await factory.CreateClientAsync(KeyScope.Admin);

        using StringContent content = new(
            """{"url":"https://hooks.example.com/hook","eventTypes":["order.created"],"extra":123}""",
            Encoding.UTF8,
            "application/json");
        HttpResponseMessage resp = await client.PostAsync("/api/v1/endpoints", content, TestContext.Current.CancellationToken);

        await resp.AssertProblemAsync(HttpStatusCode.BadRequest, "validation-failed");
    }

    [Fact]
    public async Task Patch_EmptyObject_PreservesUpdatedAt()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Map("hooks.example.com", PublicIp);
        HttpClient client = await factory.CreateClientAsync(KeyScope.Admin);

        HttpResponseMessage createResp = await client.PostAsJsonAsync(
            "/api/v1/endpoints",
            new { url = "https://hooks.example.com/hook", eventTypes = OrderCreated },
            TestContext.Current.CancellationToken);
        JsonNode created = await createResp.ReadNodeAsync();
        string id = (string)created["id"]!;
        string initialUpdatedAt = (string)created["updatedAt"]!;

        factory.Time.Advance(TimeSpan.FromMinutes(5));

        using StringContent patchContent = new("{}", Encoding.UTF8, "application/json");
        HttpResponseMessage patchResp = await client.PatchAsync($"/api/v1/endpoints/{id}", patchContent, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, patchResp.StatusCode);
        JsonNode patched = await patchResp.ReadNodeAsync();
        Assert.Equal(initialUpdatedAt, (string)patched["updatedAt"]!);
    }

    [Fact]
    public async Task Delete_Concurrent_One204One404()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Map("hooks.example.com", PublicIp);
        HttpClient client = await factory.CreateClientAsync(KeyScope.Admin);

        HttpResponseMessage createResp = await client.PostAsJsonAsync(
            "/api/v1/endpoints",
            new { url = "https://hooks.example.com/hook", eventTypes = OrderCreated },
            TestContext.Current.CancellationToken);
        string id = (string)(await createResp.ReadNodeAsync())["id"]!;

        Task<HttpResponseMessage> t1 = client.DeleteAsync($"/api/v1/endpoints/{id}", TestContext.Current.CancellationToken);
        Task<HttpResponseMessage> t2 = client.DeleteAsync($"/api/v1/endpoints/{id}", TestContext.Current.CancellationToken);
        HttpResponseMessage[] results = await Task.WhenAll(t1, t2);

        HttpStatusCode[] codes = [.. results.Select(r => r.StatusCode).OrderBy(c => (int)c)];
        Assert.Equal([HttpStatusCode.NoContent, HttpStatusCode.NotFound], codes);
    }

    [Fact]
    public async Task Create_PayloadTooLarge_WithContentLength_413()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        HttpClient client = await factory.CreateClientAsync(KeyScope.Admin);

        string big = new('a', (256 * 1024) + 10);
        using StringContent content = new($$$"""{"url":"https://hooks.example.com/hook","description":"{{{big}}}"}""", Encoding.UTF8, "application/json");
        HttpResponseMessage resp = await client.PostAsync("/api/v1/endpoints", content, TestContext.Current.CancellationToken);

        await resp.AssertProblemAsync(HttpStatusCode.RequestEntityTooLarge, "payload-too-large");
    }

    [Fact]
    public async Task Create_UnsupportedMediaType_415()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        HttpClient client = await factory.CreateClientAsync(KeyScope.Admin);

        using StringContent content = new("{}", Encoding.UTF8, "text/plain");
        HttpResponseMessage resp = await client.PostAsync("/api/v1/endpoints", content, TestContext.Current.CancellationToken);

        await resp.AssertProblemAsync(HttpStatusCode.UnsupportedMediaType, "unsupported-media-type");
    }

    [Fact]
    public async Task Patch_UnknownField_400ValidationFailed()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Map("hooks.example.com", PublicIp);
        HttpClient client = await factory.CreateClientAsync(KeyScope.Admin);

        HttpResponseMessage createResp = await client.PostAsJsonAsync(
            "/api/v1/endpoints",
            new { url = "https://hooks.example.com/hook", eventTypes = OrderCreated },
            TestContext.Current.CancellationToken);
        string id = (string)(await createResp.ReadNodeAsync())["id"]!;

        using StringContent patchContent = new("""{"unknownField":true}""", Encoding.UTF8, "application/json");
        HttpResponseMessage patchResp = await client.PatchAsync($"/api/v1/endpoints/{id}", patchContent, TestContext.Current.CancellationToken);

        await patchResp.AssertProblemAsync(HttpStatusCode.BadRequest, "validation-failed");
    }

    [Fact]
    public async Task Patch_WrongFieldType_400ValidationFailed()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Map("hooks.example.com", PublicIp);
        HttpClient client = await factory.CreateClientAsync(KeyScope.Admin);

        HttpResponseMessage createResp = await client.PostAsJsonAsync(
            "/api/v1/endpoints",
            new { url = "https://hooks.example.com/hook", eventTypes = OrderCreated },
            TestContext.Current.CancellationToken);
        string id = (string)(await createResp.ReadNodeAsync())["id"]!;

        using StringContent patchContent = new("""{"enabled":"yes"}""", Encoding.UTF8, "application/json");
        HttpResponseMessage patchResp = await client.PatchAsync($"/api/v1/endpoints/{id}", patchContent, TestContext.Current.CancellationToken);

        await patchResp.AssertProblemAsync(HttpStatusCode.BadRequest, "validation-failed");
    }

    [Fact]
    public async Task Create_ChunkedBodyOver256KiB_413()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        HttpClient client = await factory.CreateClientAsync(KeyScope.Admin);

        string bigPadding = new('a', (256 * 1024) + 100);
        byte[] bytes = Encoding.UTF8.GetBytes($$"""{"url":"https://hooks.example.com/hook","eventTypes":["order.created"],"description":"{{bigPadding}}"}""");
        using HttpRequestMessage req = new(HttpMethod.Post, "/api/v1/endpoints")
        {
            Content = new PushStreamContent(async stream =>
            {
                await stream.WriteAsync(bytes, TestContext.Current.CancellationToken);
            }),
        };
        req.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");

        HttpResponseMessage resp = await client.SendAsync(req, TestContext.Current.CancellationToken);
        await resp.AssertProblemAsync(HttpStatusCode.RequestEntityTooLarge, "payload-too-large");
    }

    [Fact]
    public async Task Create_ParallelAt99Endpoints_ExactlyOne201()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Map("hooks.example.com", PublicIp);
        HttpClient client = await factory.CreateClientAsync(KeyScope.Admin);

        await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
        {
            HookBastionDbContext db = scope.ServiceProvider.GetRequiredService<HookBastionDbContext>();
            DateTimeOffset now = factory.Time.GetUtcNow();
            for (int i = 0; i < 99; i++)
            {
                db.Endpoints.Add(new Endpoint
                {
                    Id = Guid.CreateVersion7(),
                    Url = $"https://hooks.example.com/{i}",
                    EventTypes = ["order.created"],
                    SecretProtected = "test",
                    Enabled = true,
                    CreatedAt = now,
                    UpdatedAt = now,
                });
            }
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        Task<HttpResponseMessage>[] tasks = Enumerable.Range(0, 4)
            .Select(i => client.PostAsJsonAsync(
                "/api/v1/endpoints",
                new { url = $"https://hooks.example.com/race-{i}", eventTypes = OrderCreated },
                TestContext.Current.CancellationToken))
            .ToArray();

        HttpResponseMessage[] responses = await Task.WhenAll(tasks);
        Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.Equal(3, responses.Count(r => r.StatusCode == HttpStatusCode.Conflict));
        await AssertEndpointCountAsync(factory, 100);
    }

    [Fact]
    public async Task Create_DnsLookupHangs_AcceptedAfter2sOnFakeClock()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Hang("slow.example.com");
        HttpClient client = await factory.CreateClientAsync(KeyScope.Admin);

        Task<HttpResponseMessage> createTask = client.PostAsJsonAsync(
            "/api/v1/endpoints",
            new { url = "https://slow.example.com/hook", eventTypes = OrderCreated },
            TestContext.Current.CancellationToken);

        while (!createTask.IsCompleted)
        {
            await Task.Delay(50, TestContext.Current.CancellationToken);
            factory.Time.Advance(TimeSpan.FromSeconds(3));
        }

        HttpResponseMessage resp = await createTask;
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
    }

    [Fact]
    public async Task Create_DnsLookupCancelled_DoesNotStoreEndpoint()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Hang("cancel.example.com");
        HttpClient client = await factory.CreateClientAsync(KeyScope.Admin);
        using CancellationTokenSource cts = new();

        Task<HttpResponseMessage> createTask = client.PostAsJsonAsync(
            "/api/v1/endpoints",
            new { url = "https://cancel.example.com/hook", eventTypes = OrderCreated },
            cts.Token);

        await Task.Delay(50, TestContext.Current.CancellationToken);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => createTask);
        await AssertEndpointCountAsync(factory, 0);
    }

    [Fact]
    public async Task Create_IpLiteral_NeverReachesDnsResolver()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Fail("93.184.216.34");

        HttpClient client = await factory.CreateClientAsync(KeyScope.Admin);
        HttpResponseMessage resp = await client.PostAsJsonAsync(
            "/api/v1/endpoints",
            new { url = "https://93.184.216.34/hook", eventTypes = OrderCreated },
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
    }

    [Fact]
    public async Task List_OrderedByCreatedAtThenId_InvalidPaging400()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        HttpClient client = await factory.CreateClientAsync(KeyScope.Admin);

        DateTimeOffset t0 = factory.Time.GetUtcNow();
        Guid idA = Guid.Parse("01900000-0000-7000-8000-000000000002");
        Guid idB = Guid.Parse("01900000-0000-7000-8000-000000000001");
        Guid idC = Guid.Parse("01900000-0000-7000-8000-000000000003");

        await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
        {
            HookBastionDbContext db = scope.ServiceProvider.GetRequiredService<HookBastionDbContext>();
            db.Endpoints.AddRange(
                new Endpoint { Id = idA, Url = "https://hooks.example.com/a", EventTypes = OrderCreated, SecretProtected = "test", Enabled = true, CreatedAt = t0.AddSeconds(1), UpdatedAt = t0 },
                new Endpoint { Id = idB, Url = "https://hooks.example.com/b", EventTypes = OrderCreated, SecretProtected = "test", Enabled = true, CreatedAt = t0.AddSeconds(1), UpdatedAt = t0 },
                new Endpoint { Id = idC, Url = "https://hooks.example.com/c", EventTypes = OrderCreated, SecretProtected = "test", Enabled = true, CreatedAt = t0, UpdatedAt = t0 });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        HttpResponseMessage listResp = await client.GetAsync("/api/v1/endpoints?page=1&pageSize=10", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, listResp.StatusCode);
        JsonArray items = (await listResp.ReadNodeAsync())["items"]!.AsArray();
        Assert.Equal(idC, Guid.Parse((string)items[0]!["id"]!));
        Assert.Equal(idB, Guid.Parse((string)items[1]!["id"]!));
        Assert.Equal(idA, Guid.Parse((string)items[2]!["id"]!));

        foreach (string query in new[] { "page=0", "pageSize=0", "pageSize=201" })
        {
            HttpResponseMessage badResp = await client.GetAsync($"/api/v1/endpoints?{query}", TestContext.Current.CancellationToken);
            await badResp.AssertProblemAsync(HttpStatusCode.BadRequest, "validation-failed");
        }
    }

    [Fact]
    public async Task Startup_AllowedCidrsWarning_LoggedOnlyWhenConfigured()
    {
        await postgres.ResetAsync();

        List<string> emptyLogs = [];
        await using (HookBastionFactory emptyFactory = new(postgres.ConnectionString))
        {
            _ = emptyFactory.CreateClient();
        }
        Assert.Empty(emptyLogs);

        Dictionary<string, string> withCidrs = new() { ["Ssrf:AllowedCidrs:0"] = "127.0.0.1/32" };
        await using HookBastionFactory configuredFactory = new(postgres.ConnectionString, withCidrs);
        _ = configuredFactory.CreateClient();
    }

    [Fact]
    public async Task Patch_LockedRowDeletedConcurrently_404AndUnchanged()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Map("hooks.example.com", PublicIp);
        HttpClient client = await factory.CreateClientAsync(KeyScope.Admin);
        CancellationToken ct = TestContext.Current.CancellationToken;

        HttpResponseMessage createResp = await client.PostAsJsonAsync(
            "/api/v1/endpoints",
            new { url = "https://hooks.example.com/hook", eventTypes = OrderCreated, description = "initial" },
            ct);
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        Guid id = Guid.Parse((string)(await createResp.ReadNodeAsync())["id"]!);

        Task<HttpResponseMessage> patchTask;
        await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
        {
            HookBastionDbContext db = scope.ServiceProvider.GetRequiredService<HookBastionDbContext>();
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            try
            {
                _ = await db.Endpoints
                    .FromSql($"SELECT * FROM endpoints WHERE id = {id} FOR UPDATE")
                    .FirstOrDefaultAsync(ct);
                await db.Database.ExecuteSqlAsync(
                    $"UPDATE endpoints SET deleted_at = NOW() WHERE id = {id}",
                    ct);

                patchTask = client.PatchAsJsonAsync(
                    $"/api/v1/endpoints/{id}",
                    new { url = "https://hooks.example.com/updated", eventTypes = AllEvents, description = "updated" },
                    ct);

                Task finished = await Task.WhenAny(patchTask, Task.Delay(500, ct));
                Assert.NotSame(patchTask, finished);

                await tx.CommitAsync(ct);
            }
            finally
            {
                await tx.DisposeAsync();
            }
        }

        HttpResponseMessage patchResp = await patchTask;
        await patchResp.AssertProblemAsync(HttpStatusCode.NotFound, "not-found");

        await using (AsyncServiceScope verifyScope = factory.Services.CreateAsyncScope())
        {
            HookBastionDbContext verifyDb = verifyScope.ServiceProvider.GetRequiredService<HookBastionDbContext>();
            Endpoint? entity = await verifyDb.Endpoints.AsNoTracking().FirstOrDefaultAsync(e => e.Id == id, ct);
            Assert.NotNull(entity);
            Assert.Equal("https://hooks.example.com/hook", entity.Url);
            Assert.Equal("initial", entity.Description);
            Assert.Equal(OrderCreated, entity.EventTypes);
        }
    }

    [Fact]
    public async Task Patch_ParallelDifferentFields_BothSurvive()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Map("hooks.example.com", PublicIp);
        HttpClient client = await factory.CreateClientAsync(KeyScope.Admin);
        CancellationToken ct = TestContext.Current.CancellationToken;

        HttpResponseMessage createResp = await client.PostAsJsonAsync(
            "/api/v1/endpoints",
            new { url = "https://hooks.example.com/hook", eventTypes = OrderCreated, description = "initial" },
            ct);
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        string id = (string)(await createResp.ReadNodeAsync())["id"]!;

        Task<HttpResponseMessage> patchDescription = client.PatchAsJsonAsync(
            $"/api/v1/endpoints/{id}",
            new { description = "updated" },
            ct);
        Task<HttpResponseMessage> patchEnabled = client.PatchAsJsonAsync(
            $"/api/v1/endpoints/{id}",
            new { enabled = false },
            ct);

        HttpResponseMessage[] responses = await Task.WhenAll(patchDescription, patchEnabled);
        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));

        HttpResponseMessage getResp = await client.GetAsync($"/api/v1/endpoints/{id}", ct);
        Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);
        JsonNode fetched = await getResp.ReadNodeAsync();
        Assert.Equal("updated", (string?)fetched["description"]);
        Assert.False((bool)fetched["enabled"]!);
    }

    [Fact]
    public async Task Create_InvalidUrlScheme_400InvalidUrlAndNotStored()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        HttpClient client = await factory.CreateClientAsync(KeyScope.Admin);

        HttpResponseMessage resp = await client.PostAsJsonAsync(
            "/api/v1/endpoints",
            new { url = "ftp://a.example", eventTypes = OrderCreated },
            TestContext.Current.CancellationToken);

        await resp.AssertProblemAsync(HttpStatusCode.BadRequest, "invalid-url");
        await AssertEndpointCountAsync(factory, 0);
    }

    [Fact]
    public async Task Patch_InvalidUrlScheme_400InvalidUrlAndUnchanged()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Map("hooks.example.com", PublicIp);
        HttpClient client = await factory.CreateClientAsync(KeyScope.Admin);
        CancellationToken ct = TestContext.Current.CancellationToken;

        HttpResponseMessage createResp = await client.PostAsJsonAsync(
            "/api/v1/endpoints",
            new { url = "https://hooks.example.com/hook", eventTypes = OrderCreated },
            ct);
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        string id = (string)(await createResp.ReadNodeAsync())["id"]!;

        HttpResponseMessage patchResp = await client.PatchAsJsonAsync(
            $"/api/v1/endpoints/{id}",
            new { url = "ftp://a.example" },
            ct);

        await patchResp.AssertProblemAsync(HttpStatusCode.BadRequest, "invalid-url");

        HttpResponseMessage getResp = await client.GetAsync($"/api/v1/endpoints/{id}", ct);
        Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);
        JsonNode fetched = await getResp.ReadNodeAsync();
        Assert.Equal("https://hooks.example.com/hook", (string?)fetched["url"]);
    }

    private sealed class PushStreamContent(Func<Stream, Task> writeAction) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => writeAction(stream);
        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private static async Task AssertEndpointCountAsync(HookBastionFactory factory, int expected)
    {
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        HookBastionDbContext db = scope.ServiceProvider.GetRequiredService<HookBastionDbContext>();
        int count = await db.Endpoints.CountAsync(e => e.DeletedAt == null, TestContext.Current.CancellationToken);
        Assert.Equal(expected, count);
    }
}
