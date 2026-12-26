namespace MLADesk.Server;

public sealed class PendingRequest
{
    public required string RequestId { get; init; }
    public required ClientConnection Helper { get; init; }
    public required ClientConnection Host { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public CancellationTokenSource TimeoutCts { get; } = new();
}

public sealed class ActiveSession
{
    public required string RequestId { get; init; }
    public required ClientConnection Helper { get; init; }
    public required ClientConnection Host { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
}

public readonly record struct HealthSnapshot(int ActiveClients, int ActiveSessions, int PendingRequests, long UptimeSeconds);
