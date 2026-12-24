WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

WebApplication app = builder.Build();

app.MapGet("/", () => Results.Ok("HookBastion DemoReceiver"));

app.Run();
