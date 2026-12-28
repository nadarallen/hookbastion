using System.Runtime.CompilerServices;
using System.Text.Json;
using HookBastion.Core.Signing;
using Microsoft.Extensions.DependencyInjection.Extensions;

[assembly: InternalsVisibleTo("HookBastion.Web.Tests")]

namespace HookBastion.DemoReceiver;

/// <summary>
/// Builds and configures the HookBastion demo webhook receiver application.
/// </summary>
public static partial class DemoReceiverApp
{
    private const int MaxBodyBytes = 256 * 1024 + 16 * 1024;
    private const int MaxLogFieldLength = 200;
    private static readonly TimeSpan TimestampTolerance = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Logs a successfully received and verified webhook without sensitive fields.
    /// </summary>
    [LoggerMessage(
        EventId = 1,
        Level = LogLevel.Information,
        Message = "Received webhook {WebhookType} {WebhookId}")]
    private static partial void LogReceivedWebhook(
        ILogger logger,
        string webhookType,
        string webhookId);

    /// <summary>
    /// Builds and configures the demo receiver web application.
    /// </summary>
    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
        builder.Services.TryAddSingleton(TimeProvider.System);
        configure?.Invoke(builder);

        string secret = ResolveSecret(builder.Configuration);
        int failFirst = Math.Max(0, builder.Configuration.GetValue<int>("Receiver:FailFirst"));

        builder.Services.AddSingleton(new ReceiverState(failFirst));

        WebApplication app = builder.Build();

        app.MapGet("/health/live", () => Results.Ok(new { status = "ok" }));
        app.MapPost("/webhooks/reject", () => Results.BadRequest());
        app.MapPost("/webhooks", async (
            HttpContext context,
            ReceiverState state,
            TimeProvider timeProvider,
            ILoggerFactory loggerFactory,
            CancellationToken cancellationToken) =>
        {
            if (context.Request.ContentLength > MaxBodyBytes)
            {
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            }

            byte[]? body = await ReadBodyWithLimitAsync(context.Request.Body, MaxBodyBytes, cancellationToken);
            if (body is null)
            {
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            }

            Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, Microsoft.Extensions.Primitives.StringValues> header in context.Request.Headers)
            {
                if (header.Value.Count > 0 && header.Value[0] is string value)
                {
                    headers[header.Key] = value;
                }
            }

            VerifyResult verify = WebhookVerifier.Verify(
                secret,
                headers,
                body,
                timeProvider.GetUtcNow(),
                TimestampTolerance);

            if (!verify.IsValid)
            {
                return Results.Unauthorized();
            }

            string webhookId = headers["webhook-id"];
            ReceiverOutcome outcome = state.Evaluate(webhookId);

            if (outcome == ReceiverOutcome.FailTransient)
            {
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }

            if (outcome == ReceiverOutcome.Duplicate)
            {
                return Results.Ok(new { status = "duplicate" });
            }

            string eventType = ExtractEventType(body);
            ILogger logger = loggerFactory.CreateLogger("HookBastion.DemoReceiver");
            if (logger.IsEnabled(LogLevel.Information))
            {
                string safeType = SanitizeForLog(eventType);
                string safeId = SanitizeForLog(webhookId);
                LogReceivedWebhook(logger, safeType, safeId);
            }

            return Results.Ok(new { status = "accepted" });
        });

        return app;
    }

    private static string ResolveSecret(ConfigurationManager configuration)
    {
        string? secret = configuration["Receiver:Secret"];
        string? secretFile = configuration["Receiver:SecretFile"];
        bool hasSecret = !string.IsNullOrWhiteSpace(secret);
        bool hasSecretFile = !string.IsNullOrWhiteSpace(secretFile);

        if (hasSecret == hasSecretFile)
        {
            throw new InvalidOperationException(
                "Exactly one of Receiver:Secret or Receiver:SecretFile must be configured.");
        }

        string resolvedSecret;
        if (hasSecret)
        {
            resolvedSecret = secret!.Trim();
        }
        else
        {
            if (!File.Exists(secretFile))
            {
                throw new InvalidOperationException("Configured Receiver:SecretFile does not exist.");
            }

            string fileSecret = File.ReadAllText(secretFile!).TrimEnd('\r', '\n');
            if (string.IsNullOrWhiteSpace(fileSecret))
            {
                throw new InvalidOperationException("Configured Receiver:SecretFile is empty.");
            }

            resolvedSecret = fileSecret;
        }

        try
        {
            _ = EndpointSecret.Decode(resolvedSecret);
        }
        catch (FormatException ex)
        {
            throw new InvalidOperationException(
                "Configured receiver secret is not a valid whsec_ secret.", ex);
        }

        return resolvedSecret;
    }

    private static async Task<byte[]?> ReadBodyWithLimitAsync(
        Stream bodyStream,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        using MemoryStream buffer = new();
        byte[] chunk = new byte[8192];
        int totalRead = 0;

        while (true)
        {
            int read = await bodyStream.ReadAsync(chunk, cancellationToken);
            if (read == 0)
            {
                return buffer.ToArray();
            }

            totalRead += read;
            if (totalRead > maxBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }
    }

    private static string ExtractEventType(ReadOnlySpan<byte> body)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(body.ToArray());
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("type", out JsonElement typeElement) &&
                typeElement.ValueKind == JsonValueKind.String)
            {
                return typeElement.GetString() ?? "unknown";
            }
        }
        catch (JsonException)
        {
            // Signature was already verified; fall back to unknown if body is not JSON.
        }

        return "unknown";
    }

    private static string SanitizeForLog(string value)
    {
        Span<char> buffer = stackalloc char[Math.Min(value.Length, MaxLogFieldLength)];
        int written = 0;

        foreach (char c in value)
        {
            if (char.IsControl(c))
            {
                continue;
            }

            buffer[written++] = c;
            if (written == buffer.Length)
            {
                break;
            }
        }

        return new string(buffer[..written]);
    }
}

internal enum ReceiverOutcome
{
    Process,
    FailTransient,
    Duplicate
}

internal sealed class ReceiverState(int failFirst)
{
    private const int MaxTrackedIds = 10_000;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, int> _attempts = new(StringComparer.Ordinal);
    private readonly Queue<string> _attemptOrder = new();
    private readonly HashSet<string> _processed = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();

    internal int AttemptCount
    {
        get
        {
            lock (_gate)
            {
                return _attempts.Count;
            }
        }
    }

    internal int ProcessedCount
    {
        get
        {
            lock (_gate)
            {
                return _processed.Count;
            }
        }
    }

    public ReceiverOutcome Evaluate(string webhookId)
    {
        lock (_gate)
        {
            if (failFirst > 0)
            {
                if (!_attempts.TryGetValue(webhookId, out int attempt))
                {
                    _attemptOrder.Enqueue(webhookId);
                }

                attempt++;
                _attempts[webhookId] = attempt;

                if (_attemptOrder.Count > MaxTrackedIds)
                {
                    string oldestAttempt = _attemptOrder.Dequeue();
                    _attempts.Remove(oldestAttempt);
                }

                if (attempt <= failFirst)
                {
                    return ReceiverOutcome.FailTransient;
                }
            }

            if (_processed.Contains(webhookId))
            {
                return ReceiverOutcome.Duplicate;
            }

            _processed.Add(webhookId);
            _order.Enqueue(webhookId);

            if (_order.Count > MaxTrackedIds)
            {
                string oldest = _order.Dequeue();
                _processed.Remove(oldest);
            }

            return ReceiverOutcome.Process;
        }
    }
}
