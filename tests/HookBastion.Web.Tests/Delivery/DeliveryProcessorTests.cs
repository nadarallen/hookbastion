using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using HookBastion.Core.Delivery;
using HookBastion.Core.Keys;
using HookBastion.Core.Signing;
using HookBastion.Data;
using HookBastion.Data.Entities;
using HookBastion.Web.Application;
using HookBastion.Web.Delivery;
using HookBastion.Web.Tests.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using DeliveryEntity = HookBastion.Data.Entities.Delivery;
using EndpointEntity = HookBastion.Data.Entities.Endpoint;

namespace HookBastion.Web.Tests.Delivery;

[Trait("Category", "Integration")]
public sealed class DeliveryProcessorTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly DateTimeOffset InitialNow = new(2026, 1, 5, 9, 0, 0, TimeSpan.Zero);
    private static readonly string[] OrderCreated = ["order.created"];

    private static HookBastionFactory CreateFactory(string connectionString, int? allowedPort = null)
    {
        Dictionary<string, string> overrides = new()
        {
            ["Ssrf:AllowHttp"] = "true",
            ["Ssrf:AllowedCidrs:0"] = "127.0.0.1/32",
        };

        if (allowedPort.HasValue)
        {
            overrides["Ssrf:AllowedPorts:0"] = "80";
            overrides["Ssrf:AllowedPorts:1"] = "443";
            overrides["Ssrf:AllowedPorts:2"] = "8080";
            overrides["Ssrf:AllowedPorts:3"] = "8443";
            overrides["Ssrf:AllowedPorts:4"] = allowedPort.Value.ToString(CultureInfo.InvariantCulture);
        }

        return new HookBastionFactory(connectionString, overrides);
    }

    private static DeliveryProcessor CreateProcessor(
        HookBastionFactory factory,
        DeliveryOptions? options = null,
        Func<double>? nextRandom = null)
    {
        return new DeliveryProcessor(
            factory.Services.GetRequiredService<IServiceScopeFactory>(),
            factory.Services.GetRequiredService<DeliveryClient>(),
            factory.Services.GetRequiredService<SecretProtector>(),
            options ?? factory.Services.GetRequiredService<DeliveryOptions>(),
            factory.Services.GetRequiredService<TimeProvider>(),
            factory.Services.GetRequiredService<ILogger<DeliveryProcessor>>(),
            nextRandom ?? (() => 0.5));
    }

    private static async Task<(Guid EndpointId, Guid MessageId, Guid DeliveryId)> SeedDeliveryAsync(
        HookBastionFactory factory,
        string url,
        DateTimeOffset nextAttemptAt,
        DeliveryStatus status = DeliveryStatus.Pending,
        int attemptCount = 0,
        DateTimeOffset? lockedUntil = null,
        Guid? lockToken = null,
        bool enabled = true,
        string? secretOverride = null,
        CancellationToken ct = default)
    {
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        HookBastionDbContext db = scope.ServiceProvider.GetRequiredService<HookBastionDbContext>();
        SecretProtector protector = scope.ServiceProvider.GetRequiredService<SecretProtector>();

        ApiKey key = new()
        {
            Id = Guid.CreateVersion7(),
            KeyId = RandomNumberGenerator.GetHexString(8, lowercase: true),
            Name = "test-key",
            SecretSha256 = SHA256.HashData(RandomNumberGenerator.GetBytes(32)),
            Scopes = [KeyScope.Publish.ToString()],
            CreatedAt = InitialNow,
        };

        string protectedSecret = secretOverride ?? protector.Protect(EndpointSecret.Generate());

        EndpointEntity endpoint = new()
        {
            Id = Guid.CreateVersion7(),
            Url = url,
            EventTypes = OrderCreated,
            Enabled = enabled,
            SecretProtected = protectedSecret,
            CreatedAt = InitialNow,
            UpdatedAt = InitialNow,
        };

        byte[] body = Encoding.UTF8.GetBytes("{\"event\":\"order.created\"}");
        Message message = new()
        {
            Id = Guid.CreateVersion7(),
            EventType = "order.created",
            Body = body,
            ApiKeyId = key.Id,
            RequestSha256 = SHA256.HashData(body),
            CreatedAt = InitialNow,
        };

        DeliveryEntity delivery = new()
        {
            Id = Guid.CreateVersion7(),
            MessageId = message.Id,
            EndpointId = endpoint.Id,
            Status = status,
            AttemptCount = attemptCount,
            NextAttemptAt = nextAttemptAt,
            LockedUntil = lockedUntil,
            LockToken = lockToken,
            CreatedAt = InitialNow,
        };

        db.ApiKeys.Add(key);
        db.Endpoints.Add(endpoint);
        db.Messages.Add(message);
        db.Deliveries.Add(delivery);
        await db.SaveChangesAsync(ct);

        return (endpoint.Id, message.Id, delivery.Id);
    }

    [Fact]
    public async Task RunOnce_Success_MarksSucceededWithOneAttempt()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await postgres.ResetAsync();
        await using TestReceiver receiver = await TestReceiver.StartAsync(async ctx =>
        {
            ctx.Response.StatusCode = 200;
            await ctx.Response.WriteAsync("accepted", ct);
        }, ct: ct);

        await using HookBastionFactory factory = CreateFactory(postgres.ConnectionString, receiver.Port);

        factory.Dns.Map("hooks.test", IPAddress.Loopback);
        (_, _, Guid deliveryId) = await SeedDeliveryAsync(
            factory,
            $"http://hooks.test:{receiver.Port}/webhook",
            InitialNow,
            ct: ct);

        DeliveryProcessor processor = CreateProcessor(factory);
        int processed = await processor.RunOnceAsync(ct);

        Assert.Equal(1, processed);
        Assert.Single(receiver.Requests);

        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        HookBastionDbContext db = scope.ServiceProvider.GetRequiredService<HookBastionDbContext>();
        DeliveryEntity delivery = await db.Deliveries.SingleAsync(d => d.Id == deliveryId, ct);
        Assert.Equal(DeliveryStatus.Succeeded, delivery.Status);
        Assert.Equal(1, delivery.AttemptCount);
        Assert.Equal(AttemptOutcome.Success, delivery.LastOutcome);
        Assert.Null(delivery.LockedUntil);
        Assert.Null(delivery.LockToken);
        Assert.NotNull(delivery.CompletedAt);

        List<DeliveryAttempt> attempts = await db.DeliveryAttempts
            .Where(a => a.DeliveryId == deliveryId)
            .ToListAsync(ct);
        DeliveryAttempt attempt = Assert.Single(attempts);
        Assert.Equal(1, attempt.AttemptNo);
        Assert.Equal(AttemptOutcome.Success, attempt.Outcome);
        Assert.Equal(200, attempt.HttpStatus);
        Assert.Equal("hooks.test", attempt.TargetHost);
        Assert.Equal(receiver.Port, attempt.TargetPort);
        Assert.Equal("127.0.0.1", attempt.ResolvedIp);
        Assert.Equal("accepted", attempt.ResponseSnippet);
    }

    [Fact]
    public async Task RunOnce_500_SchedulesRetryWithBackoff()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await postgres.ResetAsync();
        await using TestReceiver receiver = await TestReceiver.StartAsync(ctx =>
        {
            ctx.Response.StatusCode = 500;
            return Task.CompletedTask;
        }, ct: ct);

        await using HookBastionFactory factory = CreateFactory(postgres.ConnectionString, receiver.Port);

        factory.Dns.Map("hooks.test", IPAddress.Loopback);
        (_, _, Guid deliveryId) = await SeedDeliveryAsync(
            factory,
            $"http://hooks.test:{receiver.Port}/webhook",
            InitialNow,
            ct: ct);

        // random01 = 0.5 -> d = 10s, d/2 + 0.5 * d/2 = 7.5s
        DeliveryProcessor processor = CreateProcessor(factory, nextRandom: () => 0.5);
        int processed = await processor.RunOnceAsync(ct);

        Assert.Equal(1, processed);

        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        HookBastionDbContext db = scope.ServiceProvider.GetRequiredService<HookBastionDbContext>();
        DeliveryEntity delivery = await db.Deliveries.SingleAsync(d => d.Id == deliveryId, ct);
        Assert.Equal(DeliveryStatus.Pending, delivery.Status);
        Assert.Equal(1, delivery.AttemptCount);
        Assert.Equal(AttemptOutcome.HttpError, delivery.LastOutcome);
        Assert.Equal(InitialNow + TimeSpan.FromSeconds(7.5), delivery.NextAttemptAt);
        Assert.Null(delivery.CompletedAt);
        Assert.Null(delivery.LockedUntil);
        Assert.Null(delivery.LockToken);
    }

    [Fact]
    public async Task RunOnce_429RetryAfter_Honoured()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await postgres.ResetAsync();
        await using TestReceiver receiver = await TestReceiver.StartAsync(ctx =>
        {
            ctx.Response.StatusCode = 429;
            ctx.Response.Headers.RetryAfter = "120";
            return Task.CompletedTask;
        }, ct: ct);

        await using HookBastionFactory factory = CreateFactory(postgres.ConnectionString, receiver.Port);

        factory.Dns.Map("hooks.test", IPAddress.Loopback);
        (_, _, Guid deliveryId) = await SeedDeliveryAsync(
            factory,
            $"http://hooks.test:{receiver.Port}/webhook",
            InitialNow,
            ct: ct);

        DeliveryProcessor processor = CreateProcessor(factory);
        int processed = await processor.RunOnceAsync(ct);

        Assert.Equal(1, processed);

        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        HookBastionDbContext db = scope.ServiceProvider.GetRequiredService<HookBastionDbContext>();
        DeliveryEntity delivery = await db.Deliveries.SingleAsync(d => d.Id == deliveryId, ct);
        Assert.Equal(DeliveryStatus.Pending, delivery.Status);
        Assert.Equal(InitialNow + TimeSpan.FromSeconds(120), delivery.NextAttemptAt);
    }

    [Fact]
    public async Task RunOnce_400_DeadLettersImmediately()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await postgres.ResetAsync();
        await using TestReceiver receiver = await TestReceiver.StartAsync(ctx =>
        {
            ctx.Response.StatusCode = 400;
            return Task.CompletedTask;
        }, ct: ct);

        await using HookBastionFactory factory = CreateFactory(postgres.ConnectionString, receiver.Port);

        factory.Dns.Map("hooks.test", IPAddress.Loopback);
        (_, _, Guid deliveryId) = await SeedDeliveryAsync(
            factory,
            $"http://hooks.test:{receiver.Port}/webhook",
            InitialNow,
            ct: ct);

        DeliveryProcessor processor = CreateProcessor(factory);
        int processed = await processor.RunOnceAsync(ct);

        Assert.Equal(1, processed);

        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        HookBastionDbContext db = scope.ServiceProvider.GetRequiredService<HookBastionDbContext>();
        DeliveryEntity delivery = await db.Deliveries.SingleAsync(d => d.Id == deliveryId, ct);
        Assert.Equal(DeliveryStatus.DeadLettered, delivery.Status);
        Assert.Equal(1, delivery.AttemptCount);
        Assert.Equal(AttemptOutcome.HttpError, delivery.LastOutcome);
        Assert.NotNull(delivery.CompletedAt);
    }

    [Fact]
    public async Task RunOnce_SsrfBlocked_DeadLetters()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await postgres.ResetAsync();
        await using HookBastionFactory factory = CreateFactory(postgres.ConnectionString);

        (_, _, Guid deliveryId) = await SeedDeliveryAsync(
            factory,
            "http://169.254.169.254/latest/meta-data/",
            InitialNow,
            ct: ct);

        DeliveryProcessor processor = CreateProcessor(factory);
        int processed = await processor.RunOnceAsync(ct);

        Assert.Equal(1, processed);

        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        HookBastionDbContext db = scope.ServiceProvider.GetRequiredService<HookBastionDbContext>();
        DeliveryEntity delivery = await db.Deliveries.SingleAsync(d => d.Id == deliveryId, ct);
        Assert.Equal(DeliveryStatus.DeadLettered, delivery.Status);
        Assert.Equal(AttemptOutcome.SsrfBlocked, delivery.LastOutcome);
        Assert.NotNull(delivery.CompletedAt);
    }

    [Fact]
    public async Task RunOnce_MaxAttemptsReached_DeadLetters()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await postgres.ResetAsync();
        await using TestReceiver receiver = await TestReceiver.StartAsync(ctx =>
        {
            ctx.Response.StatusCode = 500;
            return Task.CompletedTask;
        }, ct: ct);

        await using HookBastionFactory factory = CreateFactory(postgres.ConnectionString, receiver.Port);

        factory.Dns.Map("hooks.test", IPAddress.Loopback);
        (_, _, Guid deliveryId) = await SeedDeliveryAsync(
            factory,
            $"http://hooks.test:{receiver.Port}/webhook",
            InitialNow,
            attemptCount: 7,
            ct: ct);

        DeliveryProcessor processor = CreateProcessor(factory);
        int processed = await processor.RunOnceAsync(ct);

        Assert.Equal(1, processed);

        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        HookBastionDbContext db = scope.ServiceProvider.GetRequiredService<HookBastionDbContext>();
        DeliveryEntity delivery = await db.Deliveries.SingleAsync(d => d.Id == deliveryId, ct);
        Assert.Equal(DeliveryStatus.DeadLettered, delivery.Status);
        Assert.Equal(8, delivery.AttemptCount);
        Assert.NotNull(delivery.CompletedAt);
    }

    [Fact]
    public async Task RunOnce_NotDueYet_Skipped()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await postgres.ResetAsync();
        await using TestReceiver receiver = await TestReceiver.StartAsync(ctx =>
        {
            ctx.Response.StatusCode = 200;
            return Task.CompletedTask;
        }, ct: ct);

        await using HookBastionFactory factory = CreateFactory(postgres.ConnectionString, receiver.Port);

        factory.Dns.Map("hooks.test", IPAddress.Loopback);
        await SeedDeliveryAsync(
            factory,
            $"http://hooks.test:{receiver.Port}/webhook",
            InitialNow.AddSeconds(30),
            ct: ct);

        DeliveryProcessor processor = CreateProcessor(factory);
        int processed = await processor.RunOnceAsync(ct);

        Assert.Equal(0, processed);
        Assert.Empty(receiver.Requests);
    }

    [Fact]
    public async Task RunOnce_DisabledEndpoint_Skipped()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await postgres.ResetAsync();
        await using TestReceiver receiver = await TestReceiver.StartAsync(ctx =>
        {
            ctx.Response.StatusCode = 200;
            return Task.CompletedTask;
        }, ct: ct);

        await using HookBastionFactory factory = CreateFactory(postgres.ConnectionString, receiver.Port);

        factory.Dns.Map("hooks.test", IPAddress.Loopback);
        await SeedDeliveryAsync(
            factory,
            $"http://hooks.test:{receiver.Port}/webhook",
            InitialNow,
            enabled: false,
            ct: ct);

        DeliveryProcessor processor = CreateProcessor(factory);
        int processed = await processor.RunOnceAsync(ct);

        Assert.Equal(0, processed);
        Assert.Empty(receiver.Requests);
    }

    [Fact]
    public async Task RunOnce_ExpiredLease_Reclaimed()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await postgres.ResetAsync();
        await using TestReceiver receiver = await TestReceiver.StartAsync(ctx =>
        {
            ctx.Response.StatusCode = 200;
            return Task.CompletedTask;
        }, ct: ct);

        await using HookBastionFactory factory = CreateFactory(postgres.ConnectionString, receiver.Port);

        factory.Dns.Map("hooks.test", IPAddress.Loopback);
        (_, _, Guid deliveryId) = await SeedDeliveryAsync(
            factory,
            $"http://hooks.test:{receiver.Port}/webhook",
            InitialNow.AddMinutes(-5),
            status: DeliveryStatus.InFlight,
            attemptCount: 1,
            lockedUntil: InitialNow.AddSeconds(-1),
            lockToken: Guid.CreateVersion7(),
            ct: ct);

        DeliveryProcessor processor = CreateProcessor(factory);
        int processed = await processor.RunOnceAsync(ct);

        Assert.Equal(1, processed);
        Assert.Single(receiver.Requests);

        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        HookBastionDbContext db = scope.ServiceProvider.GetRequiredService<HookBastionDbContext>();
        DeliveryEntity delivery = await db.Deliveries.SingleAsync(d => d.Id == deliveryId, ct);
        Assert.Equal(DeliveryStatus.Succeeded, delivery.Status);
        Assert.Equal(2, delivery.AttemptCount);
    }

    [Fact]
    public async Task RunOnce_AttemptNoLongerFitsIntoLease_NotSent()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await postgres.ResetAsync();
        HookBastionFactory? running = null;
        await using TestReceiver receiver = await TestReceiver.StartAsync(ctx =>
        {
            // The first receiver takes so long that the lease (60 s) ends within the next attempt (10 s).
            running!.Time.Advance(TimeSpan.FromSeconds(51));
            ctx.Response.StatusCode = 200;
            return Task.CompletedTask;
        }, ct: ct);
        await using HookBastionFactory factory = CreateFactory(postgres.ConnectionString, receiver.Port);
        running = factory;
        factory.Dns.Map("hooks.test", IPAddress.Loopback);
        string url = $"http://hooks.test:{receiver.Port}/webhook";
        (_, _, Guid first) = await SeedDeliveryAsync(factory, url, InitialNow.AddMinutes(-2), ct: ct);
        (_, _, Guid second) = await SeedDeliveryAsync(factory, url, InitialNow.AddMinutes(-1), ct: ct);

        DeliveryProcessor processor = CreateProcessor(factory, new DeliveryOptions { MaxConcurrency = 1 });
        Assert.Equal(2, await processor.RunOnceAsync(ct));

        Assert.Single(receiver.Requests);
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        HookBastionDbContext db = scope.ServiceProvider.GetRequiredService<HookBastionDbContext>();
        Assert.Equal(DeliveryStatus.Succeeded, (await db.Deliveries.SingleAsync(d => d.Id == first, ct)).Status);
        Assert.Equal(DeliveryStatus.InFlight, (await db.Deliveries.SingleAsync(d => d.Id == second, ct)).Status);
    }

    [Fact]
    public async Task RunOnce_ExpiredLeaseAtMaxAttempts_DeadLettersWithoutSending()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await postgres.ResetAsync();
        await using TestReceiver receiver = await TestReceiver.StartAsync(ctx =>
        {
            ctx.Response.StatusCode = 200;
            return Task.CompletedTask;
        }, ct: ct);

        await using HookBastionFactory factory = CreateFactory(postgres.ConnectionString, receiver.Port);

        factory.Dns.Map("hooks.test", IPAddress.Loopback);
        (_, _, Guid deliveryId) = await SeedDeliveryAsync(
            factory,
            $"http://hooks.test:{receiver.Port}/webhook",
            InitialNow.AddMinutes(-5),
            status: DeliveryStatus.InFlight,
            attemptCount: 8,
            lockedUntil: InitialNow.AddSeconds(-1),
            lockToken: Guid.CreateVersion7(),
            ct: ct);

        DeliveryProcessor processor = CreateProcessor(factory);
        int processed = await processor.RunOnceAsync(ct);

        Assert.Equal(0, processed);
        Assert.Empty(receiver.Requests);

        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        HookBastionDbContext db = scope.ServiceProvider.GetRequiredService<HookBastionDbContext>();
        DeliveryEntity delivery = await db.Deliveries.SingleAsync(d => d.Id == deliveryId, ct);
        Assert.Equal(DeliveryStatus.DeadLettered, delivery.Status);
        Assert.Equal(8, delivery.AttemptCount);
        Assert.NotNull(delivery.CompletedAt);
        Assert.Null(delivery.LockedUntil);
        Assert.Null(delivery.LockToken);
        Assert.NotNull(delivery.LastError);
    }

    [Fact]
    public async Task RunOnce_StaleLockToken_WriteIgnored()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await postgres.ResetAsync();
        TaskCompletionSource requestArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource allowResponse = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await using TestReceiver receiver = await TestReceiver.StartAsync(async ctx =>
        {
            requestArrived.TrySetResult();
            await allowResponse.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
            ctx.Response.StatusCode = 200;
        }, ct: ct);

        await using HookBastionFactory factory = CreateFactory(postgres.ConnectionString, receiver.Port);

        factory.Dns.Map("hooks.test", IPAddress.Loopback);
        (_, _, Guid deliveryId) = await SeedDeliveryAsync(
            factory,
            $"http://hooks.test:{receiver.Port}/webhook",
            InitialNow,
            ct: ct);

        DeliveryProcessor processor = CreateProcessor(factory);
        Task<int> runTask = processor.RunOnceAsync(ct);

        Task completed = await Task.WhenAny(requestArrived.Task, runTask).WaitAsync(TimeSpan.FromSeconds(15), ct);
        if (completed == runTask)
        {
            int earlyResult = await runTask;
            Assert.Fail($"RunOnceAsync completed with {earlyResult} before the receiver received a request.");
        }

        await requestArrived.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);

        Guid stolenToken = Guid.CreateVersion7();
        await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
        {
            HookBastionDbContext db = scope.ServiceProvider.GetRequiredService<HookBastionDbContext>();
            await db.Deliveries
                .Where(d => d.Id == deliveryId)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.LockToken, stolenToken), ct);
        }

        allowResponse.TrySetResult();
        int processed = await runTask.WaitAsync(TimeSpan.FromSeconds(15), ct);
        Assert.Equal(1, processed);

        await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
        {
            HookBastionDbContext db = scope.ServiceProvider.GetRequiredService<HookBastionDbContext>();
            DeliveryEntity delivery = await db.Deliveries.SingleAsync(d => d.Id == deliveryId, ct);
            Assert.Equal(DeliveryStatus.InFlight, delivery.Status);
            Assert.Equal(stolenToken, delivery.LockToken);
            Assert.Empty(await db.DeliveryAttempts.Where(a => a.DeliveryId == deliveryId).ToListAsync(ct));
        }
    }

    [Fact]
    public async Task RunOnce_EndpointDeletedDuringAttempt_StaysCancelled()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await postgres.ResetAsync();
        TaskCompletionSource requestArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource allowResponse = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await using TestReceiver receiver = await TestReceiver.StartAsync(async ctx =>
        {
            requestArrived.TrySetResult();
            await allowResponse.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
            ctx.Response.StatusCode = 200;
        }, ct: ct);

        await using HookBastionFactory factory = CreateFactory(postgres.ConnectionString, receiver.Port);

        factory.Dns.Map("hooks.test", IPAddress.Loopback);
        (Guid endpointId, _, Guid deliveryId) = await SeedDeliveryAsync(
            factory,
            $"http://hooks.test:{receiver.Port}/webhook",
            InitialNow,
            ct: ct);

        DeliveryProcessor processor = CreateProcessor(factory);
        Task<int> runTask = processor.RunOnceAsync(ct);

        Task completed = await Task.WhenAny(requestArrived.Task, runTask).WaitAsync(TimeSpan.FromSeconds(15), ct);
        if (completed == runTask)
        {
            int earlyResult = await runTask;
            Assert.Fail($"RunOnceAsync completed with {earlyResult} before the receiver received a request.");
        }

        await requestArrived.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);

        await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
        {
            EndpointService endpointService = scope.ServiceProvider.GetRequiredService<EndpointService>();
            var deleted = await endpointService.DeleteAsync(endpointId, ct);
            Assert.True(deleted.IsSuccess);
        }

        allowResponse.TrySetResult();
        await runTask.WaitAsync(TimeSpan.FromSeconds(15), ct);

        await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
        {
            HookBastionDbContext db = scope.ServiceProvider.GetRequiredService<HookBastionDbContext>();
            DeliveryEntity delivery = await db.Deliveries.SingleAsync(d => d.Id == deliveryId, ct);
            Assert.Equal(DeliveryStatus.Cancelled, delivery.Status);
            Assert.Empty(await db.DeliveryAttempts.Where(a => a.DeliveryId == deliveryId).ToListAsync(ct));
        }
    }

    [Fact]
    public async Task RunOnce_OneSecretUndecryptable_OthersDelivered()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await postgres.ResetAsync();
        await using TestReceiver receiver = await TestReceiver.StartAsync(ctx =>
        {
            ctx.Response.StatusCode = 200;
            return Task.CompletedTask;
        }, ct: ct);

        await using HookBastionFactory factory = CreateFactory(postgres.ConnectionString, receiver.Port);

        factory.Dns.Map("hooks.test", IPAddress.Loopback);
        (_, _, Guid badDeliveryId) = await SeedDeliveryAsync(
            factory,
            $"http://hooks.test:{receiver.Port}/bad",
            InitialNow,
            secretOverride: "not-a-valid-protected-payload",
            ct: ct);

        (_, _, Guid goodDeliveryId) = await SeedDeliveryAsync(
            factory,
            $"http://hooks.test:{receiver.Port}/good",
            InitialNow,
            ct: ct);

        DeliveryProcessor processor = CreateProcessor(factory);
        int processed = await processor.RunOnceAsync(ct);

        Assert.Equal(2, processed);
        Assert.Single(receiver.Requests);

        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        HookBastionDbContext db = scope.ServiceProvider.GetRequiredService<HookBastionDbContext>();
        DeliveryEntity bad = await db.Deliveries.SingleAsync(d => d.Id == badDeliveryId, ct);
        DeliveryEntity good = await db.Deliveries.SingleAsync(d => d.Id == goodDeliveryId, ct);

        Assert.Equal(DeliveryStatus.InFlight, bad.Status);
        Assert.Equal(DeliveryStatus.Succeeded, good.Status);
    }

    [Fact]
    public async Task TwoProcessorsConcurrently_EachDeliveryAttemptedOnce()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await postgres.ResetAsync();
        ConcurrentBag<string> receivedPairs = [];
        await using TestReceiver receiver = await TestReceiver.StartAsync(ctx =>
        {
            string webhookId = ctx.Request.Headers["webhook-id"].ToString();
            string path = ctx.Request.Path.Value ?? string.Empty;
            receivedPairs.Add($"{webhookId}|{path}");
            ctx.Response.StatusCode = 200;
            return Task.CompletedTask;
        }, ct: ct);

        await using HookBastionFactory factory = CreateFactory(postgres.ConnectionString, receiver.Port);

        factory.Dns.Map("hooks.test", IPAddress.Loopback);

        await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
        {
            HookBastionDbContext db = scope.ServiceProvider.GetRequiredService<HookBastionDbContext>();
            SecretProtector protector = scope.ServiceProvider.GetRequiredService<SecretProtector>();

            ApiKey key = new()
            {
                Id = Guid.CreateVersion7(),
                KeyId = RandomNumberGenerator.GetHexString(8, lowercase: true),
                Name = "bulk-key",
                SecretSha256 = SHA256.HashData(RandomNumberGenerator.GetBytes(32)),
                Scopes = [KeyScope.Publish.ToString()],
                CreatedAt = InitialNow,
            };

            EndpointEntity endpoint = new()
            {
                Id = Guid.CreateVersion7(),
                Url = $"http://hooks.test:{receiver.Port}/bulk",
                EventTypes = OrderCreated,
                Enabled = true,
                SecretProtected = protector.Protect(EndpointSecret.Generate()),
                CreatedAt = InitialNow,
                UpdatedAt = InitialNow,
            };

            db.ApiKeys.Add(key);
            db.Endpoints.Add(endpoint);

            byte[] body = Encoding.UTF8.GetBytes("{\"event\":\"order.created\"}");
            byte[] sha = SHA256.HashData(body);

            for (int i = 0; i < 200; i++)
            {
                Message msg = new()
                {
                    Id = Guid.CreateVersion7(),
                    EventType = "order.created",
                    Body = body,
                    ApiKeyId = key.Id,
                    RequestSha256 = sha,
                    CreatedAt = InitialNow,
                };

                DeliveryEntity delivery = new()
                {
                    Id = Guid.CreateVersion7(),
                    MessageId = msg.Id,
                    EndpointId = endpoint.Id,
                    Status = DeliveryStatus.Pending,
                    AttemptCount = 0,
                    NextAttemptAt = InitialNow,
                    CreatedAt = InitialNow,
                };

                db.Messages.Add(msg);
                db.Deliveries.Add(delivery);
            }

            await db.SaveChangesAsync(ct);
        }

        DeliveryProcessor p1 = CreateProcessor(factory);
        DeliveryProcessor p2 = CreateProcessor(factory);

        static async Task DrainAsync(DeliveryProcessor processor, CancellationToken token)
        {
            while (await processor.RunOnceAsync(token) > 0)
            {
            }
        }

        using CancellationTokenSource drainCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        drainCts.CancelAfter(TimeSpan.FromSeconds(30));

        await Task.WhenAll(DrainAsync(p1, drainCts.Token), DrainAsync(p2, drainCts.Token));

        Assert.Equal(200, receiver.Requests.Count);
        Assert.Equal(200, receivedPairs.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task Replay_ThenRunOnce_Delivers()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await postgres.ResetAsync();
        int callCount = 0;
        await using TestReceiver receiver = await TestReceiver.StartAsync(ctx =>
        {
            int current = Interlocked.Increment(ref callCount);
            ctx.Response.StatusCode = current == 1 ? 400 : 200;
            return Task.CompletedTask;
        }, ct: ct);

        await using HookBastionFactory factory = CreateFactory(postgres.ConnectionString, receiver.Port);

        factory.Dns.Map("hooks.test", IPAddress.Loopback);
        (_, _, Guid deliveryId) = await SeedDeliveryAsync(
            factory,
            $"http://hooks.test:{receiver.Port}/webhook",
            InitialNow,
            ct: ct);

        DeliveryProcessor processor = CreateProcessor(factory);
        Assert.Equal(1, await processor.RunOnceAsync(ct));

        await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
        {
            DeliveryQueries queries = scope.ServiceProvider.GetRequiredService<DeliveryQueries>();
            var replay = await queries.ReplayAsync(deliveryId, ct);
            Assert.True(replay.IsSuccess);
        }

        Assert.Equal(1, await processor.RunOnceAsync(ct));

        await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
        {
            HookBastionDbContext db = scope.ServiceProvider.GetRequiredService<HookBastionDbContext>();
            DeliveryEntity delivery = await db.Deliveries.SingleAsync(d => d.Id == deliveryId, ct);
            Assert.Equal(DeliveryStatus.Succeeded, delivery.Status);
            Assert.Equal(1, delivery.ReplayCount);

            List<int> attemptNos = await db.DeliveryAttempts
                .Where(a => a.DeliveryId == deliveryId)
                .OrderBy(a => a.AttemptNo)
                .Select(a => a.AttemptNo)
                .ToListAsync(ct);

            Assert.Equal([1, 2], attemptNos);
        }
    }

    [Fact]
    public async Task Spans_PublishAndClaim_EmptyPollsNotRecorded()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await postgres.ResetAsync();
        ConcurrentQueue<(string Name, bool Recorded, System.Diagnostics.ActivityTraceId Trace)> spans = new();
        using System.Diagnostics.ActivityListener listener = new()
        {
            ShouldListenTo = source => source.Name is "HookBastion" or "SpanTest",
            Sample = (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) =>
                System.Diagnostics.ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a => spans.Enqueue((a.OperationName, a.Recorded, a.TraceId)),
        };
        System.Diagnostics.ActivitySource.AddActivityListener(listener);
        using System.Diagnostics.ActivitySource source = new("SpanTest");

        await using HookBastionFactory factory = CreateFactory(postgres.ConnectionString);
        factory.Dns.Map("hooks.test", IPAddress.Parse("10.0.0.5"));
        DeliveryProcessor processor = CreateProcessor(factory);

        // Other tests run at the same time: only spans of this test's own traces count.
        async Task<string[]> TraceAsync(Func<Task> work)
        {
            using System.Diagnostics.Activity root = source.StartActivity("root")!;
            await work();
            return spans.Where(s => s.Trace == root.TraceId).Select(s => $"{s.Name} {s.Recorded}").ToArray();
        }

        Assert.Equal(["delivery.claim False"], await TraceAsync(() => processor.RunOnceAsync(ct)));
        await SeedDeliveryAsync(factory, "http://hooks.test/webhook", InitialNow, ct: ct);
        Assert.Equal(
            ["delivery.claim True", "webhook.deliver True"],
            await TraceAsync(() => processor.RunOnceAsync(ct)));

        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        PublishService publish = scope.ServiceProvider.GetRequiredService<PublishService>();
        HookBastionDbContext db = scope.ServiceProvider.GetRequiredService<HookBastionDbContext>();
        Guid keyId = await db.ApiKeys.Select(k => k.Id).SingleAsync(ct);
        using System.Text.Json.JsonDocument payload = System.Text.Json.JsonDocument.Parse("{}");
        Assert.Equal(
            ["message.publish True"],
            await TraceAsync(() => publish.PublishAsync(keyId, null, "{}"u8.ToArray(), "order.created", payload.RootElement, ct)));
    }

    [Fact]
    public async Task Span_HasContractTagsOnly()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await postgres.ResetAsync();
        await using TestReceiver receiver = await TestReceiver.StartAsync(ctx =>
        {
            ctx.Response.StatusCode = 200;
            return Task.CompletedTask;
        }, ct: ct);

        await using HookBastionFactory factory = CreateFactory(postgres.ConnectionString, receiver.Port);

        factory.Dns.Map("hooks.test", IPAddress.Loopback);
        const string endpointPathAndQuery = "/secret-path?token=abc";
        await SeedDeliveryAsync(
            factory,
            $"http://hooks.test:{receiver.Port}{endpointPathAndQuery}",
            InitialNow,
            ct: ct);

        List<System.Diagnostics.Activity> captured = [];
        object gate = new();
        using System.Diagnostics.ActivityListener listener = new()
        {
            ShouldListenTo = source => source.Name == "HookBastion",
            Sample = (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) =>
                System.Diagnostics.ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (activity.OperationName == "webhook.deliver")
                {
                    lock (gate)
                    {
                        captured.Add(activity);
                    }
                }
            },
        };
        System.Diagnostics.ActivitySource.AddActivityListener(listener);

        DeliveryProcessor processor = CreateProcessor(factory);
        Assert.Equal(1, await processor.RunOnceAsync(ct));

        List<System.Diagnostics.Activity> matching;
        lock (gate)
        {
            matching = captured
                .Where(a => a.TagObjects.Any(t => t.Key == "server.port" && Equals(t.Value, receiver.Port)))
                .ToList();
        }

        System.Diagnostics.Activity span = Assert.Single(matching);
        string[] actualKeys = span.TagObjects.Select(t => t.Key).OrderBy(k => k, StringComparer.Ordinal).ToArray();
        string[] expectedKeys =
        [
            "hookbastion.attempt",
            "hookbastion.outcome",
            "http.response.status_code",
            "server.address",
            "server.port",
        ];
        Assert.Equal(expectedKeys, actualKeys);

        foreach (KeyValuePair<string, object?> tag in span.TagObjects)
        {
            string value = tag.Value?.ToString() ?? string.Empty;
            Assert.DoesNotContain("/secret-path", value, StringComparison.Ordinal);
            Assert.DoesNotContain("token=abc", value, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task DnsRebinding_EndpointAcceptedThenPrivate_DeadLetteredWithoutConnection()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await postgres.ResetAsync();

        int receiverRequests = 0;
        await using TestReceiver receiver = await TestReceiver.StartAsync(ctx =>
        {
            Interlocked.Increment(ref receiverRequests);
            ctx.Response.StatusCode = 200;
            return Task.CompletedTask;
        }, ct: ct);

        await using HookBastionFactory factory = CreateFactory(postgres.ConnectionString, receiver.Port);
        factory.Dns.MapSequence("rebind.test", [IPAddress.Loopback], [IPAddress.Parse("10.0.0.5")]);

        string rawKey = await TestKeys.CreateKeyAsync(factory, KeyScope.Admin);
        using HttpClient apiClient = factory.CreateClient();
        apiClient.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", rawKey);

        using HttpResponseMessage regResponse = await apiClient.PostAsJsonAsync(
            "/api/v1/endpoints",
            new { url = $"http://rebind.test:{receiver.Port}/hooks", eventTypes = OrderCreated },
            ct);
        Assert.Equal(HttpStatusCode.Created, regResponse.StatusCode);

        string publishKey = await TestKeys.CreateKeyAsync(factory, KeyScope.Publish);
        apiClient.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", publishKey);

        using HttpResponseMessage msgResponse = await apiClient.PostAsJsonAsync(
            "/api/v1/messages",
            new { eventType = "order.created", payload = new { ok = true } },
            ct);
        Assert.Equal(HttpStatusCode.Accepted, msgResponse.StatusCode);

        DeliveryProcessor processor = CreateProcessor(factory);
        await processor.RunOnceAsync(ct);

        await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
        {
            HookBastionDbContext db = scope.ServiceProvider.GetRequiredService<HookBastionDbContext>();
            DeliveryEntity delivery = await db.Deliveries.SingleAsync(ct);
            Assert.Equal(DeliveryStatus.DeadLettered, delivery.Status);

            DeliveryAttempt attempt = await db.DeliveryAttempts.SingleAsync(a => a.DeliveryId == delivery.Id, ct);
            Assert.Equal(AttemptOutcome.SsrfBlocked, attempt.Outcome);
        }

        Assert.Equal(0, Volatile.Read(ref receiverRequests));
    }
}
