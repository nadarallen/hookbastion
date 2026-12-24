WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

WebApplication app = builder.Build();

app.MapGet("/health/live", () => Results.Ok());

app.Run();

/// <summary>
/// Partial Program class exposed as public for WebApplicationFactory in integration tests.
/// </summary>
public partial class Program;
