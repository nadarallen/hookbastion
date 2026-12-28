using System.Net;
using HookBastion.Core.Ssrf;
using HookBastion.Data;
using HookBastion.Web.Api;
using HookBastion.Web.Application;
using HookBastion.Web.Auth;
using HookBastion.Web.Cli;
using HookBastion.Web.Delivery;
using HookBastion.Web.Observability;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;

if (AdminCommands.IsAdminInvocation(args))
{
    return await AdminCommands.RunAsync(args);
}

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

builder.WebHost.ConfigureKestrel(options => options.AddServerHeader = false);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddProblemDetails(Problems.Configure);
builder.AddHookBastionTelemetry();
builder.Services.AddHookBastionData();
builder.Services.AddSingleton<SecretProtector>();
builder.Services.AddScoped<KeyService>();
builder.Services.AddScoped<EndpointService>();
builder.Services.AddScoped<PublishService>();
builder.Services.AddScoped<DeliveryQueries>();
builder.Services.AddSingleton<IDnsResolver, SystemDnsResolver>();
builder.Services.AddOpenApi("v1", options =>
{
    options.AddDocumentTransformer((document, _, _) =>
    {
        document.Info.Title = "HookBastion API";
        document.Info.Version = "v1";
        document.Components ??= new Microsoft.OpenApi.OpenApiComponents();
        document.Components.SecuritySchemes ??= new Dictionary<string, Microsoft.OpenApi.IOpenApiSecurityScheme>();
        document.Components.SecuritySchemes["Bearer"] = new Microsoft.OpenApi.OpenApiSecurityScheme
        {
            Type = Microsoft.OpenApi.SecuritySchemeType.Http,
            Scheme = "bearer",
            BearerFormat = "API Key",
            Description = "API key passed as Authorization: Bearer hb_...",
        };
        return Task.CompletedTask;
    });
});

SsrfOptions ssrfOptions = builder.Configuration.GetSection("Ssrf").Get<SsrfOptions>() ?? new SsrfOptions();
builder.Services.AddSingleton(ssrfOptions);
builder.Services.AddSingleton<IpPolicy>();
builder.Services.AddSingleton<UrlPolicy>();

DeliveryOptions deliveryOptions = builder.Configuration.GetSection("Delivery").Get<DeliveryOptions>() ?? new DeliveryOptions();
deliveryOptions.Validate();
builder.Services.AddSingleton(deliveryOptions);
builder.Services.AddSingleton<PinnedConnectionFactory>();
builder.Services.AddSingleton<DeliveryClient>();
builder.Services.AddSingleton<DeliveryProcessor>();
builder.Services.AddSingleton<IDeliveryProcessor>(sp => sp.GetRequiredService<DeliveryProcessor>());
RetentionOptions retentionOptions = builder.Configuration.GetSection("Retention").Get<RetentionOptions>() ?? new RetentionOptions();
retentionOptions.Validate();
builder.Services.AddSingleton(retentionOptions);
builder.Services.AddSingleton<RetentionJob>();
builder.Services.AddSingleton<WorkerHeartbeat>();
bool workerEnabled = builder.Configuration.GetValue("Worker:Enabled", true);
if (workerEnabled)
{
    builder.Services.AddHostedService<DeliveryWorker>();
}
builder.Services.AddHttpClient(DeliveryClient.HttpClientName, client =>
{
    client.Timeout = Timeout.InfiniteTimeSpan;
})
.ConfigurePrimaryHttpMessageHandler(sp => new SocketsHttpHandler
{
    AllowAutoRedirect = false,
    UseProxy = false,
    UseCookies = false,
    AutomaticDecompression = DecompressionMethods.None,
    ConnectTimeout = TimeSpan.FromSeconds(5),
    MaxResponseHeadersLength = 16,
    PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    ActivityHeadersPropagator = null,
    ConnectCallback = sp.GetRequiredService<PinnedConnectionFactory>().ConnectAsync,
})
.RemoveAllLoggers();
builder.Services.AddApiKeyAuth();
builder.Services.AddHookBastionRateLimiting();
builder.Services.AddSingleton<AuthFailureLimiter>();

string? keysPath = builder.Configuration["DataProtection:KeysPath"];
if (!string.IsNullOrWhiteSpace(keysPath))
{
    builder.Services.AddDataProtection()
        .SetApplicationName("hookbastion")
        .PersistKeysToFileSystem(new DirectoryInfo(keysPath));
}
else if (!builder.Environment.IsDevelopment() && !EF.IsDesignTime)
{
    throw new InvalidOperationException(
        "DataProtection:KeysPath must be configured outside Development so stored endpoint secrets remain readable across restarts.");
}
else
{
    builder.Services.AddDataProtection()
        .SetApplicationName("hookbastion");
}

IHealthChecksBuilder healthChecks = builder.Services.AddHealthChecks()
    .AddDbContextCheck<HookBastionDbContext>(
        name: "database",
        failureStatus: HealthStatus.Unhealthy,
        customTestQuery: async (db, ct) =>
        {
            if (!await db.Database.CanConnectAsync(ct))
            {
                return false;
            }

            IEnumerable<string> pending = await db.Database.GetPendingMigrationsAsync(ct);
            return !pending.Any();
        });

if (workerEnabled)
{
    healthChecks.AddCheck<WorkerReadinessHealthCheck>("worker");
}

WebApplication app = builder.Build();

if (ssrfOptions.AllowedCidrs.Count > 0)
{
    LogAllowedCidrsWarning(app.Logger, ssrfOptions.AllowedCidrs.Count, null);
}

app.Use(async (context, next) =>
{
    context.Response.OnStarting(() =>
    {
        IHeaderDictionary headers = context.Response.Headers;
        headers["X-Content-Type-Options"] = "nosniff";
        headers["Referrer-Policy"] = "no-referrer";

        if (context.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
        {
            headers["Cache-Control"] = "no-store";
        }

        return Task.CompletedTask;
    });

    await next();
});

app.UseExceptionHandler(exceptionApp => exceptionApp.Run(async context =>
{
    IExceptionHandlerFeature? exceptionFeature = context.Features.Get<IExceptionHandlerFeature>();
    int statusCode = exceptionFeature?.Error is BadHttpRequestException badRequest
        ? badRequest.StatusCode
        : StatusCodes.Status500InternalServerError;

    await Problems.CreateProblemResult(context, statusCode).ExecuteAsync(context);
}));

app.UseStatusCodePages(async statusCodeContext =>
{
    HttpContext context = statusCodeContext.HttpContext;
    await Problems.CreateProblemResult(context, context.Response.StatusCode).ExecuteAsync(context);
});

app.UseMiddleware<AuthFailureLimiter>();
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();

app.MapGet("/health/live", () => Results.Ok());
app.MapHealthChecks("/health/ready");
app.MapOpenApi("/openapi/v1.json");

RouteGroupBuilder api = app.MapGroup("/api/v1").RequireAuthorization();
api.MapEndpointRoutes();
api.MapMessageRoutes();
api.MapDeliveryRoutes();

app.Run();
return 0;

/// <summary>
/// Partial Program class exposed as public for WebApplicationFactory in integration tests.
/// </summary>
public partial class Program
{
    private static readonly Action<ILogger, int, Exception?> LogAllowedCidrsWarning =
        LoggerMessage.Define<int>(
            LogLevel.Warning,
            new EventId(1, "SsrfAllowedCidrsConfigured"),
            "SSRF AllowedCidrs is configured with {Count} override(s); metadata addresses remain blocked.");
}
