using System.Diagnostics;
using System.Diagnostics.Metrics;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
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
