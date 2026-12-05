using Zync.Server.Hubs;
using Zync.Server.Services;

var builder = WebApplication.CreateBuilder(args);

builder.WebHost.UseUrls("http://0.0.0.0:5050");
builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = null;
});

builder.Services.AddSignalR();
builder.Services.AddSingleton<ServerSessionManager>();
builder.Services.AddHostedService<UdpDiscoveryService>();

var app = builder.Build();

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
app.MapHub<TransferHub>("/hubs/transfer");

app.MapPut("/api/transfer/{sessionId}/items/{itemId:guid}", async (
    string sessionId,
    Guid itemId,
    HttpRequest request,
    ServerSessionManager sessionManager,
    CancellationToken ct) =>
{
    var secret = request.Headers["X-Zync-Transfer-Secret"].FirstOrDefault();
    if (!sessionManager.ValidateTransferSecret(sessionId, secret))
        return Results.Unauthorized();

    var path = sessionManager.GetRelayItemPath(sessionId, itemId);
    await using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true);
    await request.Body.CopyToAsync(fs, 65536, ct);
    return Results.Ok();
});

app.MapGet("/api/transfer/{sessionId}/items/{itemId:guid}", (
    string sessionId,
    Guid itemId,
    HttpRequest request,
    ServerSessionManager sessionManager) =>
{
    var secret = request.Headers["X-Zync-Transfer-Secret"].FirstOrDefault();
    if (!sessionManager.ValidateTransferSecret(sessionId, secret))
        return Results.Unauthorized();

    var path = sessionManager.GetRelayItemPath(sessionId, itemId);
    if (!File.Exists(path))
        return Results.NotFound();

    return Results.File(path, "application/octet-stream");
});

app.Run();
