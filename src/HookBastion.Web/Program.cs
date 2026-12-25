using HookBastion.Web.Api;
using HookBastion.Web.Observability;
using Microsoft.AspNetCore.Diagnostics;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

builder.WebHost.ConfigureKestrel(options => options.AddServerHeader = false);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddProblemDetails(Problems.Configure);
builder.AddHookBastionTelemetry();

WebApplication app = builder.Build();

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

app.MapGet("/health/live", () => Results.Ok());

app.Run();

/// <summary>
/// Partial Program class exposed as public for WebApplicationFactory in integration tests.
/// </summary>
public partial class Program;
