using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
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
public sealed class PublishTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly IPAddress PublicIp = IPAddress.Parse("93.184.216.34");
    private static readonly string[] OrderCreated = ["order.created"];
    private static readonly string[] AllEvents = ["*"];
    private static readonly string[] OrderCreatedAndAll = ["order.created", "*"];
    private static readonly string[] UserDeleted = ["user.deleted"];

    [Fact]
    public async Task Publish_TwoSubscribers_202TwoDeliveries()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Map("hooks.example.com", PublicIp);

        HttpClient admin = await factory.CreateClientAsync(KeyScope.Admin);
        Guid ep1 = await CreateEndpointAsync(admin, "https://hooks.example.com/1", OrderCreated);
        Guid ep2 = await CreateEndpointAsync(admin, "https://hooks.example.com/2", OrderCreated);

        HttpClient publisher = await factory.CreateClientAsync(KeyScope.Publish);
        HttpResponseMessage resp = await publisher.PostAsJsonAsync(
            "/api/v1/messages",
            new { eventType = "order.created", payload = new { orderId = 123 } },
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Accepted, resp.StatusCode);
        JsonNode body = await resp.ReadNodeAsync();
        Guid messageId = Guid.Parse((string)body["messageId"]!);
        JsonArray deliveries = body["deliveries"]!.AsArray();
        Assert.Equal(2, deliveries.Count);

        Guid[] deliveryEndpoints = deliveries.Select(d => Guid.Parse((string)d!["endpointId"]!)).ToArray();
        Assert.Contains(ep1, deliveryEndpoints);
        Assert.Contains(ep2, deliveryEndpoints);

        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        HookBastionDbContext db = scope.ServiceProvider.GetRequiredService<HookBastionDbContext>();
        List<DeliveryEntity> stored = await db.Deliveries
            .Where(d => d.MessageId == messageId)
            .ToListAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, stored.Count);
        Assert.All(stored, d => Assert.Equal(DeliveryStatus.Pending, d.Status));
    }

    [Fact]
    public async Task Publish_WildcardAndExactSubscribers_BothGetIt()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Map("hooks.example.com", PublicIp);

        HttpClient admin = await factory.CreateClientAsync(KeyScope.Admin);
        Guid exactEp = await CreateEndpointAsync(admin, "https://hooks.example.com/exact", OrderCreated);
        Guid wildcardEp = await CreateEndpointAsync(admin, "https://hooks.example.com/wild", AllEvents);
        Guid bothEp = await CreateEndpointAsync(admin, "https://hooks.example.com/both", OrderCreatedAndAll);

        HttpClient publisher = await factory.CreateClientAsync(KeyScope.Publish);
        HttpResponseMessage resp = await publisher.PostAsJsonAsync(
            "/api/v1/messages",
            new { eventType = "order.created", payload = new { ok = true } },
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Accepted, resp.StatusCode);
        JsonNode body = await resp.ReadNodeAsync();
        JsonArray deliveries = body["deliveries"]!.AsArray();
        Assert.Equal(3, deliveries.Count);

        Guid[] deliveryEndpoints = deliveries.Select(d => Guid.Parse((string)d!["endpointId"]!)).ToArray();
        Assert.Contains(exactEp, deliveryEndpoints);
        Assert.Contains(wildcardEp, deliveryEndpoints);
        Assert.Contains(bothEp, deliveryEndpoints);
    }

    [Fact]
    public async Task Publish_DisabledEndpoint_NoDelivery()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Map("hooks.example.com", PublicIp);

        HttpClient admin = await factory.CreateClientAsync(KeyScope.Admin);
        Guid enabledEp = await CreateEndpointAsync(admin, "https://hooks.example.com/on", OrderCreated, enabled: true);
        _ = await CreateEndpointAsync(admin, "https://hooks.example.com/off", OrderCreated, enabled: false);

        HttpClient publisher = await factory.CreateClientAsync(KeyScope.Publish);
        HttpResponseMessage resp = await publisher.PostAsJsonAsync(
            "/api/v1/messages",
            new { eventType = "order.created", payload = new { ok = true } },
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Accepted, resp.StatusCode);
        JsonNode body = await resp.ReadNodeAsync();
        JsonArray deliveries = body["deliveries"]!.AsArray();
        Assert.Single(deliveries);
        Assert.Equal(enabledEp, Guid.Parse((string)deliveries[0]!["endpointId"]!));
    }

    [Fact]
    public async Task Publish_NoSubscribers_202Empty()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Map("hooks.example.com", PublicIp);

        HttpClient admin = await factory.CreateClientAsync(KeyScope.Admin);
        _ = await CreateEndpointAsync(admin, "https://hooks.example.com/other", UserDeleted);

        HttpClient publisher = await factory.CreateClientAsync(KeyScope.Publish);
        HttpResponseMessage resp = await publisher.PostAsJsonAsync(
            "/api/v1/messages",
            new { eventType = "order.created", payload = new { ok = true } },
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Accepted, resp.StatusCode);
        JsonNode body = await resp.ReadNodeAsync();
        Assert.NotNull(body["messageId"]);
        Assert.Empty(body["deliveries"]!.AsArray());
    }

    [Fact]
    public async Task Publish_SameKeySameBody_200SameResult()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Map("hooks.example.com", PublicIp);

        HttpClient admin = await factory.CreateClientAsync(KeyScope.Admin);
        Guid ep1 = await CreateEndpointAsync(admin, "https://hooks.example.com/1", OrderCreated);

        HttpClient publisher = await factory.CreateClientAsync(KeyScope.Publish);
        const string json = """{"eventType":"order.created","payload":{"id":1}}""";

        using HttpRequestMessage req1 = CreatePublishRequest(json, "idem-1");
        HttpResponseMessage resp1 = await publisher.SendAsync(req1, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Accepted, resp1.StatusCode);
        string body1 = await resp1.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        // Add another endpoint after the first publish; repeat must still return the original result.
        _ = await CreateEndpointAsync(admin, "https://hooks.example.com/2", OrderCreated);

        using HttpRequestMessage req2 = CreatePublishRequest(json, "idem-1");
        HttpResponseMessage resp2 = await publisher.SendAsync(req2, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, resp2.StatusCode);
        string body2 = await resp2.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(body1, body2);
        JsonNode parsed2 = JsonNode.Parse(body2)!;
        Assert.Single(parsed2["deliveries"]!.AsArray());
        Assert.Equal(ep1, Guid.Parse((string)parsed2["deliveries"]![0]!["endpointId"]!));
    }

    [Fact]
    public async Task Publish_SameKeyDifferentBody_422()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);

        HttpClient publisher = await factory.CreateClientAsync(KeyScope.Publish);

        using HttpRequestMessage req1 = CreatePublishRequest("""{"eventType":"order.created","payload":{"id":1}}""", "idem-2");
        HttpResponseMessage resp1 = await publisher.SendAsync(req1, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Accepted, resp1.StatusCode);

        using HttpRequestMessage req2 = CreatePublishRequest("""{"eventType":"order.created","payload":{"id":2}}""", "idem-2");
        HttpResponseMessage resp2 = await publisher.SendAsync(req2, TestContext.Current.CancellationToken);
        await resp2.AssertProblemAsync(HttpStatusCode.UnprocessableEntity, "idempotency-key-reused");
    }

    [Fact]
    public async Task Publish_SameKeyConcurrent_OneMessage()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Map("hooks.example.com", PublicIp);

        HttpClient admin = await factory.CreateClientAsync(KeyScope.Admin);
        _ = await CreateEndpointAsync(admin, "https://hooks.example.com/1", OrderCreated);

        HttpClient publisher = await factory.CreateClientAsync(KeyScope.Publish);
        const string json = """{"eventType":"order.created","payload":{"concurrent":true}}""";

        Task<HttpResponseMessage>[] tasks = Enumerable.Range(0, 5)
            .Select(_ => publisher.SendAsync(
                CreatePublishRequest(json, "idem-concurrent"),
                TestContext.Current.CancellationToken))
            .ToArray();

        HttpResponseMessage[] responses = await Task.WhenAll(tasks);

        Assert.All(responses, r => Assert.True(
            r.StatusCode is HttpStatusCode.Accepted or HttpStatusCode.OK,
            $"Unexpected status {r.StatusCode}"));

        Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.Accepted));
        Assert.Equal(4, responses.Count(r => r.StatusCode == HttpStatusCode.OK));

        HashSet<string> messageIds = [];
        foreach (HttpResponseMessage r in responses)
        {
            JsonNode node = await r.ReadNodeAsync();
            messageIds.Add((string)node["messageId"]!);
        }

        Assert.Single(messageIds);

        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        HookBastionDbContext db = scope.ServiceProvider.GetRequiredService<HookBastionDbContext>();
        Assert.Equal(1, await db.Messages.CountAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Publish_DifferentApiKeysSameIdempotencyKey_TwoMessages()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);

        HttpClient pub1 = await factory.CreateClientAsync(KeyScope.Publish);
        HttpClient pub2 = await factory.CreateClientAsync(KeyScope.Publish);
        const string json = """{"eventType":"order.created","payload":{"id":1}}""";

        using HttpRequestMessage req1 = CreatePublishRequest(json, "shared-key");
        HttpResponseMessage resp1 = await pub1.SendAsync(req1, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Accepted, resp1.StatusCode);

        using HttpRequestMessage req2 = CreatePublishRequest(json, "shared-key");
        HttpResponseMessage resp2 = await pub2.SendAsync(req2, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Accepted, resp2.StatusCode);

        JsonNode body1 = await resp1.ReadNodeAsync();
        JsonNode body2 = await resp2.ReadNodeAsync();
        Assert.NotEqual((string)body1["messageId"]!, (string)body2["messageId"]!);
    }

    [Fact]
    public async Task Publish_PayloadArray_400()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        HttpClient publisher = await factory.CreateClientAsync(KeyScope.Publish);

        using HttpRequestMessage req = CreatePublishRequest("""{"eventType":"order.created","payload":[1,2,3]}""");
        HttpResponseMessage resp = await publisher.SendAsync(req, TestContext.Current.CancellationToken);

        await resp.AssertProblemAsync(HttpStatusCode.BadRequest, "invalid-payload");
    }

    [Fact]
    public async Task Publish_Depth65_400()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        HttpClient publisher = await factory.CreateClientAsync(KeyScope.Publish);

        string payload64 = BuildNestedObject(64);
        using HttpRequestMessage okReq = CreatePublishRequest($$"""{"eventType":"order.created","payload":{{payload64}}}""");
        HttpResponseMessage okResp = await publisher.SendAsync(okReq, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Accepted, okResp.StatusCode);

        string payload65 = BuildNestedObject(65);
        using HttpRequestMessage badReq = CreatePublishRequest($$"""{"eventType":"order.created","payload":{{payload65}}}""");
        HttpResponseMessage badResp = await publisher.SendAsync(badReq, TestContext.Current.CancellationToken);
        await badResp.AssertProblemAsync(HttpStatusCode.BadRequest, "invalid-payload");
    }

    [Fact]
    public async Task Publish_257KiB_413()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        HttpClient publisher = await factory.CreateClientAsync(KeyScope.Publish);

        string bigString = new('a', (257 * 1024));
        string json = $$$"""{"eventType":"order.created","payload":{"big":"{{{bigString}}}"}}""";

        using HttpRequestMessage req = CreatePublishRequest(json);
        HttpResponseMessage resp = await publisher.SendAsync(req, TestContext.Current.CancellationToken);

        await resp.AssertProblemAsync(HttpStatusCode.RequestEntityTooLarge, "payload-too-large");
    }

    [Fact]
    public async Task Publish_TextPlain_415()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        HttpClient publisher = await factory.CreateClientAsync(KeyScope.Publish);

        using HttpRequestMessage req = new(HttpMethod.Post, "/api/v1/messages")
        {
            Content = new StringContent("""{"eventType":"order.created","payload":{}}""", Encoding.UTF8, "text/plain"),
        };

        HttpResponseMessage resp = await publisher.SendAsync(req, TestContext.Current.CancellationToken);
        await resp.AssertProblemAsync(HttpStatusCode.UnsupportedMediaType, "unsupported-media-type");
    }

    [Fact]
    public async Task Publish_StoredBody_IsExactEnvelopeBytes()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        DateTimeOffset fixedNow = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        factory.Time.SetUtcNow(fixedNow);

        HttpClient publisher = await factory.CreateClientAsync(KeyScope.Publish);
        const string rawPayload = """{"amount":1.0,"big":12345678901234567890,"nested":{"b":2,"a":1}}""";
        string json = $$"""{"eventType":"order.created","payload":{{rawPayload}}}""";

        using HttpRequestMessage req = CreatePublishRequest(json);
        HttpResponseMessage resp = await publisher.SendAsync(req, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Accepted, resp.StatusCode);

        JsonNode body = await resp.ReadNodeAsync();
        Guid messageId = Guid.Parse((string)body["messageId"]!);

        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        HookBastionDbContext db = scope.ServiceProvider.GetRequiredService<HookBastionDbContext>();
        Message? stored = await db.Messages.FirstOrDefaultAsync(m => m.Id == messageId, TestContext.Current.CancellationToken);
        Assert.NotNull(stored);

        string expected = $$$"""{"type":"order.created","timestamp":"2026-12-28T12:00:00.0000000Z","data":{{{rawPayload}}}}""";
        Assert.Equal(expected, Encoding.UTF8.GetString(stored.Body));
    }

    [Theory]
    [InlineData(100, HttpStatusCode.Accepted)]
    [InlineData(101, HttpStatusCode.BadRequest)]
    public async Task Publish_EventTypeLength_Limit100(int length, HttpStatusCode expected)
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        HttpClient publisher = await factory.CreateClientAsync(KeyScope.Publish);

        using HttpRequestMessage req = CreatePublishRequest(
            $$$"""{"eventType":"{{{new string('a', length)}}}","payload":{}}""");
        HttpResponseMessage resp = await publisher.SendAsync(req, TestContext.Current.CancellationToken);

        Assert.Equal(expected, resp.StatusCode);
    }

    [Fact]
    public async Task Publish_HookBastionPrefixEventType_400()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        HttpClient publisher = await factory.CreateClientAsync(KeyScope.Publish);

        using HttpRequestMessage req = CreatePublishRequest("""{"eventType":"hookbastion.ping","payload":{}}""");
        HttpResponseMessage resp = await publisher.SendAsync(req, TestContext.Current.CancellationToken);

        await resp.AssertProblemAsync(HttpStatusCode.BadRequest, "validation-failed");
    }

    [Fact]
    public async Task Publish_AdminOnlyKey_403()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        HttpClient admin = await factory.CreateClientAsync(KeyScope.Admin);

        using HttpRequestMessage req = CreatePublishRequest("""{"eventType":"order.created","payload":{}}""");
        HttpResponseMessage resp = await admin.SendAsync(req, TestContext.Current.CancellationToken);

        await resp.AssertProblemAsync(HttpStatusCode.Forbidden, "forbidden");
    }

    [Fact]
    public async Task Publish_RateLimit_429()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(
            postgres.ConnectionString,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["RateLimits:PublishPerMinute"] = "2",
            });
        HttpClient publisher = await factory.CreateClientAsync(KeyScope.Publish);

        for (int i = 0; i < 2; i++)
        {
            using HttpRequestMessage okReq = CreatePublishRequest("""{"eventType":"order.created","payload":{}}""");
            HttpResponseMessage okResp = await publisher.SendAsync(okReq, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Accepted, okResp.StatusCode);
        }

        using HttpRequestMessage limitedReq = CreatePublishRequest("""{"eventType":"order.created","payload":{}}""");
        HttpResponseMessage limitedResp = await publisher.SendAsync(limitedReq, TestContext.Current.CancellationToken);
        await limitedResp.AssertProblemAsync(HttpStatusCode.TooManyRequests, "rate-limited");
    }

    [Fact]
    public async Task Publish_InvalidUtf8Bytes_400()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        HttpClient publisher = await factory.CreateClientAsync(KeyScope.Publish);

        byte[] prefix = Encoding.UTF8.GetBytes("""{"eventType":"order.created","payload":{"text":""");
        byte[] suffix = Encoding.UTF8.GetBytes("""}}""");
        byte[] body = [.. prefix, (byte)'"', 0xFF, 0xFE, (byte)'"', .. suffix];

        using HttpRequestMessage req = new(HttpMethod.Post, "/api/v1/messages")
        {
            Content = new ByteArrayContent(body),
        };
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        HttpResponseMessage resp = await publisher.SendAsync(req, TestContext.Current.CancellationToken);
        await resp.AssertProblemAsync(HttpStatusCode.BadRequest, "invalid-payload");
    }

    [Fact]
    public async Task Publish_LoneSurrogateInEventType_400()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        HttpClient publisher = await factory.CreateClientAsync(KeyScope.Publish);

        using HttpRequestMessage req = CreatePublishRequest("""{"eventType":"\ud800","payload":{}}""");
        HttpResponseMessage resp = await publisher.SendAsync(req, TestContext.Current.CancellationToken);
        await resp.AssertProblemAsync(HttpStatusCode.BadRequest, "invalid-payload");
    }

    [Fact]
    public async Task Publish_LoneSurrogateInTopLevelKey_400()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        HttpClient publisher = await factory.CreateClientAsync(KeyScope.Publish);

        using HttpRequestMessage req = CreatePublishRequest("""{"\ud800":"x","eventType":"order.created","payload":{}}""");
        HttpResponseMessage resp = await publisher.SendAsync(req, TestContext.Current.CancellationToken);
        await resp.AssertProblemAsync(HttpStatusCode.BadRequest, "invalid-payload");
    }

    [Fact]
    public async Task Publish_SameKeyWithChangedEndpoints_200SameOrder()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Map("hooks.example.com", PublicIp);

        HttpClient admin = await factory.CreateClientAsync(KeyScope.Admin);
        Guid[] eps = new Guid[5];
        for (int i = 0; i < 5; i++)
        {
            eps[i] = await CreateEndpointAsync(admin, $"https://hooks.example.com/{i}", OrderCreated);
        }

        HttpClient publisher = await factory.CreateClientAsync(KeyScope.Publish);
        const string payload = """{"eventType":"order.created","payload":{"n":1}}""";

        using HttpRequestMessage firstReq = CreatePublishRequest(payload, "idem-order-5");
        HttpResponseMessage firstResp = await publisher.SendAsync(firstReq, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Accepted, firstResp.StatusCode);
        JsonNode firstBody = await firstResp.ReadNodeAsync();

        HttpResponseMessage delResp = await admin.DeleteAsync($"/api/v1/endpoints/{eps[0]}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, delResp.StatusCode);

        HttpResponseMessage patchResp = await admin.PatchAsJsonAsync(
            $"/api/v1/endpoints/{eps[1]}",
            new { enabled = false },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, patchResp.StatusCode);

        await CreateEndpointAsync(admin, "https://hooks.example.com/extra", OrderCreated);

        using HttpRequestMessage secondReq = CreatePublishRequest(payload, "idem-order-5");
        HttpResponseMessage secondResp = await publisher.SendAsync(secondReq, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, secondResp.StatusCode);
        JsonNode secondBody = await secondResp.ReadNodeAsync();

        Assert.Equal((string)firstBody["messageId"]!, (string)secondBody["messageId"]!);
        string[] firstIds = firstBody["deliveries"]!.AsArray().Select(d => (string)d!["id"]!).ToArray();
        string[] secondIds = secondBody["deliveries"]!.AsArray().Select(d => (string)d!["id"]!).ToArray();
        Assert.Equal(firstIds, secondIds);
    }

    [Fact]
    public async Task Publish_Depth64_202()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        HttpClient publisher = await factory.CreateClientAsync(KeyScope.Publish);

        string payload = BuildNestedObject(64);
        using HttpRequestMessage req = CreatePublishRequest($$"""{"eventType":"order.created","payload":{{payload}}}""");
        HttpResponseMessage resp = await publisher.SendAsync(req, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Accepted, resp.StatusCode);
    }

    [Fact]
    public async Task Publish_ChunkedOver256KiB_413()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        HttpClient publisher = await factory.CreateClientAsync(KeyScope.Publish);

        string large = new('a', (256 * 1024) + 100);
        byte[] bytes = Encoding.UTF8.GetBytes($$$"""{"eventType":"order.created","payload":{"s":"{{{large}}}"}}""");

        using MemoryStream ms = new(bytes);
        using StreamContent content = new(ms);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        content.Headers.ContentLength = null;

        using HttpRequestMessage req = new(HttpMethod.Post, "/api/v1/messages")
        {
            Content = content,
        };
        req.Headers.TransferEncodingChunked = true;

        HttpResponseMessage resp = await publisher.SendAsync(req, TestContext.Current.CancellationToken);
        await resp.AssertProblemAsync(HttpStatusCode.RequestEntityTooLarge, "payload-too-large");
    }

    [Fact]
    public async Task Publish_DuplicateTopLevelField_400()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        HttpClient publisher = await factory.CreateClientAsync(KeyScope.Publish);

        using HttpRequestMessage dupEvent = CreatePublishRequest("""{"eventType":"order.created","eventType":"order.created","payload":{}}""");
        HttpResponseMessage resp1 = await publisher.SendAsync(dupEvent, TestContext.Current.CancellationToken);
        await resp1.AssertProblemAsync(HttpStatusCode.BadRequest, "invalid-payload");

        using HttpRequestMessage dupPayload = CreatePublishRequest("""{"eventType":"order.created","payload":{},"payload":{}}""");
        HttpResponseMessage resp2 = await publisher.SendAsync(dupPayload, TestContext.Current.CancellationToken);
        await resp2.AssertProblemAsync(HttpStatusCode.BadRequest, "invalid-payload");
    }

    [Fact]
    public async Task Publish_InvalidIdempotencyKey_400()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        HttpClient publisher = await factory.CreateClientAsync(KeyScope.Publish);
        const string json = """{"eventType":"order.created","payload":{}}""";

        using HttpRequestMessage controlCharReq = CreatePublishRequest(json, "\t");
        await (await publisher.SendAsync(controlCharReq, TestContext.Current.CancellationToken))
            .AssertProblemAsync(HttpStatusCode.BadRequest, "validation-failed");

        using HttpRequestMessage tooLongReq = CreatePublishRequest(json, new string('k', 256));
        await (await publisher.SendAsync(tooLongReq, TestContext.Current.CancellationToken))
            .AssertProblemAsync(HttpStatusCode.BadRequest, "validation-failed");

        using HttpRequestMessage nonAsciiReq = CreatePublishRequest(json, "key-\u00E9");
        await (await publisher.SendAsync(nonAsciiReq, TestContext.Current.CancellationToken))
            .AssertProblemAsync(HttpStatusCode.BadRequest, "validation-failed");

        using HttpRequestMessage twiceReq = CreatePublishRequest(json, "key-1");
        twiceReq.Headers.Add("Idempotency-Key", "key-2");
        await (await publisher.SendAsync(twiceReq, TestContext.Current.CancellationToken))
            .AssertProblemAsync(HttpStatusCode.BadRequest, "validation-failed");
    }

    [Fact]
    public async Task Publish_SameKeyConcurrentDifferentBodies_One202Others422()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        HttpClient publisher = await factory.CreateClientAsync(KeyScope.Publish);

        Task<HttpResponseMessage>[] tasks = Enumerable.Range(0, 5)
            .Select(i => publisher.SendAsync(
                CreatePublishRequest($$$"""{"eventType":"order.created","payload":{"n":{{{i}}}}}""", "idem-diff-concurrent"),
                TestContext.Current.CancellationToken))
            .ToArray();

        HttpResponseMessage[] responses = await Task.WhenAll(tasks);

        Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.Accepted));
        Assert.Equal(4, responses.Count(r => r.StatusCode == HttpStatusCode.UnprocessableEntity));
    }

    [Fact]
    public async Task Publish_EndpointSubscribedToBothTypeAndWildcard_OneDelivery()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Map("hooks.example.com", PublicIp);

        HttpClient admin = await factory.CreateClientAsync(KeyScope.Admin);
        Guid ep = await CreateEndpointAsync(admin, "https://hooks.example.com/both", OrderCreatedAndAll);

        HttpClient publisher = await factory.CreateClientAsync(KeyScope.Publish);
        HttpResponseMessage resp = await publisher.PostAsJsonAsync(
            "/api/v1/messages",
            new { eventType = "order.created", payload = new { ok = true } },
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Accepted, resp.StatusCode);
        JsonNode body = await resp.ReadNodeAsync();
        JsonArray deliveries = body["deliveries"]!.AsArray();
        Assert.Single(deliveries);
        Assert.Equal(ep, Guid.Parse((string)deliveries[0]!["endpointId"]!));
    }

    [Fact]
    public async Task Publish_DeletedEndpoint_NoDelivery()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Map("hooks.example.com", PublicIp);

        HttpClient admin = await factory.CreateClientAsync(KeyScope.Admin);
        Guid ep = await CreateEndpointAsync(admin, "https://hooks.example.com/del", OrderCreated);
        HttpResponseMessage delResp = await admin.DeleteAsync($"/api/v1/endpoints/{ep}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, delResp.StatusCode);

        HttpClient publisher = await factory.CreateClientAsync(KeyScope.Publish);
        HttpResponseMessage resp = await publisher.PostAsJsonAsync(
            "/api/v1/messages",
            new { eventType = "order.created", payload = new { ok = true } },
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Accepted, resp.StatusCode);
        JsonNode body = await resp.ReadNodeAsync();
        Assert.Empty(body["deliveries"]!.AsArray());
    }

    [Fact]
    public async Task Publish_ConcurrentDeleteEndpoint_NoPendingDeliveryForDeleted()
    {
        await postgres.ResetAsync();
        await using HookBastionFactory factory = new(postgres.ConnectionString);
        factory.Dns.Map("hooks.example.com", PublicIp);

        HttpClient admin = await factory.CreateClientAsync(KeyScope.Admin);
        Guid ep = await CreateEndpointAsync(admin, "https://hooks.example.com/race", OrderCreated);
        HttpClient publisher = await factory.CreateClientAsync(KeyScope.Publish);

        Task<HttpResponseMessage> deleteTask = admin.DeleteAsync($"/api/v1/endpoints/{ep}", TestContext.Current.CancellationToken);
        Task<HttpResponseMessage>[] publishTasks = Enumerable.Range(0, 5)
            .Select(i => publisher.SendAsync(
                CreatePublishRequest($$$"""{"eventType":"order.created","payload":{"i":{{{i}}}}}"""),
                TestContext.Current.CancellationToken))
            .ToArray();

        await Task.WhenAll([deleteTask, .. publishTasks]);
        Assert.Equal(HttpStatusCode.NoContent, (await deleteTask).StatusCode);

        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        HookBastionDbContext db = scope.ServiceProvider.GetRequiredService<HookBastionDbContext>();
        int pendingCount = await db.Deliveries
            .CountAsync(d => d.EndpointId == ep && d.Status == DeliveryStatus.Pending, TestContext.Current.CancellationToken);
        Assert.Equal(0, pendingCount);
    }

    private static HttpRequestMessage CreatePublishRequest(string json, string? idempotencyKey = null)
    {
        HttpRequestMessage req = new(HttpMethod.Post, "/api/v1/messages")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

        if (idempotencyKey is not null)
        {
            req.Headers.Add("Idempotency-Key", idempotencyKey);
        }

        return req;
    }

    private static async Task<Guid> CreateEndpointAsync(
        HttpClient admin,
        string url,
        string[] eventTypes,
        bool enabled = true)
    {
        HttpResponseMessage resp = await admin.PostAsJsonAsync(
            "/api/v1/endpoints",
            new { url, eventTypes, enabled },
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        JsonNode created = await resp.ReadNodeAsync();
        return Guid.Parse((string)created["id"]!);
    }

    private static string BuildNestedObject(int depth)
    {
        StringBuilder sb = new();
        for (int i = 0; i < depth - 1; i++)
        {
            sb.Append("{\"a\":");
        }

        sb.Append("{}");
        for (int i = 0; i < depth - 1; i++)
        {
            sb.Append('}');
        }

        return sb.ToString();
    }
}
