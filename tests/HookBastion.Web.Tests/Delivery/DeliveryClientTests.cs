using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using HookBastion.Core.Delivery;
using HookBastion.Core.Keys;
using HookBastion.Core.Signing;
using HookBastion.Core.Ssrf;
using HookBastion.Web.Delivery;
using HookBastion.Web.Tests.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace HookBastion.Web.Tests.Delivery;

public sealed class DeliveryClientTests
{
    private static readonly IPAddress PublicIp = IPAddress.Parse("93.184.216.34");
    private static readonly string[] OrderCreated = ["order.created"];

    [Fact]
    public async Task Send_Success_SignatureVerifiesAtReceiver()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestReceiver receiver = await TestReceiver.StartAsync(async ctx =>
        {
            ctx.Response.StatusCode = 200;
            await ctx.Response.WriteAsync("ok", ct);
        }, ct: ct);

        FakeDnsResolver dns = new();
        dns.Map("receiver.test", IPAddress.Loopback);
        FakeTimeProvider time = new(new DateTimeOffset(2026, 2, 1, 12, 0, 0, TimeSpan.Zero));
        using ServiceProvider sp = BuildServices(dns, receiver.Port, time: time);
        DeliveryClient client = sp.GetRequiredService<DeliveryClient>();

        byte[] secret = RandomNumberGenerator.GetBytes(32);
        byte[] body = Encoding.UTF8.GetBytes("{\"type\":\"order.created\"}");
        string messageId = Guid.CreateVersion7().ToString("N");

        DeliveryAttemptResult result = await client.SendAsync(
            $"http://receiver.test:{receiver.Port}/hooks",
            secret,
            messageId,
            body,
            ct);

        Assert.Equal(AttemptOutcome.Success, result.Outcome);
        Assert.False(result.Retryable);
        Assert.Equal(200, result.HttpStatus);
        Assert.Equal("ok", result.ResponseSnippet);
        Assert.Single(receiver.Requests);

        ReceivedRequest req = receiver.Requests[0];
        Assert.Equal("POST", req.Method);
        Assert.Equal(messageId, req.Headers["webhook-id"]);
        Assert.True(long.TryParse(req.Headers["webhook-timestamp"], out long ts));
        Assert.Equal(time.GetUtcNow().ToUnixTimeSeconds(), ts);

        VerifyResult verify = WebhookVerifier.Verify(
            "whsec_" + Convert.ToBase64String(secret),
            req.Headers,
            req.Body,
            time.GetUtcNow(),
            TimeSpan.FromMinutes(5));
        Assert.True(verify.IsValid);
    }

    [Fact]
    public async Task Send_HostHeaderIsHostname_ConnectionUsesPinnedIp()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestReceiver receiver = await TestReceiver.StartAsync(async ctx =>
        {
            ctx.Response.StatusCode = 200;
            await ctx.Response.WriteAsync("ok", ct);
        }, ct: ct);

        FakeDnsResolver dns = new();
        dns.Map("receiver.test", IPAddress.Loopback);
        using ServiceProvider sp = BuildServices(dns, receiver.Port);
        DeliveryClient client = sp.GetRequiredService<DeliveryClient>();

        DeliveryAttemptResult result = await client.SendAsync(
            $"http://receiver.test:{receiver.Port}/hooks",
            RandomNumberGenerator.GetBytes(32),
            "msg_1",
            "{}"u8.ToArray(),
            ct);

        Assert.Equal(AttemptOutcome.Success, result.Outcome);
        Assert.Equal("127.0.0.1", result.ResolvedIp);
        Assert.Equal($"receiver.test:{receiver.Port}", receiver.Requests[0].Headers["Host"]);
    }

    [Fact]
    public async Task Send_HostResolvesToBlocked_SsrfBlockedNoConnection()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestReceiver receiver = await TestReceiver.StartAsync(_ => Task.CompletedTask, ct: ct);

        FakeDnsResolver dns = new();
        dns.Map("blocked.test", IPAddress.Parse("10.0.0.5"));
        using ServiceProvider sp = BuildServices(dns, receiver.Port);
        DeliveryClient client = sp.GetRequiredService<DeliveryClient>();

        DeliveryAttemptResult result = await client.SendAsync(
            $"http://blocked.test:{receiver.Port}/hooks",
            RandomNumberGenerator.GetBytes(32),
            "msg_2",
            "{}"u8.ToArray(),
            ct);

        Assert.Equal(AttemptOutcome.SsrfBlocked, result.Outcome);
        Assert.False(result.Retryable);
        Assert.Equal(0, receiver.RequestCount);
    }

    [Fact]
    public async Task Send_DnsRebinding_SecondResolutionPrivate_Blocked()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeDnsResolver dns = new();
        dns.MapSequence("rebind.test", [IPAddress.Loopback], [IPAddress.Parse("10.0.0.5")]);
        using ServiceProvider sp = BuildServices(dns, 8080);
        IpPolicy ipPolicy = sp.GetRequiredService<IpPolicy>();
        IReadOnlyList<IPAddress> first = await dns.ResolveAsync("rebind.test", ct);
        Assert.True(ipPolicy.Evaluate(first[0]).Allowed);

        DeliveryClient client = sp.GetRequiredService<DeliveryClient>();
        DeliveryAttemptResult result = await client.SendAsync(
            "http://rebind.test:8080/hooks",
            RandomNumberGenerator.GetBytes(32),
            "msg_rebind",
            "{}"u8.ToArray(),
            ct);
        Assert.Equal(AttemptOutcome.SsrfBlocked, result.Outcome);
    }

    [Fact]
    public async Task Send_TwiceToSameHost_ResolvesAndChecksEachTime()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int requests = 0;
        await using TestReceiver receiver = await TestReceiver.StartAsync(ctx =>
        {
            Interlocked.Increment(ref requests);
            ctx.Response.StatusCode = 200;
            return Task.CompletedTask;
        }, ct: ct);

        FakeDnsResolver dns = new();
        dns.MapSequence("rebind.test", [IPAddress.Loopback], [IPAddress.Parse("10.0.0.5")]);
        using ServiceProvider sp = BuildServices(dns, receiver.Port);
        DeliveryClient client = sp.GetRequiredService<DeliveryClient>();

        DeliveryAttemptResult first = await client.SendAsync(
            $"http://rebind.test:{receiver.Port}/hook",
            RandomNumberGenerator.GetBytes(32),
            "msg_twice_1",
            "{}"u8.ToArray(),
            ct);

        Assert.Equal(AttemptOutcome.Success, first.Outcome);
        Assert.Equal("127.0.0.1", first.ResolvedIp);

        DeliveryAttemptResult second = await client.SendAsync(
            $"http://rebind.test:{receiver.Port}/hook",
            RandomNumberGenerator.GetBytes(32),
            "msg_twice_2",
            "{}"u8.ToArray(),
            ct);

        Assert.Equal(AttemptOutcome.SsrfBlocked, second.Outcome);
        Assert.Equal(1, Volatile.Read(ref requests));
    }

    [Fact]
    public async Task Send_MixedAnswer_Blocked()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeDnsResolver dns = new();
        dns.Map("mixed.test", PublicIp, IPAddress.Parse("192.168.1.10"));
        using ServiceProvider sp = BuildServices(dns, 8080);
        DeliveryClient client = sp.GetRequiredService<DeliveryClient>();

        DeliveryAttemptResult result = await client.SendAsync(
            "http://mixed.test:8080/hooks",
            RandomNumberGenerator.GetBytes(32),
            "msg_3",
            "{}"u8.ToArray(),
            ct);

        Assert.Equal(AttemptOutcome.SsrfBlocked, result.Outcome);
        Assert.False(result.Retryable);
    }

    [Fact]
    public async Task Send_307ToAllowedPath_Followed()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestReceiver receiver = await TestReceiver.StartAsync(async ctx =>
        {
            if (ctx.Request.Path == "/start")
            {
                ctx.Response.StatusCode = 307;
                ctx.Response.Headers.Location = $"http://receiver.test:{ctx.Connection.LocalPort}/final";
                return;
            }

            ctx.Response.StatusCode = 200;
            await ctx.Response.WriteAsync("arrived", ct);
        }, ct: ct);

        FakeDnsResolver dns = new();
        dns.Map("receiver.test", IPAddress.Loopback);
        using ServiceProvider sp = BuildServices(dns, receiver.Port);
        DeliveryClient client = sp.GetRequiredService<DeliveryClient>();

        DeliveryAttemptResult result = await client.SendAsync(
            $"http://receiver.test:{receiver.Port}/start",
            RandomNumberGenerator.GetBytes(32),
            "msg_4",
            "{}"u8.ToArray(),
            ct);

        Assert.Equal(AttemptOutcome.Success, result.Outcome);
        Assert.Equal(1, result.RedirectHops);
        Assert.Equal("arrived", result.ResponseSnippet);
        Assert.Equal(2, receiver.RequestCount);
    }

    [Fact]
    public async Task Send_307ToMetadata_SsrfBlocked()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestReceiver receiver = await TestReceiver.StartAsync(ctx =>
        {
            ctx.Response.StatusCode = 307;
            ctx.Response.Headers.Location = "http://169.254.169.254/latest/meta-data/";
            return Task.CompletedTask;
        }, ct: ct);

        FakeDnsResolver dns = new();
        dns.Map("receiver.test", IPAddress.Loopback);
        using ServiceProvider sp = BuildServices(dns, receiver.Port);
        DeliveryClient client = sp.GetRequiredService<DeliveryClient>();

        DeliveryAttemptResult result = await client.SendAsync(
            $"http://receiver.test:{receiver.Port}/start",
            RandomNumberGenerator.GetBytes(32),
            "msg_5",
            "{}"u8.ToArray(),
            ct);

        Assert.Equal(AttemptOutcome.SsrfBlocked, result.Outcome);
        Assert.False(result.Retryable);
    }

    [Fact]
    public async Task Send_307ToIpv4MappedLoopbackNotAllowlisted_Blocked()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestReceiver receiver = await TestReceiver.StartAsync(ctx =>
        {
            ctx.Response.StatusCode = 307;
            ctx.Response.Headers.Location = $"http://[::ffff:127.0.0.2]:{ctx.Connection.LocalPort}/hooks";
            return Task.CompletedTask;
        }, ct: ct);

        FakeDnsResolver dns = new();
        dns.Map("receiver.test", IPAddress.Loopback);
        using ServiceProvider sp = BuildServices(dns, receiver.Port);
        DeliveryClient client = sp.GetRequiredService<DeliveryClient>();

        DeliveryAttemptResult result = await client.SendAsync(
            $"http://receiver.test:{receiver.Port}/start",
            RandomNumberGenerator.GetBytes(32),
            "msg_6",
            "{}"u8.ToArray(),
            ct);

        Assert.Equal(AttemptOutcome.SsrfBlocked, result.Outcome);
        Assert.False(result.Retryable);
    }

    [Fact]
    public async Task Send_302_RedirectRejected()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestReceiver receiver = await TestReceiver.StartAsync(ctx =>
        {
            ctx.Response.StatusCode = 302;
            ctx.Response.Headers.Location = "/other";
            return Task.CompletedTask;
        }, ct: ct);

        FakeDnsResolver dns = new();
        dns.Map("receiver.test", IPAddress.Loopback);
        using ServiceProvider sp = BuildServices(dns, receiver.Port);
        DeliveryClient client = sp.GetRequiredService<DeliveryClient>();

        DeliveryAttemptResult result = await client.SendAsync(
            $"http://receiver.test:{receiver.Port}/start",
            RandomNumberGenerator.GetBytes(32),
            "msg_7",
            "{}"u8.ToArray(),
            ct);

        Assert.Equal(AttemptOutcome.RedirectRejected, result.Outcome);
        Assert.False(result.Retryable);
        Assert.Equal(302, result.HttpStatus);
    }

    [Fact]
    public async Task Send_FourRedirects_RedirectRejected()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestReceiver receiver = await TestReceiver.StartAsync(ctx =>
        {
            ctx.Response.StatusCode = 307;
            ctx.Response.Headers.Location = "/hop";
            return Task.CompletedTask;
        }, ct: ct);

        FakeDnsResolver dns = new();
        dns.Map("receiver.test", IPAddress.Loopback);
        using ServiceProvider sp = BuildServices(dns, receiver.Port);
        DeliveryClient client = sp.GetRequiredService<DeliveryClient>();

        DeliveryAttemptResult result = await client.SendAsync(
            $"http://receiver.test:{receiver.Port}/hop",
            RandomNumberGenerator.GetBytes(32),
            "msg_8",
            "{}"u8.ToArray(),
            ct);

        Assert.Equal(AttemptOutcome.RedirectRejected, result.Outcome);
        Assert.False(result.Retryable);
        Assert.Equal(3, result.RedirectHops);
        Assert.Equal(4, receiver.RequestCount);
    }

    [Fact]
    public async Task Send_SlowReceiver_TimeoutAfter10s()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestReceiver receiver = await TestReceiver.StartAsync(async ctx =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ctx.RequestAborted);
        }, ct: ct);

        FakeDnsResolver dns = new();
        dns.Map("receiver.test", IPAddress.Loopback);
        using ServiceProvider sp = BuildServices(
            dns,
            receiver.Port,
            attemptTimeout: TimeSpan.FromMilliseconds(500));
        DeliveryClient client = sp.GetRequiredService<DeliveryClient>();

        DeliveryAttemptResult result = await client.SendAsync(
            $"http://receiver.test:{receiver.Port}/slow",
            RandomNumberGenerator.GetBytes(32),
            "msg_9",
            "{}"u8.ToArray(),
            ct);

        Assert.Equal(AttemptOutcome.Timeout, result.Outcome);
        Assert.True(result.Retryable);
    }

    [Fact]
    public async Task Send_HugeBody_SnippetCapped1KiB()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string huge = new('a', 10_000);
        await using TestReceiver receiver = await TestReceiver.StartAsync(async ctx =>
        {
            ctx.Response.StatusCode = 200;
            await ctx.Response.WriteAsync(huge, ct);
        }, ct: ct);

        FakeDnsResolver dns = new();
        dns.Map("receiver.test", IPAddress.Loopback);
        using ServiceProvider sp = BuildServices(dns, receiver.Port);
        DeliveryClient client = sp.GetRequiredService<DeliveryClient>();

        DeliveryAttemptResult result = await client.SendAsync(
            $"http://receiver.test:{receiver.Port}/huge",
            RandomNumberGenerator.GetBytes(32),
            "msg_10",
            "{}"u8.ToArray(),
            ct);

        Assert.Equal(AttemptOutcome.Success, result.Outcome);
        Assert.NotNull(result.ResponseSnippet);
        Assert.True(Encoding.UTF8.GetByteCount(result.ResponseSnippet) <= 1024);
    }

    [Fact]
    public async Task Send_ControlCharsInBody_SnippetSanitised()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestReceiver receiver = await TestReceiver.StartAsync(async ctx =>
        {
            ctx.Response.StatusCode = 200;
            await ctx.Response.WriteAsync("hello\0\u001b\r\n\tworld\u202E\u0085\u009F\u061C\u200E\u200F", ct);
        }, ct: ct);

        FakeDnsResolver dns = new();
        dns.Map("receiver.test", IPAddress.Loopback);
        using ServiceProvider sp = BuildServices(dns, receiver.Port);
        DeliveryClient client = sp.GetRequiredService<DeliveryClient>();

        DeliveryAttemptResult result = await client.SendAsync(
            $"http://receiver.test:{receiver.Port}/ctrl",
            RandomNumberGenerator.GetBytes(32),
            "msg_11",
            "{}"u8.ToArray(),
            ct);

        Assert.Equal(AttemptOutcome.Success, result.Outcome);
        Assert.Equal("hello     world      ", result.ResponseSnippet);
    }

    [Fact]
    public void DeliveryHandler_KeepsItsSafetySettings()
    {
        // Checked on the handler that is really built: proxy variables are read once per process,
        // so a test that sets one proves nothing.
        using ServiceProvider sp = BuildServices(new FakeDnsResolver(), 8080);
        HttpMessageHandler handler = sp.GetRequiredService<IHttpMessageHandlerFactory>()
            .CreateHandler(DeliveryClient.HttpClientName);
        while (handler is DelegatingHandler { InnerHandler: { } inner })
        {
            handler = inner;
        }

        SocketsHttpHandler sockets = Assert.IsType<SocketsHttpHandler>(handler);
        Assert.False(sockets.UseProxy);
        Assert.False(sockets.AllowAutoRedirect);
        Assert.False(sockets.UseCookies);
        Assert.NotNull(sockets.ConnectCallback);
        Assert.Null(sockets.ActivityHeadersPropagator);
        Assert.Equal(DecompressionMethods.None, sockets.AutomaticDecompression);
        Assert.Equal(TimeSpan.FromSeconds(5), sockets.ConnectTimeout);
        Assert.Equal(16, sockets.MaxResponseHeadersLength);
    }

    [Fact]
    public async Task Send_ResponseHeadersOver16KiB_FailsWithoutReadingThem()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestReceiver receiver = await TestReceiver.StartAsync(ctx =>
        {
            ctx.Response.StatusCode = 200;
            ctx.Response.Headers["X-Filler"] = new string('a', 17 * 1024);
            return Task.CompletedTask;
        }, ct: ct);
        FakeDnsResolver dns = new();
        dns.Map("receiver.test", IPAddress.Loopback);
        using ServiceProvider sp = BuildServices(dns, receiver.Port);

        DeliveryAttemptResult result = await sp.GetRequiredService<DeliveryClient>().SendAsync(
            $"http://receiver.test:{receiver.Port}/big",
            RandomNumberGenerator.GetBytes(32),
            "msg_headers",
            "{}"u8.ToArray(),
            ct);

        Assert.NotEqual(AttemptOutcome.Success, result.Outcome);
        Assert.Null(result.HttpStatus);
    }

    [Theory]
    [InlineData("http://0x7f000001:{0}/x", "ambiguous-numeric-host")]
    [InlineData("http://2130706433:{0}/x", "ambiguous-numeric-host")]
    [InlineData("//0x7f000001:{0}/x", "ambiguous-numeric-host")]
    [InlineData("/\\receiver.test:{0}/x", "url-invalid-chars")]
    [InlineData("http://user@receiver.test:{0}/x", "userinfo-not-allowed")]
    public async Task Send_307ToDisguisedHost_SsrfBlocked(string location, string reason)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestReceiver receiver = await TestReceiver.StartAsync(ctx =>
        {
            ctx.Response.StatusCode = 307;
            ctx.Response.Headers.Location = location.Replace(
                "{0}", ctx.Connection.LocalPort.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
            return Task.CompletedTask;
        }, ct: ct);
        FakeDnsResolver dns = new();
        dns.Map("receiver.test", IPAddress.Loopback);
        using ServiceProvider sp = BuildServices(dns, receiver.Port);

        DeliveryAttemptResult result = await sp.GetRequiredService<DeliveryClient>().SendAsync(
            $"http://receiver.test:{receiver.Port}/start",
            RandomNumberGenerator.GetBytes(32),
            "msg_disguised",
            "{}"u8.ToArray(),
            ct);

        Assert.Equal(AttemptOutcome.SsrfBlocked, result.Outcome);
        Assert.Equal(reason, result.SsrfReason);
        Assert.Equal(1, receiver.RequestCount);
    }

    [Theory]
    [InlineData("/final?a=1")]
    [InlineData("final?a=1")]
    [InlineData("//receiver.test:{0}/final?a=1")]
    public async Task Send_307RelativeLocation_Followed(string location)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestReceiver receiver = await TestReceiver.StartAsync(ctx =>
        {
            bool final = ctx.Request.Path == "/final" && ctx.Request.QueryString.Value == "?a=1";
            ctx.Response.StatusCode = final ? 200 : 307;
            if (!final)
            {
                ctx.Response.Headers.Location = location.Replace(
                    "{0}", ctx.Connection.LocalPort.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
            }

            return Task.CompletedTask;
        }, ct: ct);
        FakeDnsResolver dns = new();
        dns.Map("receiver.test", IPAddress.Loopback);
        using ServiceProvider sp = BuildServices(dns, receiver.Port);

        DeliveryAttemptResult result = await sp.GetRequiredService<DeliveryClient>().SendAsync(
            $"http://receiver.test:{receiver.Port}/start",
            RandomNumberGenerator.GetBytes(32),
            "msg_relative",
            "{}"u8.ToArray(),
            ct);

        Assert.Equal(AttemptOutcome.Success, result.Outcome);
        Assert.Equal(1, result.RedirectHops);
    }

    [Fact]
    public void DeliveryOptions_LeaseTooShortForABatch_Rejected()
    {
        new DeliveryOptions().Validate();
        new DeliveryOptions { BatchSize = 40 }.Validate();
        Assert.Throws<InvalidOperationException>(() => new DeliveryOptions { BatchSize = 41 }.Validate());
        Assert.Throws<InvalidOperationException>(() => new DeliveryOptions { MaxConcurrency = 1 }.Validate());
    }

    [Fact]
    public async Task Logs_NeverContainPathQueryOrSecret()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestReceiver receiver = await TestReceiver.StartAsync(async ctx =>
        {
            ctx.Response.StatusCode = 200;
            await ctx.Response.WriteAsync("ok", ct);
        }, ct: ct);

        FakeDnsResolver dns = new();
        dns.Map("receiver.test", IPAddress.Loopback);
        ListLoggerProvider logProvider = new();
        using ServiceProvider sp = BuildServices(dns, receiver.Port, logProvider: logProvider);
        DeliveryClient client = sp.GetRequiredService<DeliveryClient>();

        byte[] secret = RandomNumberGenerator.GetBytes(32);
        string secretBase64 = Convert.ToBase64String(secret);
        DeliveryAttemptResult result = await client.SendAsync(
            $"http://receiver.test:{receiver.Port}/secret-path?token=s3cr3t",
            secret,
            "msg_13",
            "{\"secretBody\":\"topsecret\"}"u8.ToArray(),
            ct);

        Assert.Equal(AttemptOutcome.Success, result.Outcome);
        string allLogs = string.Join('\n', logProvider.Messages);
        Assert.DoesNotContain("secret-path", allLogs, StringComparison.Ordinal);
        Assert.DoesNotContain("s3cr3t", allLogs, StringComparison.Ordinal);
        Assert.DoesNotContain(secretBase64, allLogs, StringComparison.Ordinal);
        Assert.DoesNotContain("topsecret", allLogs, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Send_UntrustedCertificate_NetworkErrorNoRequest()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestReceiver receiver = await TestReceiver.StartAsync(_ => Task.CompletedTask, useHttps: true, ct: ct);

        FakeDnsResolver dns = new();
        dns.Map("receiver.test", IPAddress.Loopback);
        using ServiceProvider sp = BuildServices(dns, receiver.Port);
        DeliveryClient client = sp.GetRequiredService<DeliveryClient>();

        DeliveryAttemptResult result = await client.SendAsync(
            $"https://receiver.test:{receiver.Port}/tls",
            RandomNumberGenerator.GetBytes(32),
            "msg_14",
            "{}"u8.ToArray(),
            ct);

        Assert.Equal(AttemptOutcome.NetworkError, result.Outcome);
        Assert.True(result.Retryable);
        Assert.Equal(0, receiver.RequestCount);
    }

    [Fact]
    public async Task Send_CallerCancelled_Throws()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestReceiver receiver = await TestReceiver.StartAsync(async ctx =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ctx.RequestAborted);
        }, ct: ct);

        FakeDnsResolver dns = new();
        dns.Map("receiver.test", IPAddress.Loopback);
        using ServiceProvider sp = BuildServices(dns, receiver.Port);
        DeliveryClient client = sp.GetRequiredService<DeliveryClient>();

        using CancellationTokenSource callerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        callerCts.CancelAfter(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.SendAsync(
            $"http://receiver.test:{receiver.Port}/cancel",
            RandomNumberGenerator.GetBytes(32),
            "msg_15",
            "{}"u8.ToArray(),
            callerCts.Token));
    }

    [Fact]
    public async Task Send_NoTraceparentOrCookieSent()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestReceiver receiver = await TestReceiver.StartAsync(async ctx =>
        {
            ctx.Response.Cookies.Append("session", "abc");
            ctx.Response.StatusCode = 200;
            await ctx.Response.WriteAsync("ok", ct);
        }, ct: ct);

        FakeDnsResolver dns = new();
        dns.Map("receiver.test", IPAddress.Loopback);
        using ServiceProvider sp = BuildServices(dns, receiver.Port);
        DeliveryClient client = sp.GetRequiredService<DeliveryClient>();

        using Activity activity = new Activity("test").Start();

        await client.SendAsync(
            $"http://receiver.test:{receiver.Port}/one",
            RandomNumberGenerator.GetBytes(32),
            "msg_16a",
            "{}"u8.ToArray(),
            ct);
        await client.SendAsync(
            $"http://receiver.test:{receiver.Port}/two",
            RandomNumberGenerator.GetBytes(32),
            "msg_16b",
            "{}"u8.ToArray(),
            ct);

        Assert.Equal(2, receiver.RequestCount);
        foreach (ReceivedRequest req in receiver.Requests)
        {
            Assert.False(req.Headers.ContainsKey("traceparent"));
            Assert.False(req.Headers.ContainsKey("Cookie"));
        }
    }

    [Fact]
    public async Task Send_EndlessBody_ReturnsWithinLimit()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestReceiver receiver = await TestReceiver.StartAsync(async ctx =>
        {
            ctx.Response.StatusCode = 200;
            byte[] chunk = Encoding.UTF8.GetBytes(new string('x', 2048));
            for (int i = 0; i < 10; i++)
            {
                await ctx.Response.Body.WriteAsync(chunk, ctx.RequestAborted);
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
            }
        }, ct: ct);

        FakeDnsResolver dns = new();
        dns.Map("receiver.test", IPAddress.Loopback);
        using ServiceProvider sp = BuildServices(dns, receiver.Port);
        DeliveryClient client = sp.GetRequiredService<DeliveryClient>();

        DeliveryAttemptResult result = await client.SendAsync(
            $"http://receiver.test:{receiver.Port}/stream",
            RandomNumberGenerator.GetBytes(32),
            "msg_17",
            "{}"u8.ToArray(),
            ct);

        Assert.Equal(AttemptOutcome.Success, result.Outcome);
        Assert.NotNull(result.ResponseSnippet);
        Assert.True(Encoding.UTF8.GetByteCount(result.ResponseSnippet) <= 1024);
    }

    [Fact]
    public async Task Send_RelativeLocation_Followed()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestReceiver receiver = await TestReceiver.StartAsync(async ctx =>
        {
            if (ctx.Request.Path == "/v1/start")
            {
                ctx.Response.StatusCode = 308;
                ctx.Response.Headers.Location = "/v1/target";
                return;
            }

            ctx.Response.StatusCode = 200;
            await ctx.Response.WriteAsync("relative-ok", ct);
        }, ct: ct);

        FakeDnsResolver dns = new();
        dns.Map("receiver.test", IPAddress.Loopback);
        using ServiceProvider sp = BuildServices(dns, receiver.Port);
        DeliveryClient client = sp.GetRequiredService<DeliveryClient>();

        DeliveryAttemptResult result = await client.SendAsync(
            $"http://receiver.test:{receiver.Port}/v1/start",
            RandomNumberGenerator.GetBytes(32),
            "msg_18",
            "{}"u8.ToArray(),
            ct);

        Assert.Equal(AttemptOutcome.Success, result.Outcome);
        Assert.Equal(1, result.RedirectHops);
        Assert.Equal("relative-ok", result.ResponseSnippet);
    }

    [Fact]
    public async Task Send_ConnectionRefused_NetworkErrorRetryable()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int unusedPort;
        using (Socket probe = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
        {
            probe.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            unusedPort = ((IPEndPoint)probe.LocalEndPoint!).Port;
        }

        FakeDnsResolver dns = new();
        dns.Map("receiver.test", IPAddress.Loopback);
        using ServiceProvider sp = BuildServices(dns, unusedPort);
        DeliveryClient client = sp.GetRequiredService<DeliveryClient>();

        DeliveryAttemptResult result = await client.SendAsync(
            $"http://receiver.test:{unusedPort}/down",
            RandomNumberGenerator.GetBytes(32),
            "msg_19",
            "{}"u8.ToArray(),
            ct);

        Assert.Equal(AttemptOutcome.NetworkError, result.Outcome);
        Assert.True(result.Retryable);
        Assert.NotNull(result.Error);
    }

    private static ServiceProvider BuildServices(
        FakeDnsResolver dns,
        int allowedPort,
        TimeProvider? time = null,
        TimeSpan? attemptTimeout = null,
        ListLoggerProvider? logProvider = null)
    {
        ServiceCollection services = new();
        services.AddLogging(logging =>
        {
            logging.ClearProviders();
            if (logProvider is not null)
            {
                logging.AddProvider(logProvider);
            }
        });

        SsrfOptions ssrfOptions = new()
        {
            AllowHttp = true,
            AllowedCidrs = ["127.0.0.1/32"],
            AllowedPorts = [80, 443, 8080, 8443, allowedPort],
        };
        DeliveryOptions deliveryOptions = new()
        {
            AttemptTimeout = attemptTimeout ?? TimeSpan.FromSeconds(10),
        };

        services.AddSingleton(ssrfOptions);
        services.AddSingleton(deliveryOptions);
        services.AddSingleton<IpPolicy>();
        services.AddSingleton<UrlPolicy>();
        services.AddSingleton<IDnsResolver>(dns);
        services.AddSingleton(time ?? TimeProvider.System);
        services.AddSingleton<PinnedConnectionFactory>();
        services.AddSingleton<DeliveryClient>();
        services.AddDeliveryHttpClient();

        return services.BuildServiceProvider();
    }

    private sealed class ListLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) => new ListLogger(Messages);

        public void Dispose()
        {
        }

        private sealed class ListLogger(ConcurrentQueue<string> messages) : ILogger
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
