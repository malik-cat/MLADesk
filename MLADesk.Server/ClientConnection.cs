using System.Net.WebSockets;
using System.Text;
using MLADesk.Protocol;

namespace MLADesk.Server;

/// <summary>
/// One accepted WebSocket connection. All writes are serialized because a WebSocket
/// allows only one outstanding send operation at a time.
/// </summary>
public sealed class ClientConnection : IAsyncDisposable
{
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly ILogger<ClientConnection> _logger;
    private int _disposed;

    public ClientConnection(WebSocket socket, string remoteAddress, ILogger<ClientConnection> logger)
    {
        Socket = socket;
        RemoteAddress = remoteAddress;
        _logger = logger;
        ConnectedAt = DateTimeOffset.UtcNow;
    }

    public string ConnectionId { get; } = Guid.NewGuid().ToString("N");
    public WebSocket Socket { get; }
    public string RemoteAddress { get; }
    public DateTimeOffset ConnectedAt { get; }

    /// <summary>The server-assigned 9-digit ID. Empty until registration completes.</summary>
    public string Id { get; set; } = string.Empty;

    public string? CurrentSessionId { get; set; }
    public string? PendingOutgoingRequestId { get; set; }

    public async Task<bool> SendAsync(SignalMessage message, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0 || Socket.State != WebSocketState.Open)
        {
            return false;
        }

        byte[] payload = Encoding.UTF8.GetBytes(SignalingJson.Serialize(message));

        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0 || Socket.State != WebSocketState.Open)
            {
                return false;
            }

            await Socket.SendAsync(payload, WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (WebSocketException ex)
        {
            _logger.LogDebug(ex, "Send failed for client {Id} ({Remote}).", Id, RemoteAddress);
            return false;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public async Task CloseAsync(WebSocketCloseStatus status, string description)
    {
        try
        {
            if (Socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(3));
                await Socket.CloseAsync(status, description, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            _logger.LogDebug(ex, "Close handshake failed for client {Id}.", Id);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            Socket.Abort();
        }
        catch (ObjectDisposedException)
        {
        }

        await Task.CompletedTask.ConfigureAwait(false);
        _sendLock.Dispose();
    }
}
