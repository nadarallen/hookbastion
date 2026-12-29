using System.Diagnostics;
using System.Diagnostics.Metrics;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace HookBastion.Web.Observability;

/// <summary>
/// Configures OpenTelemetry tracing, metrics, and logging without HTTP client instrumentation.
/// </summary>
public static class Telemetry
{
    /// <summary>
    /// Service, ActivitySource, and Meter name for HookBastion.
    /// </summary>
    public const string ServiceName = "HookBastion";

    /// <summary>
    /// ActivitySource for HookBastion spans.
    /// </summary>
    public static readonly ActivitySource ActivitySource = new(ServiceName);

    /// <summary>
    /// Meter for HookBastion metrics.
    /// </summary>
    public static readonly Meter Meter = new(ServiceName);

    /// <summary>
    /// Counts delivery attempts tagged by <c>outcome</c>.
    /// </summary>
    public static readonly Counter<long> DeliveryAttempts =
        Meter.CreateCounter<long>("hookbastion.delivery.attempts");

    /// <summary>
    /// Records delivery attempt duration in seconds.
    /// </summary>
    public static readonly Histogram<double> DeliveryDuration =
        Meter.CreateHistogram<double>("hookbastion.delivery.duration", unit: "s");

    /// <summary>
    /// Counts SSRF blocks tagged by <c>reason</c>.
    /// </summary>
    public static readonly Counter<long> SsrfBlocked =
        Meter.CreateCounter<long>("hookbastion.ssrf.blocked");

    private static double _oldestPendingAgeSeconds;

    /// <summary>
    /// Observable gauge reporting the age in seconds of the oldest pending delivery.
    /// </summary>
    public static readonly ObservableGauge<double> OutboxOldestPendingAge =
        Meter.CreateObservableGauge(
            "hookbastion.outbox.oldest_pending_age",
            () => Volatile.Read(ref _oldestPendingAgeSeconds),
            unit: "s");

    /// <summary>
    /// Updates the cached age in seconds of the oldest pending delivery.
    /// </summary>
    public static void SetOldestPendingAgeSeconds(double seconds) =>
        Volatile.Write(ref _oldestPendingAgeSeconds, seconds);

    /// <summary>
    /// Configured tracer source names; excludes <c>System.Net.Http</c> so outbound URLs are never traced.
    /// </summary>
    public static IReadOnlyList<string> TracerSourceNames { get; } = [ServiceName];

    /// <summary>
    /// Registers OpenTelemetry tracing, metrics, and logging on the host builder.
    /// </summary>
    public static void AddHookBastionTelemetry(this WebApplicationBuilder builder)
    {
        bool useOtlp = !string.IsNullOrWhiteSpace(
            builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]);

        builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(ServiceName))
            .WithTracing(tracing =>
            {
                foreach (string sourceName in TracerSourceNames)
                {
                    tracing.AddSource(sourceName);
                }

                tracing.AddAspNetCoreInstrumentation();

                if (useOtlp)
                {
                    tracing.AddOtlpExporter();
                }
            })
            .WithMetrics(metrics =>
            {
                metrics.AddMeter(ServiceName)
                    .AddAspNetCoreInstrumentation();

                if (useOtlp)
                {
                    metrics.AddOtlpExporter();
                }
            });

        builder.Logging.AddOpenTelemetry(logging =>
        {
            logging.IncludeFormattedMessage = true;
            if (useOtlp)
            {
                logging.AddOtlpExporter();
            }
        });
    }
}
