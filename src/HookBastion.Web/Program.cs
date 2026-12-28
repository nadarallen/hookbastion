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
builder.Services.AddSingleton<IDnsResolver, SystemDnsResolver>();

SsrfOptions ssrfOptions = builder.Configuration.GetSection("Ssrf").Get<SsrfOptions>() ?? new SsrfOptions();
builder.Services.AddSingleton(ssrfOptions);
builder.Services.AddSingleton<IpPolicy>();
builder.Services.AddSingleton<UrlPolicy>();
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

builder.Services.AddHealthChecks()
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

RouteGroupBuilder api = app.MapGroup("/api/v1").RequireAuthorization();
api.MapEndpointRoutes();
api.MapMessageRoutes();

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
