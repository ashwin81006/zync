using Zync.Server.Hubs;
using Zync.Server.Services;

var builder = WebApplication.CreateBuilder(args);

builder.WebHost.UseUrls("http://0.0.0.0:5050");

builder.Services.AddSignalR();
builder.Services.AddSingleton<ServerSessionManager>();

var app = builder.Build();

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
app.MapHub<TransferHub>("/hubs/transfer");

app.Run();
