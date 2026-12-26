using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using MLADesk.Protocol;

namespace MLADesk.Server;

/// <summary>
/// Accepts WebSocket connections on /ws and turns each text frame into a signaling
/// message for <see cref="ConnectionManager"/>.
/// </summary>
public sealed class SignalingHandler
{
    private readonly ConnectionManager _manager;
    private readonly ILogger<SignalingHandler> _logger;

    public SignalingHandler(ConnectionManager manager, ILogger<SignalingHandler> logger)
    {
        _manager = manager;
        _logger = logger;
    }

    public async Task HandleAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync("{\"error\":\"WebSocket upgrade required at /ws.\"}").ConfigureAwait(false);
            return;
        }

        using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
        string remoteAddress = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        ClientConnection connection = await _manager.RegisterAsync(socket, remoteAddress, context.RequestAborted).ConfigureAwait(false);

        try
        {
            await ReceiveLoopAsync(connection, context.RequestAborted).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (WebSocketException ex)
        {
            _logger.LogDebug(ex, "WebSocket error for client {Id}.", connection.Id);
        }
        finally
        {
            await _manager.UnregisterAsync(connection).ConfigureAwait(false);
            await connection.CloseAsync(WebSocketCloseStatus.NormalClosure, "Connection closed.").ConfigureAwait(false);
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task ReceiveLoopAsync(ClientConnection connection, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[8192];
        using MemoryStream messageBuffer = new();

        while (connection.Socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
        {
            WebSocketReceiveResult result;
            try
            {
                result = await connection.Socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken).ConfigureAwait(false);
            }
            catch (WebSocketException)
            {
                break;
            }

            if (result.MessageType == WebSocketMessageType.Close)
            {
                if (connection.Socket.State == WebSocketState.CloseReceived)
                {
                    using CancellationTokenSource closeTimeout = new(TimeSpan.FromSeconds(3));
                    try
                    {
                        await connection.Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Closing.", closeTimeout.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
                    {
                    }
                }

                break;
            }

            if (result.MessageType != WebSocketMessageType.Text)
            {
                await _manager.SendErrorAsync(connection, "INVALID_MESSAGE", "Only UTF-8 JSON text messages are accepted.").ConfigureAwait(false);
                continue;
            }

            if (messageBuffer.Length + result.Count > _manager.MaxMessageBytes)
            {
                await _manager.SendErrorAsync(connection, "MESSAGE_TOO_LARGE", "The signaling message exceeds the server limit.").ConfigureAwait(false);
                await connection.CloseAsync(WebSocketCloseStatus.MessageTooBig, "Message too large.").ConfigureAwait(false);
                break;
            }

            messageBuffer.Write(buffer, 0, result.Count);
            if (!result.EndOfMessage)
            {
                continue;
            }

            string json = Encoding.UTF8.GetString(messageBuffer.GetBuffer(), 0, checked((int)messageBuffer.Length));
            messageBuffer.SetLength(0);

            SignalMessage? message;
            try
            {
                message = SignalingJson.Deserialize(json);
            }
            catch (JsonException)
            {
                await _manager.SendErrorAsync(connection, "INVALID_JSON", "The message is not valid JSON.").ConfigureAwait(false);
                continue;
            }

            if (message == null || string.IsNullOrWhiteSpace(message.Type))
            {
                await _manager.SendErrorAsync(connection, "INVALID_MESSAGE", "The message must contain a type.").ConfigureAwait(false);
                continue;
            }

            try
            {
                await _manager.HandleMessageAsync(connection, message).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unhandled error while processing {Type} from client {Id}.", message.Type, connection.Id);
                await _manager.SendErrorAsync(connection, "INTERNAL_ERROR", "The signaling server could not process the message.", message.RequestId).ConfigureAwait(false);
            }
        }
    }
}
