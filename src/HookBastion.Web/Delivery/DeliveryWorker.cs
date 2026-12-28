using HookBastion.Core.Delivery;
using HookBastion.Data;
using HookBastion.Data.Entities;
using HookBastion.Web.Observability;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace HookBastion.Web.Delivery;

/// <summary>
/// Tracks the most recent tick of <see cref="DeliveryWorker"/> for readiness checks.
/// </summary>
public sealed class WorkerHeartbeat(TimeProvider timeProvider)
{
    private long _lastTickTicks = timeProvider.GetUtcNow().UtcTicks;

    /// <summary>
    /// Records a worker tick at the current time.
    /// </summary>
    public void RecordTick() =>
        Volatile.Write(ref _lastTickTicks, timeProvider.GetUtcNow().UtcTicks);

    /// <summary>
    /// Returns true when the last recorded tick is within <paramref name="maxAge"/>.
    /// </summary>
    public bool IsHealthy(TimeSpan maxAge)
    {
        DateTimeOffset lastTick = new(Volatile.Read(ref _lastTickTicks), TimeSpan.Zero);
        return (timeProvider.GetUtcNow() - lastTick) <= maxAge;
    }
}

/// <summary>
/// Reports unhealthy when <see cref="DeliveryWorker"/> has not ticked within 30 seconds.
/// </summary>
public sealed class WorkerReadinessHealthCheck(WorkerHeartbeat heartbeat) : IHealthCheck
{
    private static readonly TimeSpan MaxTickAge = TimeSpan.FromSeconds(30);

    /// <inheritdoc />
    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(heartbeat.IsHealthy(MaxTickAge)
            ? HealthCheckResult.Healthy()
            : HealthCheckResult.Unhealthy("Delivery worker has not ticked within 30 seconds."));
    }
}

/// <summary>
/// Background worker that polls for due webhook deliveries, runs hourly retention,
/// and refreshes the oldest-pending-age metric.
/// </summary>
public sealed class DeliveryWorker(
    IDeliveryProcessor processor,
    RetentionJob retentionJob,
    DeliveryOptions deliveryOptions,
    IServiceScopeFactory scopeFactory,
    TimeProvider timeProvider,
    WorkerHeartbeat heartbeat,
    ILogger<DeliveryWorker> logger) : BackgroundService
{
    private static readonly TimeSpan ErrorPause = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RetentionInterval = TimeSpan.FromHours(1);
    private static readonly TimeSpan GaugeRefreshInterval = TimeSpan.FromSeconds(5);

    private static readonly Action<ILogger, Exception?> LogWorkerLoopError =
        LoggerMessage.Define(
            LogLevel.Error,
            new EventId(301, "WorkerLoopError"),
            "Unhandled error in delivery worker loop; pausing 5 seconds.");

    private static readonly Action<ILogger, Exception?> LogRetentionError =
        LoggerMessage.Define(
            LogLevel.Error,
            new EventId(302, "RetentionError"),
            "Error running retention job; will retry next hour.");

    private static readonly Action<ILogger, Exception?> LogGaugeRefreshError =
        LoggerMessage.Define(
            LogLevel.Warning,
            new EventId(303, "GaugeRefreshError"),
            "Error refreshing oldest pending delivery age gauge.");

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        DateTimeOffset nextRetentionAt = timeProvider.GetUtcNow();
        DateTimeOffset nextGaugeRefreshAt = timeProvider.GetUtcNow();

        while (!stoppingToken.IsCancellationRequested)
        {
            heartbeat.RecordTick();

            DateTimeOffset now = timeProvider.GetUtcNow();
            if (now >= nextRetentionAt)
            {
                await RunRetentionSafelyAsync(stoppingToken);
                nextRetentionAt = timeProvider.GetUtcNow() + RetentionInterval;
            }

            if (now >= nextGaugeRefreshAt)
            {
                await RefreshOldestPendingAgeSafelyAsync(stoppingToken);
                nextGaugeRefreshAt = timeProvider.GetUtcNow() + GaugeRefreshInterval;
            }

            int processed;
            try
            {
                processed = await processor.RunOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                LogWorkerLoopError(logger, ex);
                try
                {
                    await Task.Delay(ErrorPause, timeProvider, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }

                continue;
            }

            heartbeat.RecordTick();

            if (processed < deliveryOptions.BatchSize)
            {
                try
                {
                    await Task.Delay(deliveryOptions.PollInterval, timeProvider, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }

    private async Task RunRetentionSafelyAsync(CancellationToken ct)
    {
        try
        {
            await retentionJob.RunOnceAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogRetentionError(logger, ex);
        }
    }

    private async Task RefreshOldestPendingAgeSafelyAsync(CancellationToken ct)
    {
        try
        {
            using IServiceScope scope = scopeFactory.CreateScope();
            HookBastionDbContext db = scope.ServiceProvider.GetRequiredService<HookBastionDbContext>();

            DateTimeOffset? oldest = await db.Deliveries
                .Where(d => d.Status == DeliveryStatus.Pending)
                .MinAsync(d => (DateTimeOffset?)d.CreatedAt, ct);

            double ageSeconds = oldest.HasValue
                ? Math.Max(0, (timeProvider.GetUtcNow() - oldest.Value).TotalSeconds)
                : 0;

            Telemetry.SetOldestPendingAgeSeconds(ageSeconds);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogGaugeRefreshError(logger, ex);
        }
    }
}
