using System.Reflection;
using MLADesk.Server;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton<ConnectionManager>();
builder.Services.AddSingleton<SignalingHandler>();

var app = builder.Build();

string version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";

app.UseWebSockets(new WebSocketOptions
{
    KeepAliveInterval = TimeSpan.FromSeconds(20)
});

app.MapGet("/", () => Results.Json(new
{
    service = "MLADesk.Server",
    version,
    description = "MLADesk WebSocket signaling server.",
    websocket = "/ws",
    health = "/health"
}));

app.MapGet("/health", (ConnectionManager manager) =>
{
    HealthSnapshot snapshot = manager.GetHealthSnapshot();
    return Results.Json(new
    {
        status = "ok",
        service = "MLADesk.Server",
        version,
        activeClients = snapshot.ActiveClients,
        activeSessions = snapshot.ActiveSessions,
        pendingRequests = snapshot.PendingRequests,
        uptimeSeconds = snapshot.UptimeSeconds
    });
});

app.Map("/ws", async context =>
{
    SignalingHandler handler = context.RequestServices.GetRequiredService<SignalingHandler>();
    await handler.HandleAsync(context);
});

app.Run();

namespace MLADesk.Server
{
    /// <summary>Exposed so integration tests can reference the entry point assembly.</summary>
    public partial class Program
    {
    }
}
