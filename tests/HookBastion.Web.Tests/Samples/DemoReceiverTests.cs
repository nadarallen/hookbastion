using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HookBastion.Core.Keys;
using HookBastion.Core.Signing;
using HookBastion.Data;
using HookBastion.DemoReceiver;
using HookBastion.Web.Delivery;
using HookBastion.Web.Tests.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace HookBastion.Web.Tests.Samples;

public sealed class DemoReceiverTests
{
    [Fact]
    public async Task Receiver_ValidSignature_200()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string secret = CreateRuntimeSecret();
        FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero));
        await using RunningReceiver receiver = await RunningReceiver.StartAsync(secret, clock: clock, ct: ct);

        using HttpResponseMessage response = await receiver.PostSignedAsync(
            "msg_valid_1",
            clock.GetUtcNow(),
            """{"type":"order.created","data":{"id":"1"}}""",
            secret,
            ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Receiver_BadSignature_401()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string secret = CreateRuntimeSecret();
        string wrongSecret = CreateRuntimeSecret();
        FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero));
        await using RunningReceiver receiver = await RunningReceiver.StartAsync(secret, clock: clock, ct: ct);

        using HttpResponseMessage response = await receiver.PostSignedAsync(
            "msg_bad_sig",
            clock.GetUtcNow(),
            """{"type":"order.created","data":{}}""",
            wrongSecret,
            ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Receiver_OldTimestamp_401()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string secret = CreateRuntimeSecret();
        FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 29, 0, 10, 0, TimeSpan.Zero));
        await using RunningReceiver receiver = await RunningReceiver.StartAsync(secret, clock: clock, ct: ct);

        DateTimeOffset oldTimestamp = clock.GetUtcNow().AddMinutes(-6);
        using HttpResponseMessage response = await receiver.PostSignedAsync(
            "msg_old_ts",
            oldTimestamp,
            """{"type":"order.created","data":{}}""",
            secret,
            ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Receiver_Duplicate_200NotReprocessed()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string secret = CreateRuntimeSecret();
        FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero));
        await using RunningReceiver receiver = await RunningReceiver.StartAsync(secret, clock: clock, ct: ct);

        using HttpResponseMessage first = await receiver.PostSignedAsync(
            "msg_dup_1",
            clock.GetUtcNow(),
            """{"type":"order.created","data":{}}""",
            secret,
            ct);
        using HttpResponseMessage second = await receiver.PostSignedAsync(
            "msg_dup_1",
            clock.GetUtcNow(),
            """{"type":"order.created","data":{}}""",
            secret,
            ct);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Single(receiver.Logs, l => l.Contains("msg_dup_1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Receiver_FailFirst2_ThirdSucceeds()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string secret = CreateRuntimeSecret();
        FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero));
        await using RunningReceiver receiver = await RunningReceiver.StartAsync(
            secret,
            failFirst: 2,
            clock: clock,
            ct: ct);

        using HttpResponseMessage first = await receiver.PostSignedAsync(
            "msg_fail_1",
            clock.GetUtcNow(),
            """{"type":"order.created","data":{}}""",
            secret,
            ct);
        using HttpResponseMessage second = await receiver.PostSignedAsync(
            "msg_fail_1",
            clock.GetUtcNow(),
            """{"type":"order.created","data":{}}""",
            secret,
            ct);
        using HttpResponseMessage third = await receiver.PostSignedAsync(
            "msg_fail_1",
            clock.GetUtcNow(),
            """{"type":"order.created","data":{}}""",
            secret,
            ct);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, first.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, second.StatusCode);
        Assert.Equal(HttpStatusCode.OK, third.StatusCode);
        Assert.Single(receiver.Logs, l => l.Contains("msg_fail_1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Receiver_Reject_400()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string secret = CreateRuntimeSecret();
        await using RunningReceiver receiver = await RunningReceiver.StartAsync(secret, ct: ct);

        using HttpResponseMessage response = await receiver.Client.PostAsync("/webhooks/reject", null, ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Receiver_SecretNeverLogged()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string secret = CreateRuntimeSecret();
        FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero));
        await using RunningReceiver receiver = await RunningReceiver.StartAsync(secret, clock: clock, ct: ct);

        using HttpResponseMessage response = await receiver.PostSignedAsync(
            "msg_log_check",
            clock.GetUtcNow(),
            """{"type":"order.created","data":{"sensitive":"body-marker"}}""",
            secret,
            ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain(receiver.Logs, line => line.Contains(secret, StringComparison.Ordinal));
        Assert.DoesNotContain(receiver.Logs, line => line.Contains("body-marker", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Receiver_ParallelDuplicates_ProcessedOnce()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string secret = CreateRuntimeSecret();
        FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero));
        await using RunningReceiver receiver = await RunningReceiver.StartAsync(secret, clock: clock, ct: ct);

        Task<HttpResponseMessage>[] tasks = Enumerable.Range(0, 8)
            .Select(_ => receiver.PostSignedAsync(
                "msg_parallel_1",
                clock.GetUtcNow(),
                """{"type":"order.created","data":{}}""",
                secret,
                ct))
            .ToArray();

        HttpResponseMessage[] responses = await Task.WhenAll(tasks);
        foreach (HttpResponseMessage response in responses)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            response.Dispose();
        }

        Assert.Single(receiver.Logs, l => l.Contains("msg_parallel_1", StringComparison.Ordinal));
    }

    [Fact]
    public void ReceiverState_BoundsAttemptsAndProcessed_ToTenThousand()
    {
        ReceiverState state = new(failFirst: 1);

        for (int i = 0; i < 10_005; i++)
        {
            string id = $"msg_{i}";
            Assert.Equal(ReceiverOutcome.FailTransient, state.Evaluate(id));
            Assert.Equal(ReceiverOutcome.Process, state.Evaluate(id));
        }

        Assert.Equal(10_000, state.AttemptCount);
        Assert.Equal(10_000, state.ProcessedCount);
    }

    [Fact]
    public void Receiver_MalformedSecret_ThrowsWithoutSecretValue()
    {
        string badSecret = "not_a_valid_secret_value";
        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() =>
            DemoReceiverApp.Build([], builder =>
            {
                builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Receiver:Secret"] = badSecret
                });
            }));

        Assert.DoesNotContain(badSecret, ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void Receiver_MissingOrBothSecretSettings_Throws(bool setSecret, bool setSecretFile)
    {
        Dictionary<string, string?> config = new();
        if (setSecret)
        {
            config["Receiver:Secret"] = CreateRuntimeSecret();
        }

        if (setSecretFile)
        {
            config["Receiver:SecretFile"] = "unused-path.txt";
        }

        Assert.Throws<InvalidOperationException>(() =>
            DemoReceiverApp.Build([], builder => builder.Configuration.AddInMemoryCollection(config)));
    }

    [Fact]
    public async Task Receiver_SecretFileWithTrailingNewline_Succeeds()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string secret = CreateRuntimeSecret();
        string tempFile = Path.Combine(Path.GetTempPath(), $"hb-secret-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(tempFile, secret + "\n", ct);

        try
        {
            FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero));
            WebApplication app = DemoReceiverApp.Build([], builder =>
            {
                builder.WebHost.UseUrls("http://127.0.0.1:0");
                builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Receiver:SecretFile"] = tempFile
                });
                builder.Logging.ClearProviders();
                builder.Services.AddSingleton<TimeProvider>(clock);
            });

            await app.StartAsync(ct);
            try
            {
                IServerAddressesFeature addresses = app.Services.GetRequiredService<IServer>()
                    .Features.Get<IServerAddressesFeature>()!;
                using HttpClient client = new() { BaseAddress = new Uri(addresses.Addresses.Single()) };

                byte[] bodyBytes = Encoding.UTF8.GetBytes("""{"type":"order.created","data":{}}""");
                long unixSeconds = clock.GetUtcNow().ToUnixTimeSeconds();
                byte[] secretBytes = EndpointSecret.Decode(secret);
                string signature = WebhookSigner.Sign(secretBytes, "msg_file_1", unixSeconds, bodyBytes);

                using HttpRequestMessage request = new(HttpMethod.Post, "/webhooks");
                request.Content = new ByteArrayContent(bodyBytes);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                request.Headers.Add("webhook-id", "msg_file_1");
                request.Headers.Add("webhook-timestamp", unixSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
                request.Headers.Add("webhook-signature", signature);

                using HttpResponseMessage response = await client.SendAsync(request, ct);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }
            finally
            {
                await app.DisposeAsync();
            }
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    internal static string CreateRuntimeSecret()
    {
        byte[] bytes = RandomNumberGenerator.GetBytes(32);
        return $"whsec_{Convert.ToBase64String(bytes)}";
    }

    internal sealed class RunningReceiver : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly ListLoggerProvider _logProvider;

        private RunningReceiver(WebApplication app, HttpClient client, Uri baseAddress, ListLoggerProvider logProvider)
        {
            _app = app;
            Client = client;
            BaseAddress = baseAddress;
            _logProvider = logProvider;
        }

        public HttpClient Client { get; }
        public Uri BaseAddress { get; }
        public IReadOnlyCollection<string> Logs => _logProvider.Lines;

        public static async Task<RunningReceiver> StartAsync(
            string secret,
            int failFirst = 0,
            TimeProvider? clock = null,
            int? port = null,
            CancellationToken ct = default)
        {
            ListLoggerProvider logProvider = new();
            string url = $"http://127.0.0.1:{port ?? 0}";
            WebApplication app = DemoReceiverApp.Build(
                Array.Empty<string>(),
                builder =>
                {
                    builder.WebHost.UseUrls(url);
                    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["Receiver:Secret"] = secret,
                        ["Receiver:FailFirst"] = failFirst.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    });
                    builder.Logging.ClearProviders();
                    builder.Logging.AddProvider(logProvider);
                    if (clock is not null)
                    {
                        builder.Services.AddSingleton(clock);
                    }
                });

            await app.StartAsync(ct);
            IServerAddressesFeature addresses = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!;
            Uri baseAddress = new(addresses.Addresses.Single());
            HttpClient client = new() { BaseAddress = baseAddress };
            return new RunningReceiver(app, client, baseAddress, logProvider);
        }

        public async Task<HttpResponseMessage> PostSignedAsync(
            string webhookId,
            DateTimeOffset timestamp,
            string jsonBody,
            string secret,
            CancellationToken ct)
        {
            byte[] bodyBytes = Encoding.UTF8.GetBytes(jsonBody);
            long unixSeconds = timestamp.ToUnixTimeSeconds();
            byte[] secretBytes = Convert.FromBase64String(
                secret.StartsWith("whsec_", StringComparison.Ordinal) ? secret[6..] : secret);
            string signature = WebhookSigner.Sign(secretBytes, webhookId, unixSeconds, bodyBytes);

            using HttpRequestMessage request = new(HttpMethod.Post, "/webhooks");
            request.Content = new ByteArrayContent(bodyBytes);
            request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            request.Headers.Add("webhook-id", webhookId);
            request.Headers.Add("webhook-timestamp", unixSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
            request.Headers.Add("webhook-signature", signature);

            return await Client.SendAsync(request, ct);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.DisposeAsync();
        }
    }

    private sealed class ListLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => new ListLogger(Lines);

        public void Dispose()
        {
        }

        private sealed class ListLogger(ConcurrentQueue<string> lines) : ILogger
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
                lines.Enqueue(formatter(state, exception));
            }
        }
    }
}

[Collection(PostgresGroup.Name)]
[Trait("Category", "Integration")]
public sealed class DemoReceiverIntegrationTests(PostgresFixture postgres) : IAsyncLifetime
{
    private static readonly string[] OrderCreatedEventTypes = ["order.created"];

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task Hookbastion_ToDemoReceiver_EndToEnd()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await postgres.ResetAsync();

        int port;
        using (TcpListener listener = new(IPAddress.Loopback, 0))
        {
            listener.Start();
            port = ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        Dictionary<string, string> settings = new()
        {
            ["Ssrf:AllowHttp"] = "true",
            ["Ssrf:AllowedCidrs:0"] = "127.0.0.1/32",
            ["Ssrf:AllowedPorts:0"] = port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["Delivery:WorkerEnabled"] = "false",
        };

        await using HookBastionFactory factory = new(postgres.ConnectionString, settings, useSystemTime: true);
        string apiKey = await factory.CreateKeyAsync(KeyScope.Publish | KeyScope.Admin);
        using HttpClient apiClient = factory.CreateClient();
        apiClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        using HttpResponseMessage createResponse = await apiClient.PostAsJsonAsync(
            "/api/v1/endpoints",
            new { url = $"http://127.0.0.1:{port}/webhooks", eventTypes = OrderCreatedEventTypes },
            ct);
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);

        using JsonDocument created = JsonDocument.Parse(await createResponse.Content.ReadAsStringAsync(ct));
        string receiverSecret = created.RootElement.GetProperty("secret").GetString()!;

        await using DemoReceiverTests.RunningReceiver receiver =
            await DemoReceiverTests.RunningReceiver.StartAsync(receiverSecret, port: port, ct: ct);

        using HttpResponseMessage publishResponse = await apiClient.PostAsJsonAsync(
            "/api/v1/messages",
            new { eventType = "order.created", payload = new { orderId = "ord_123" } },
            ct);
        Assert.Equal(HttpStatusCode.Accepted, publishResponse.StatusCode);

        using IServiceScope scope = factory.Services.CreateScope();
        DeliveryProcessor processor = scope.ServiceProvider.GetRequiredService<DeliveryProcessor>();
        int processed = await processor.RunOnceAsync(ct);

        Assert.Equal(1, processed);
        Assert.Contains(receiver.Logs, line => line.Contains("order.created", StringComparison.Ordinal));

        HookBastionDbContext db = scope.ServiceProvider.GetRequiredService<HookBastionDbContext>();
        int succeeded = await db.DeliveryAttempts.CountAsync(a => a.HttpStatus == 200, ct);
        Assert.Equal(1, succeeded);
    }
}
