using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using HookBastion.Core.Delivery;
using HookBastion.Core.Keys;
using HookBastion.Core.Signing;
using HookBastion.Data;
using HookBastion.Data.Entities;
using HookBastion.Web.Delivery;
using HookBastion.Web.Observability;
using HookBastion.Web.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using DeliveryEntity = HookBastion.Data.Entities.Delivery;

namespace HookBastion.Web.Tests.Delivery;

[Collection(PostgresGroup.Name)]
[Trait("Category", "Integration")]
public sealed class WorkerTests(PostgresFixture postgres) : IAsyncLifetime
{
    private static readonly IReadOnlyDictionary<string, string> WorkerSettings = new Dictionary<string, string>
    {
        ["Worker:Enabled"] = "true",
        ["Ssrf:AllowHttp"] = "true",
        ["Ssrf:AllowedCidrs:0"] = "127.0.0.1/32",
        ["Delivery:PollInterval"] = "00:00:00.050",
    };

    public ValueTask InitializeAsync() => new(postgres.ResetAsync());

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task Worker_DeliversPublishedMessage()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestReceiver receiver = await TestReceiver.StartAsync(ctx =>
        {
            ctx.Response.StatusCode = 200;
            return Task.CompletedTask;
        }, ct: ct);

        Dictionary<string, string> settings = new(WorkerSettings)
        {
            ["Ssrf:AllowedPorts:0"] = receiver.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        await using HookBastionFactory factory = new(postgres.ConnectionString, settings, useSystemTime: true);
        using HttpClient client = factory.CreateClient();
        string apiKey = await SeedApiKeyAsync(factory, ["endpoints:write", "messages:publish", "deliveries:read"], ct);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        Guid endpointId = await CreateEndpointAsync(client, $"{receiver.BaseUrl}/hook", "orders.created", ct);
        using HttpResponseMessage publishResp = await client.PostAsJsonAsync(
            "/api/v1/messages",
            new { eventType = "orders.created", payload = new { orderId = 1 } },
            ct);
        Assert.Equal(HttpStatusCode.Accepted, publishResp.StatusCode);

        await WaitUntilAsync(() => receiver.RequestCount >= 1, TimeSpan.FromSeconds(10), ct);
        Assert.Equal(1, receiver.RequestCount);
        Assert.NotEqual(Guid.Empty, endpointId);
    }

    [Fact]
    public async Task PublishToReceipt_Under2s()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestReceiver receiver = await TestReceiver.StartAsync(ctx =>
        {
            ctx.Response.StatusCode = 200;
            return Task.CompletedTask;
        }, ct: ct);

        Dictionary<string, string> settings = new(WorkerSettings)
        {
            ["Ssrf:AllowedPorts:0"] = receiver.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        await using HookBastionFactory factory = new(postgres.ConnectionString, settings, useSystemTime: true);
        using HttpClient client = factory.CreateClient();
        string apiKey = await SeedApiKeyAsync(factory, ["endpoints:write", "messages:publish"], ct);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        await CreateEndpointAsync(client, $"{receiver.BaseUrl}/hook", "orders.created", ct);

        Stopwatch sw = Stopwatch.StartNew();
        using HttpResponseMessage publishResp = await client.PostAsJsonAsync(
            "/api/v1/messages",
            new { eventType = "orders.created", payload = new { orderId = 42 } },
            ct);
        Assert.Equal(HttpStatusCode.Accepted, publishResp.StatusCode);

        await WaitUntilAsync(() => receiver.RequestCount >= 1, TimeSpan.FromSeconds(5), ct);
        sw.Stop();

        TestContext.Current.TestOutputHelper?.WriteLine($"PublishToReceipt elapsed: {sw.ElapsedMilliseconds} ms");
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"Expected < 2s, took {sw.Elapsed}");
    }

    [Fact]
    public async Task Worker_ExceptionInRunOnce_ContinuesLooping()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider fakeTime = new(new DateTimeOffset(2026, 1, 5, 9, 0, 0, TimeSpan.Zero));
        ThrowingOnceProcessor fakeProcessor = new();

        using ServiceProvider sp = new ServiceCollection()
            .AddSingleton<HookBastionDbContext>(_ => postgres.CreateContext())
            .BuildServiceProvider();

        DeliveryWorker worker = new(
            fakeProcessor,
            new RetentionJob(sp.GetRequiredService<IServiceScopeFactory>(), new RetentionOptions(), fakeTime),
            new DeliveryOptions { PollInterval = TimeSpan.FromMilliseconds(50) },
            sp.GetRequiredService<IServiceScopeFactory>(),
            fakeTime,
            new WorkerHeartbeat(fakeTime),
            NullLogger<DeliveryWorker>.Instance);

        await worker.StartAsync(ct);

        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (fakeProcessor.Calls < 2 && DateTimeOffset.UtcNow < deadline)
        {
            fakeTime.Advance(TimeSpan.FromSeconds(6));
            await Task.Delay(20, ct);
        }

        await worker.StopAsync(ct);
        Assert.True(fakeProcessor.Calls >= 2, $"Expected at least 2 calls, got {fakeProcessor.Calls}");
    }

    [Fact]
    public async Task Worker_Stop_CompletesWithinTimeout()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using HookBastionFactory factory = new(postgres.ConnectionString, WorkerSettings, useSystemTime: true);
        using HttpClient client = factory.CreateClient();
        HttpResponseMessage live = await client.GetAsync("/health/live", ct);
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);

        using CancellationTokenSource stopCts = new(TimeSpan.FromSeconds(10));
        await factory.Services.GetRequiredService<Microsoft.Extensions.Hosting.IHostedService>()
            .StopAsync(stopCts.Token);
    }

    [Fact]
    public async Task Retention_DeletesOldCompleted_KeepsPending()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider fakeTime = new(new DateTimeOffset(2026, 1, 15, 12, 0, 0, TimeSpan.Zero));
        DateTimeOffset oldTime = fakeTime.GetUtcNow().AddDays(-10);
        DateTimeOffset recentTime = fakeTime.GetUtcNow().AddDays(-1);

        Guid oldMsgId = Guid.CreateVersion7();
        Guid pendingMsgId = Guid.CreateVersion7();
        Guid endpointId = Guid.CreateVersion7();
        Guid apiKeyId = Guid.CreateVersion7();

        Guid oldCancelledMsgId = Guid.CreateVersion7();
        Guid recentCancelledMsgId = Guid.CreateVersion7();
        Guid oldDeadMsgId = Guid.CreateVersion7();
        await using (HookBastionDbContext db = postgres.CreateContext())
        {
            db.ApiKeys.Add(new ApiKey
            {
                Id = apiKeyId,
                Name = "retention-test",
                KeyId = "hb_test0",
                SecretSha256 = new byte[32],
                Scopes = ["messages:publish"],
                CreatedAt = oldTime,
            });

            db.Endpoints.Add(new Endpoint
            {
                Id = endpointId,
                Url = "https://example.com/hook",
                SecretProtected = "protected",
                EventTypes = ["orders.created"],
                CreatedAt = oldTime,
            });

            db.Messages.AddRange(
                new Message { Id = oldMsgId, ApiKeyId = apiKeyId, EventType = "orders.created", Body = "{}"u8.ToArray(), RequestSha256 = new byte[32], CreatedAt = oldTime },
                new Message { Id = pendingMsgId, ApiKeyId = apiKeyId, EventType = "orders.created", Body = "{}"u8.ToArray(), RequestSha256 = new byte[32], CreatedAt = oldTime });

            db.Deliveries.AddRange(
                new DeliveryEntity
                {
                    Id = Guid.CreateVersion7(),
                    MessageId = oldMsgId,
                    EndpointId = endpointId,
                    Status = DeliveryStatus.Succeeded,
                    AttemptCount = 1,
                    NextAttemptAt = oldTime,
                    CreatedAt = oldTime,
                    CompletedAt = oldTime,
                },
                new DeliveryEntity
                {
                    Id = Guid.CreateVersion7(),
                    MessageId = pendingMsgId,
                    EndpointId = endpointId,
                    Status = DeliveryStatus.Pending,
                    AttemptCount = 0,
                    NextAttemptAt = recentTime,
                    CreatedAt = oldTime,
                });

            db.Messages.AddRange(
                new Message
                {
                    Id = oldCancelledMsgId,
                    ApiKeyId = apiKeyId,
                    EventType = "order.created",
                    Body = "{}"u8.ToArray(),
                    RequestSha256 = new byte[32],
                    CreatedAt = oldTime,
                },
                new Message
                {
                    Id = recentCancelledMsgId,
                    ApiKeyId = apiKeyId,
                    EventType = "order.created",
                    Body = "{}"u8.ToArray(),
                    RequestSha256 = new byte[32],
                    CreatedAt = recentTime,
                });

            db.Deliveries.AddRange(
                new DeliveryEntity
                {
                    Id = Guid.CreateVersion7(),
                    MessageId = oldCancelledMsgId,
                    EndpointId = endpointId,
                    Status = DeliveryStatus.Cancelled,
                    AttemptCount = 0,
                    NextAttemptAt = oldTime,
                    CreatedAt = oldTime,
                    CompletedAt = oldTime,
                },
                new DeliveryEntity
                {
                    Id = Guid.CreateVersion7(),
                    MessageId = recentCancelledMsgId,
                    EndpointId = endpointId,
                    Status = DeliveryStatus.Cancelled,
                    AttemptCount = 0,
                    NextAttemptAt = recentTime,
                    CreatedAt = recentTime,
                    CompletedAt = recentTime,
                });

            db.Messages.Add(
                new Message { Id = oldDeadMsgId, ApiKeyId = apiKeyId, EventType = "order.created", Body = "{}"u8.ToArray(), RequestSha256 = new byte[32], CreatedAt = oldTime });
            db.Deliveries.Add(
                new DeliveryEntity
                {
                    Id = Guid.CreateVersion7(),
                    MessageId = oldDeadMsgId,
                    EndpointId = endpointId,
                    Status = DeliveryStatus.DeadLettered,
                    AttemptCount = 8,
                    NextAttemptAt = oldTime,
                    CreatedAt = oldTime,
                    CompletedAt = oldTime,
                });

            await db.SaveChangesAsync(ct);
        }

        using ServiceProvider sp = new ServiceCollection()
            .AddScoped(_ => postgres.CreateContext())
            .BuildServiceProvider();

        RetentionJob job = new(sp.GetRequiredService<IServiceScopeFactory>(), new RetentionOptions { Days = 7 }, fakeTime);
        int deleted = await job.RunOnceAsync(ct);

        Assert.True(deleted >= 4);

        await using (HookBastionDbContext db = postgres.CreateContext())
        {
            Assert.False(await db.Messages.AnyAsync(m => m.Id == oldMsgId, ct));
            Assert.False(await db.Messages.AnyAsync(m => m.Id == oldDeadMsgId, ct));
            Assert.False(await db.Messages.AnyAsync(m => m.Id == oldCancelledMsgId, ct));
            Assert.True(await db.Messages.AnyAsync(m => m.Id == recentCancelledMsgId, ct));
            Assert.True(await db.Deliveries.AnyAsync(d => d.MessageId == recentCancelledMsgId, ct));
            Assert.True(await db.Messages.AnyAsync(m => m.Id == pendingMsgId, ct));
            Assert.True(await db.Deliveries.AnyAsync(d => d.MessageId == pendingMsgId, ct));
        }
    }

    [Fact]
    public async Task Metrics_AttemptCounterIncrementsWithOutcomeTag()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        List<string?> outcomes = [];
        object gate = new();

        using MeterListener listener = new();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == Telemetry.ServiceName && instrument.Name == "hookbastion.delivery.attempts")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, state) =>
        {
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                if (tag.Key == "outcome")
                {
                    lock (gate)
                    {
                        outcomes.Add(tag.Value?.ToString());
                    }
                }
            }
        });
        listener.Start();

        await using TestReceiver receiver = await TestReceiver.StartAsync(ctx =>
        {
            ctx.Response.StatusCode = 200;
            return Task.CompletedTask;
        }, ct: ct);

        Dictionary<string, string> settings = new(WorkerSettings)
        {
            ["Ssrf:AllowedPorts:0"] = receiver.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        await using HookBastionFactory factory = new(postgres.ConnectionString, settings, useSystemTime: true);
        using HttpClient client = factory.CreateClient();
        string apiKey = await SeedApiKeyAsync(factory, ["endpoints:write", "messages:publish"], ct);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        await CreateEndpointAsync(client, $"{receiver.BaseUrl}/hook", "orders.created", ct);
        using HttpResponseMessage publishResp = await client.PostAsJsonAsync(
            "/api/v1/messages",
            new { eventType = "orders.created", payload = new { ok = true } },
            ct);
        Assert.Equal(HttpStatusCode.Accepted, publishResp.StatusCode);

        await WaitUntilAsync(() => receiver.RequestCount >= 1, TimeSpan.FromSeconds(10), ct);
        await WaitUntilAsync(() =>
        {
            lock (gate)
            {
                return outcomes.Contains(nameof(AttemptOutcome.Success));
            }
        }, TimeSpan.FromSeconds(10), ct);
    }

    [Fact]
    public async Task Ready_WorkerStalled_503()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Dictionary<string, string> stalledSettings = new(WorkerSettings)
        {
            ["Delivery:PollInterval"] = "00:01:00",
        };
        await using HookBastionFactory factory = new(postgres.ConnectionString, stalledSettings, useSystemTime: false);
        using HttpClient client = factory.CreateClient();

        // Allow the background worker loop to enter its initial wait before advancing the fake clock.
        await Task.Delay(100, ct);
        factory.Time.Advance(TimeSpan.FromSeconds(35));

        HttpResponseMessage response = await client.GetAsync("/health/ready", ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task Metrics_SsrfBlocked_EmitsShortReasonTag()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        List<string?> reasons = [];
        object gate = new();

        using MeterListener listener = new();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == Telemetry.ServiceName && instrument.Name == "hookbastion.ssrf.blocked")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, state) =>
        {
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                if (tag.Key == "reason")
                {
                    lock (gate)
                    {
                        reasons.Add(tag.Value?.ToString());
                    }
                }
            }
        });
        listener.Start();

        await using HookBastionFactory factory = new(postgres.ConnectionString, useSystemTime: false);
        using (HookBastionDbContext db = postgres.CreateContext())
        {
            Guid apiKeyId = Guid.CreateVersion7();
            Guid endpointId = Guid.CreateVersion7();
            Guid messageId = Guid.CreateVersion7();
            DateTimeOffset now = factory.Time.GetUtcNow();

            db.ApiKeys.Add(new ApiKey
            {
                Id = apiKeyId,
                Name = "ssrf-metric-test",
                KeyId = "a1b2c3d4",
                SecretSha256 = new byte[32],
                Scopes = ["messages:publish"],
                CreatedAt = now,
            });
            db.Endpoints.Add(new Endpoint
            {
                Id = endpointId,
                Url = "https://10.0.0.1/hook",
                SecretProtected = factory.Services.GetRequiredService<HookBastion.Web.Application.SecretProtector>().Protect(EndpointSecret.Generate()),
                EventTypes = ["orders.created"],
                CreatedAt = now,
            });
            db.Messages.Add(new Message
            {
                Id = messageId,
                ApiKeyId = apiKeyId,
                EventType = "orders.created",
                Body = "{}"u8.ToArray(),
                RequestSha256 = new byte[32],
                CreatedAt = now,
            });
            db.Deliveries.Add(new DeliveryEntity
            {
                Id = Guid.CreateVersion7(),
                MessageId = messageId,
                EndpointId = endpointId,
                Status = DeliveryStatus.Pending,
                AttemptCount = 0,
                NextAttemptAt = now,
                CreatedAt = now,
            });
            await db.SaveChangesAsync(ct);
        }

        DeliveryProcessor processor = factory.Services.GetRequiredService<DeliveryProcessor>();
        int processed = await processor.RunOnceAsync(ct);
        Assert.Equal(1, processed);

        await WaitUntilAsync(() =>
        {
            lock (gate)
            {
                return reasons.Contains("ipv4-private");
            }
        }, TimeSpan.FromSeconds(10), ct);
    }

    [Fact]
    public async Task Processor_StopRequestedMidAttempt_LetsInFlightAttemptFinish()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        TaskCompletionSource receiverStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseReceiver = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await using TestReceiver receiver = await TestReceiver.StartAsync(async ctx =>
        {
            receiverStarted.TrySetResult();
            await releaseReceiver.Task.WaitAsync(ctx.RequestAborted);
            ctx.Response.StatusCode = 200;
        }, ct: ct);

        Dictionary<string, string> settings = new()
        {
            ["Ssrf:AllowHttp"] = "true",
            ["Ssrf:AllowedCidrs:0"] = "127.0.0.1/32",
            ["Ssrf:AllowedPorts:0"] = receiver.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };

        await using HookBastionFactory factory = new(postgres.ConnectionString, settings, useSystemTime: true);
        using HttpClient client = factory.CreateClient();
        string apiKey = await SeedApiKeyAsync(factory, ["endpoints:write", "messages:publish"], ct);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        await CreateEndpointAsync(client, $"{receiver.BaseUrl}/hook", "orders.created", ct);
        using HttpResponseMessage publishResp = await client.PostAsJsonAsync(
            "/api/v1/messages",
            new { eventType = "orders.created", payload = new { ok = true } },
            ct);
        Assert.Equal(HttpStatusCode.Accepted, publishResp.StatusCode);

        DeliveryProcessor processor = factory.Services.GetRequiredService<DeliveryProcessor>();
        using CancellationTokenSource stopCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        Task<int> runTask = processor.RunOnceAsync(stopCts.Token);
        await receiverStarted.Task.WaitAsync(ct);

        stopCts.Cancel();
        releaseReceiver.TrySetResult();

        int processed = await runTask;
        Assert.Equal(1, processed);

        await using HookBastionDbContext db = postgres.CreateContext();
        DeliveryEntity delivery = await db.Deliveries.SingleAsync(ct);
        Assert.Equal(DeliveryStatus.Succeeded, delivery.Status);
        Assert.Equal(1, delivery.AttemptCount);
    }

    [Fact]
    public async Task Processor_DeliveryCompletion_TicksHeartbeatOnFakeClock()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestReceiver receiver = await TestReceiver.StartAsync(ctx =>
        {
            ctx.Response.StatusCode = 200;
            return Task.CompletedTask;
        }, ct: ct);

        Dictionary<string, string> settings = new()
        {
            ["Ssrf:AllowHttp"] = "true",
            ["Ssrf:AllowedCidrs:0"] = "127.0.0.1/32",
            ["Ssrf:AllowedPorts:0"] = receiver.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };

        await using HookBastionFactory factory = new(postgres.ConnectionString, settings, useSystemTime: false);
        using HttpClient client = factory.CreateClient();
        string apiKey = await SeedApiKeyAsync(factory, ["endpoints:write", "messages:publish"], ct);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        await CreateEndpointAsync(client, $"{receiver.BaseUrl}/hook", "orders.created", ct);
        using HttpResponseMessage publishResp = await client.PostAsJsonAsync(
            "/api/v1/messages",
            new { eventType = "orders.created", payload = new { ok = true } },
            ct);
        Assert.Equal(HttpStatusCode.Accepted, publishResp.StatusCode);

        WorkerHeartbeat heartbeat = factory.Services.GetRequiredService<WorkerHeartbeat>();
        factory.Time.Advance(TimeSpan.FromSeconds(35));
        Assert.False(heartbeat.IsHealthy(TimeSpan.FromSeconds(30)));

        DeliveryProcessor processor = factory.Services.GetRequiredService<DeliveryProcessor>();
        int processed = await processor.RunOnceAsync(ct);
        Assert.Equal(1, processed);

        Assert.True(heartbeat.IsHealthy(TimeSpan.FromSeconds(30)));
    }

    [Fact]
    [Trait("Category", "Perf")]
    public async Task Throughput_1000Deliveries_TwoWorkers()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestReceiver receiver = await TestReceiver.StartAsync(ctx =>
        {
            ctx.Response.StatusCode = 200;
            return Task.CompletedTask;
        }, ct: ct);

        Dictionary<string, string> settings = new(WorkerSettings)
        {
            ["Ssrf:AllowedPorts:0"] = receiver.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider sharedDataProtection = new();
        await using HookBastionFactory factory1 = new(postgres.ConnectionString, settings, useSystemTime: true, dataProtectionProvider: sharedDataProtection);
        await using HookBastionFactory factory2 = new(postgres.ConnectionString, settings, useSystemTime: true, dataProtectionProvider: sharedDataProtection);

        using HttpClient client = factory1.CreateClient();
        _ = factory2.CreateClient();

        string apiKey = await SeedApiKeyAsync(factory1, ["endpoints:write", "messages:publish"], ct);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        await CreateEndpointAsync(client, $"{receiver.BaseUrl}/hook", "perf.event", ct);

        Stopwatch sw = Stopwatch.StartNew();
        await Parallel.ForEachAsync(
            Enumerable.Range(0, 1000),
            new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct },
            async (i, token) =>
            {
                using HttpResponseMessage resp = await client.PostAsJsonAsync(
                    "/api/v1/messages",
                    new { eventType = "perf.event", payload = new { index = i } },
                    token);
                Assert.Equal(HttpStatusCode.Accepted, resp.StatusCode);
            });

        await WaitUntilAsync(() => receiver.RequestCount >= 1000, TimeSpan.FromSeconds(120), ct);
        sw.Stop();

        Assert.Equal(1000, receiver.RequestCount);
        HashSet<string> uniqueMessageIds = receiver.Requests
            .Select(r => r.Headers["Webhook-Id"])
            .ToHashSet(StringComparer.Ordinal);
        Assert.Equal(1000, uniqueMessageIds.Count);

        TestContext.Current.TestOutputHelper?.WriteLine($"1000 deliveries with 2 workers took {sw.Elapsed.TotalSeconds:F2} s");
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(180), $"Expected < 180s, took {sw.Elapsed}");
    }

    private static Task<string> SeedApiKeyAsync(
        HookBastionFactory factory,
        string[] _,
        CancellationToken ct) =>
        factory.CreateKeyAsync(KeyScope.Publish | KeyScope.Admin);

    private static async Task<Guid> CreateEndpointAsync(
        HttpClient client,
        string url,
        string eventType,
        CancellationToken ct)
    {
        using HttpResponseMessage resp = await client.PostAsJsonAsync(
            "/api/v1/endpoints",
            new { url, eventTypes = new[] { eventType } },
            ct);
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        JsonElement body = await resp.Content.ReadFromJsonAsync<JsonElement>(ct);
        return body.GetProperty("id").GetGuid();
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout, CancellationToken ct)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow + timeout;
        while (!condition() && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(25, ct);
        }

        Assert.True(condition(), $"Condition was not met within {timeout}.");
    }

    private sealed class ThrowingOnceProcessor : IDeliveryProcessor
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task<int> RunOnceAsync(CancellationToken ct)
        {
            int call = Interlocked.Increment(ref _calls);
            if (call == 1)
            {
                throw new InvalidOperationException("Simulated transient failure.");
            }

            return Task.FromResult(0);
        }
    }
}
