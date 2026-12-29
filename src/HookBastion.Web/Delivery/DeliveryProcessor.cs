using System.Diagnostics;
using HookBastion.Core.Delivery;
using HookBastion.Core.Signing;
using HookBastion.Data;
using HookBastion.Data.Entities;
using HookBastion.Web.Application;
using HookBastion.Web.Observability;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using DeliveryEntity = HookBastion.Data.Entities.Delivery;

namespace HookBastion.Web.Delivery;

/// <summary>
/// Processes a single batch of due deliveries.
/// </summary>
public interface IDeliveryProcessor
{
    /// <summary>
    /// Claims up to one batch of due deliveries, executes them, and returns the number processed.
    /// </summary>
    Task<int> RunOnceAsync(CancellationToken ct);
}

/// <summary>
/// Claims due webhook deliveries with PostgreSQL row leases, executes outbound attempts
/// concurrently, and persists outcomes, retries, and dead-letter transitions.
/// </summary>
public sealed class DeliveryProcessor : IDeliveryProcessor
{
    private const int MaxLastErrorLength = 500;
    private static readonly TimeSpan PersistTimeout = TimeSpan.FromSeconds(10);

    private static readonly Action<ILogger, Guid, Exception?> LogLeaseExpiredBeforeSend =
        LoggerMessage.Define<Guid>(
            LogLevel.Warning,
            new EventId(201, "LeaseExpiredBeforeSend"),
            "Skipping delivery {DeliveryId} because its lease expired before sending.");

    private static readonly Action<ILogger, Guid, Exception?> LogStaleLockToken =
        LoggerMessage.Define<Guid>(
            LogLevel.Warning,
            new EventId(202, "StaleLockToken"),
            "Ignoring outcome write for delivery {DeliveryId} because its lock token is no longer valid.");

    private static readonly Action<ILogger, string, Guid, Exception?> LogUnexpectedDeliveryError =
        LoggerMessage.Define<string, Guid>(
            LogLevel.Error,
            new EventId(203, "UnexpectedDeliveryError"),
            "Unexpected {ExceptionType} while processing delivery {DeliveryId}; leaving row to its lease.");

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly DeliveryClient _deliveryClient;
    private readonly SecretProtector _secretProtector;
    private readonly DeliveryOptions _deliveryOptions;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<DeliveryProcessor> _logger;
    private readonly Func<double> _nextRandom;
    private readonly WorkerHeartbeat? _heartbeat;

    /// <summary>
    /// Initializes a new <see cref="DeliveryProcessor"/> using <see cref="Random.Shared"/> for backoff jitter.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public DeliveryProcessor(
        IServiceScopeFactory scopeFactory,
        DeliveryClient deliveryClient,
        SecretProtector secretProtector,
        DeliveryOptions deliveryOptions,
        TimeProvider timeProvider,
        ILogger<DeliveryProcessor> logger,
        WorkerHeartbeat? heartbeat = null)
        : this(
            scopeFactory,
            deliveryClient,
            secretProtector,
            deliveryOptions,
            timeProvider,
            logger,
            () => Random.Shared.NextDouble(),
            heartbeat)
    {
    }

    /// <summary>
    /// Initializes a new <see cref="DeliveryProcessor"/> with an explicit random source for deterministic tests.
    /// </summary>
    public DeliveryProcessor(
        IServiceScopeFactory scopeFactory,
        DeliveryClient deliveryClient,
        SecretProtector secretProtector,
        DeliveryOptions deliveryOptions,
        TimeProvider timeProvider,
        ILogger<DeliveryProcessor> logger,
        Func<double> nextRandom,
        WorkerHeartbeat? heartbeat = null)
    {
        _scopeFactory = scopeFactory;
        _deliveryClient = deliveryClient;
        _secretProtector = secretProtector;
        _deliveryOptions = deliveryOptions;
        _timeProvider = timeProvider;
        _logger = logger;
        _nextRandom = nextRandom;
        _heartbeat = heartbeat;
    }

    /// <summary>
    /// Claims up to <see cref="DeliveryOptions.BatchSize"/> due deliveries, executes their attempts,
    /// and persists the results. Returns the number of deliveries claimed in this pass.
    /// </summary>
    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        List<ClaimedDelivery> toSend = await ClaimBatchAsync(ct);
        if (toSend.Count == 0)
        {
            return 0;
        }

        ParallelOptions parallelOptions = new()
        {
            MaxDegreeOfParallelism = _deliveryOptions.MaxConcurrency,
            CancellationToken = CancellationToken.None,
        };

        await Parallel.ForEachAsync(toSend, parallelOptions, async (item, _) =>
        {
            if (ct.IsCancellationRequested)
            {
                return;
            }

            // The whole attempt must fit into the lease, or another worker could send it again meanwhile.
            if (_timeProvider.GetUtcNow() + _deliveryOptions.AttemptTimeout >= item.LockedUntil)
            {
                LogLeaseExpiredBeforeSend(_logger, item.DeliveryId, null);
                return;
            }

            try
            {
                await ProcessOneAsync(item, CancellationToken.None);
            }
            catch (Exception ex)
            {
                LogUnexpectedDeliveryError(_logger, ex.GetType().Name, item.DeliveryId, ex);
            }
        });

        return toSend.Count;
    }

    private async Task<List<ClaimedDelivery>> ClaimBatchAsync(CancellationToken ct)
    {
        using Activity? activity = Telemetry.ActivitySource.StartActivity("delivery.claim");
        using IServiceScope scope = _scopeFactory.CreateScope();
        HookBastionDbContext db = scope.ServiceProvider.GetRequiredService<HookBastionDbContext>();

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        DateTimeOffset now = _timeProvider.GetUtcNow();
        DateTimeOffset leaseUntil = now + _deliveryOptions.Lease;
        int batchSize = _deliveryOptions.BatchSize;

        List<DeliveryEntity> claimed = await db.Deliveries
            .FromSql($"""
                SELECT d.* FROM deliveries d
                JOIN endpoints e ON e.id = d.endpoint_id
                WHERE e.enabled AND e.deleted_at IS NULL
                  AND ((d.status = 'Pending' AND d.next_attempt_at <= {now})
                    OR (d.status = 'InFlight' AND d.locked_until < {now}))
                ORDER BY d.next_attempt_at
                LIMIT {batchSize}
                FOR UPDATE OF d SKIP LOCKED
                """)
            .ToListAsync(ct);

        if (claimed.Count == 0)
        {
            // An idle worker polls all day: empty polls are not exported.
            if (activity is not null)
            {
                activity.ActivityTraceFlags &= ~ActivityTraceFlags.Recorded;
            }

            return [];
        }

        List<ClaimedDelivery> toSend = new(claimed.Count);
        List<Guid> sendIds = new(claimed.Count);

        foreach (DeliveryEntity delivery in claimed)
        {
            if (delivery.Status == DeliveryStatus.InFlight && delivery.AttemptCount >= _deliveryOptions.MaxAttempts)
            {
                delivery.Status = DeliveryStatus.DeadLettered;
                delivery.CompletedAt = now;
                delivery.LockedUntil = null;
                delivery.LockToken = null;
                delivery.LastError = "Maximum delivery attempts reached after lease expiry.";
                continue;
            }

            Guid lockToken = Guid.CreateVersion7();
            delivery.Status = DeliveryStatus.InFlight;
            delivery.LockedUntil = leaseUntil;
            delivery.LockToken = lockToken;
            delivery.AttemptCount += 1;

            sendIds.Add(delivery.Id);
            toSend.Add(new ClaimedDelivery(
                delivery.Id,
                delivery.MessageId,
                delivery.EndpointId,
                lockToken,
                leaseUntil,
                delivery.AttemptCount,
                delivery.NextAttemptAt,
                string.Empty,
                string.Empty,
                []));
        }

        if (toSend.Count > 0)
        {
            var details = await db.Deliveries
                .AsNoTracking()
                .Where(d => sendIds.Contains(d.Id))
                .Select(d => new
                {
                    d.Id,
                    EndpointUrl = d.Endpoint!.Url,
                    SecretProtected = d.Endpoint!.SecretProtected,
                    Body = d.Message!.Body,
                })
                .ToDictionaryAsync(x => x.Id, ct);

            for (int i = 0; i < toSend.Count; i++)
            {
                ClaimedDelivery item = toSend[i];
                var detail = details[item.DeliveryId];
                toSend[i] = item with
                {
                    EndpointUrl = detail.EndpointUrl,
                    SecretProtected = detail.SecretProtected,
                    Body = detail.Body,
                };
            }
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        return toSend;
    }

    private async Task ProcessOneAsync(ClaimedDelivery item, CancellationToken ct)
    {
        DateTimeOffset startedAt = _timeProvider.GetUtcNow();

        using Activity? activity = Telemetry.ActivitySource.StartActivity("webhook.deliver", ActivityKind.Client);
        activity?.SetTag("hookbastion.attempt", item.AttemptCount);

        string plaintextSecret = _secretProtector.Unprotect(item.SecretProtected);
        byte[] secretBytes = EndpointSecret.Decode(plaintextSecret);

        DeliveryAttemptResult result = await _deliveryClient.SendAsync(
            item.EndpointUrl,
            secretBytes,
            item.MessageId.ToString("D"),
            item.Body,
            ct);

        activity?.SetTag("server.address", result.TargetHost);
        activity?.SetTag("server.port", result.TargetPort);
        activity?.SetTag("hookbastion.outcome", result.Outcome.ToString());
        if (result.HttpStatus.HasValue)
        {
            activity?.SetTag("http.response.status_code", result.HttpStatus.Value);
        }

        Telemetry.DeliveryAttempts.Add(
            1,
            new KeyValuePair<string, object?>("outcome", result.Outcome.ToString()));
        Telemetry.DeliveryDuration.Record((_timeProvider.GetUtcNow() - startedAt).TotalSeconds);
        if (result.Outcome == AttemptOutcome.SsrfBlocked)
        {
            Telemetry.SsrfBlocked.Add(
                1,
                new KeyValuePair<string, object?>("reason", result.SsrfReason ?? "unknown"));
        }

        using CancellationTokenSource persistCts = new(PersistTimeout, _timeProvider);
        CancellationToken persistCt = persistCts.Token;

        await PersistOutcomeAsync(item, startedAt, result, persistCt);
        _heartbeat?.RecordTick();
    }

    private async Task PersistOutcomeAsync(
        ClaimedDelivery item,
        DateTimeOffset startedAt,
        DeliveryAttemptResult result,
        CancellationToken ct)
    {
        using IServiceScope scope = _scopeFactory.CreateScope();
        HookBastionDbContext db = scope.ServiceProvider.GetRequiredService<HookBastionDbContext>();

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        DateTimeOffset now = _timeProvider.GetUtcNow();
        DeliveryStatus newStatus;
        DateTimeOffset? completedAt = null;
        DateTimeOffset nextAttemptAt = item.NextAttemptAt;

        if (result.Outcome == AttemptOutcome.Success)
        {
            newStatus = DeliveryStatus.Succeeded;
            completedAt = now;
        }
        else if (!result.Retryable || item.AttemptCount >= _deliveryOptions.MaxAttempts)
        {
            newStatus = DeliveryStatus.DeadLettered;
            completedAt = now;
        }
        else
        {
            newStatus = DeliveryStatus.Pending;
            TimeSpan delay = ComputeRetryDelay(item.AttemptCount, result, now);
            nextAttemptAt = now + delay;
        }

        string? lastError = Truncate(result.Error, MaxLastErrorLength);

        int updated = await db.Deliveries
            .Where(d => d.Id == item.DeliveryId
                && d.LockToken == item.LockToken
                && d.Status == DeliveryStatus.InFlight)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(d => d.Status, newStatus)
                    .SetProperty(d => d.NextAttemptAt, nextAttemptAt)
                    .SetProperty(d => d.LockedUntil, (DateTimeOffset?)null)
                    .SetProperty(d => d.LockToken, (Guid?)null)
                    .SetProperty(d => d.LastOutcome, result.Outcome)
                    .SetProperty(d => d.LastError, lastError)
                    .SetProperty(d => d.CompletedAt, completedAt),
                ct);

        if (updated == 0)
        {
            await tx.RollbackAsync(ct);
            LogStaleLockToken(_logger, item.DeliveryId, null);
            return;
        }

        int maxAttemptNo = await db.DeliveryAttempts
            .Where(a => a.DeliveryId == item.DeliveryId)
            .Select(a => (int?)a.AttemptNo)
            .MaxAsync(ct) ?? 0;

        db.DeliveryAttempts.Add(new DeliveryAttempt
        {
            Id = Guid.CreateVersion7(),
            DeliveryId = item.DeliveryId,
            AttemptNo = maxAttemptNo + 1,
            StartedAt = startedAt,
            DurationMs = result.DurationMs,
            Outcome = result.Outcome,
            HttpStatus = result.HttpStatus,
            TargetHost = result.TargetHost,
            TargetPort = result.TargetPort,
            ResolvedIp = result.ResolvedIp,
            RedirectHops = result.RedirectHops,
            ResponseSnippet = result.ResponseSnippet,
            Error = result.Error,
        });

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    private TimeSpan ComputeRetryDelay(int attemptCount, DeliveryAttemptResult result, DateTimeOffset now)
    {
        if (result.HttpStatus is 429 or 503
            && RetryAfter.TryParse(result.RetryAfterHeader, now, out TimeSpan retryAfterDelay))
        {
            if (retryAfterDelay < TimeSpan.Zero)
            {
                return TimeSpan.Zero;
            }

            return retryAfterDelay > _deliveryOptions.Cap ? _deliveryOptions.Cap : retryAfterDelay;
        }

        return Backoff.NextDelay(attemptCount, _deliveryOptions.ToBackoffOptions(), _nextRandom());
    }

    private static string? Truncate(string? value, int maxLength)
    {
        if (value is null || value.Length <= maxLength)
        {
            return value;
        }

        return value[..maxLength];
    }

    private sealed record ClaimedDelivery(
        Guid DeliveryId,
        Guid MessageId,
        Guid EndpointId,
        Guid LockToken,
        DateTimeOffset LockedUntil,
        int AttemptCount,
        DateTimeOffset NextAttemptAt,
        string EndpointUrl,
        string SecretProtected,
        byte[] Body);
}
