using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using MLADesk.Client.Models;
using MLADesk.Protocol;

namespace MLADesk.Client.Services;

/// <summary>
/// Persistent WebSocket client for MLADesk.Server. It reconnects automatically,
/// keeps the assigned 9-digit ID up to date and raises one event per protocol message.
/// </summary>
public sealed class SignalingClient : IAsyncDisposable
{
    private readonly AppSettings _settings;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private ClientWebSocket? _socket;
    private Task? _loopTask;
    private int _started;
    private int _disposed;
    private volatile bool _isReady;

    public SignalingClient(AppSettings settings)
    {
        _settings = settings;
    }

    public bool IsReady => _isReady;
    public string? LocalId { get; private set; }

    public event Action<SignalingStatus, string>? StatusChanged;
    public event Action<string, string>? Registered;
    public event Action<SignalMessage>? IncomingRequest;
    public event Action<SignalMessage>? ConnectPending;
    public event Action<SignalMessage>? ConnectAccepted;
    public event Action<SignalMessage>? ConnectDeclined;
    public event Action<SignalMessage>? ConnectCancelled;
    public event Action<SignalMessage>? ConnectTimeout;
    public event Action<SignalMessage>? RequestCancelled;
    public event Action<SignalMessage>? OfferReceived;
    public event Action<SignalMessage>? AnswerReceived;
    public event Action<SignalMessage>? IceCandidateReceived;
    public event Action<SignalMessage>? SessionEnded;
    public event Action<SignalMessage>? ErrorReceived;

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            return;
        }

        _loopTask = Task.Run(() => RunLoopAsync(_cts.Token));
    }

    public async Task StopAsync()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _cts.Cancel();
        ClientWebSocket? socket = _socket;
        if (socket != null)
        {
            try
            {
                socket.Abort();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        if (_loopTask != null)
        {
            try
            {
                await _loopTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        _isReady = false;
    }

    public async Task<bool> SendAsync(SignalMessage message)
    {
        ClientWebSocket? socket = _socket;
        if (socket == null || socket.State != WebSocketState.Open)
        {
            return false;
        }

        byte[] payload = Encoding.UTF8.GetBytes(SignalingJson.Serialize(message));

        await _sendLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!ReferenceEquals(socket, _socket) || socket.State != WebSocketState.Open)
            {
                return false;
            }

            await socket.SendAsync(payload, WebSocketMessageType.Text, true, _cts.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
            AppLog.Warn($"Signaling send failed: {ex.Message}");
            try
            {
                socket.Abort();
            }
            catch (ObjectDisposedException)
            {
            }

            return false;
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public Task<bool> SendConnectRequestAsync(string targetId) => SendAsync(new SignalMessage
    {
        Type = SignalTypes.ConnectRequest,
        TargetId = targetId
    });

    public Task<bool> SendConnectResponseAsync(string requestId, bool accept) => SendAsync(new SignalMessage
    {
        Type = SignalTypes.ConnectResponse,
        RequestId = requestId,
        Accept = accept
    });

    public Task<bool> SendCancelRequestAsync(string requestId) => SendAsync(new SignalMessage
    {
        Type = SignalTypes.CancelRequest,
        RequestId = requestId
    });

    public Task<bool> SendOfferAsync(string requestId, string sdp) => SendAsync(new SignalMessage
    {
        Type = SignalTypes.Offer,
        RequestId = requestId,
        Sdp = sdp
    });

    public Task<bool> SendAnswerAsync(string requestId, string sdp) => SendAsync(new SignalMessage
    {
        Type = SignalTypes.Answer,
        RequestId = requestId,
        Sdp = sdp
    });

    public Task<bool> SendIceCandidateAsync(string requestId, IceCandidateDto candidate) => SendAsync(new SignalMessage
    {
        Type = SignalTypes.IceCandidate,
        RequestId = requestId,
        Candidate = candidate
    });

    public Task<bool> SendSessionEndAsync(string requestId, string reason) => SendAsync(new SignalMessage
    {
        Type = SignalTypes.SessionEnd,
        RequestId = requestId,
        Reason = reason
    });

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await StopAsync().ConfigureAwait(false);
        _socket?.Dispose();
        _sendLock.Dispose();
        _cts.Dispose();
    }

    private async Task RunLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            RaiseStatus(SignalingStatus.Connecting, "Connecting to signaling server...");
            _isReady = false;

            using ClientWebSocket socket = new();
            socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
            using CancellationTokenSource connectionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            try
            {
                await socket.ConnectAsync(new Uri(_settings.Signaling.Url), connectionCts.Token).ConfigureAwait(false);
                _socket = socket;
                AppLog.Info($"Connected to signaling server {_settings.Signaling.Url}.");

                Task pingTask = PingLoopAsync(socket, connectionCts.Token);
                try
                {
                    await ReceiveLoopAsync(socket, connectionCts.Token).ConfigureAwait(false);
                }
                finally
                {
                    connectionCts.Cancel();
                    try
                    {
                        await pingTask.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is WebSocketException or IOException or InvalidOperationException or UriFormatException or ArgumentException)
            {
                AppLog.Warn($"Signaling connection lost: {ex.Message}");
            }
            finally
            {
                if (ReferenceEquals(_socket, socket))
                {
                    _socket = null;
                }

                _isReady = false;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            RaiseStatus(SignalingStatus.Disconnected, "Disconnected. Reconnecting...");

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(_settings.Signaling.ReconnectDelaySeconds), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        _isReady = false;
        RaiseStatus(SignalingStatus.Disconnected, "Disconnected");
    }

    private async Task PingLoopAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(_settings.Signaling.PingIntervalSeconds), cancellationToken).ConfigureAwait(false);
            if (socket.State != WebSocketState.Open)
            {
                break;
            }

            byte[] payload = Encoding.UTF8.GetBytes(SignalingJson.Serialize(new SignalMessage
            {
                Type = SignalTypes.Ping,
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            }));

            await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (socket.State == WebSocketState.Open)
                {
                    await socket.SendAsync(payload, WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                _sendLock.Release();
            }
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[16 * 1024];
        using MemoryStream messageBuffer = new();

        while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
        {
            WebSocketReceiveResult result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken).ConfigureAwait(false);

            if (result.MessageType == WebSocketMessageType.Close)
            {
                break;
            }

            if (result.MessageType != WebSocketMessageType.Text)
            {
                continue;
            }

            if (messageBuffer.Length + result.Count > 512 * 1024)
            {
                messageBuffer.SetLength(0);
                AppLog.Warn("Signaling server sent an oversized message; it was ignored.");
                continue;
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
            catch (JsonException ex)
            {
                AppLog.Warn($"Invalid signaling JSON ignored: {ex.Message}");
                continue;
            }

            if (message != null)
            {
                Dispatch(message);
            }
        }
    }

    private void Dispatch(SignalMessage message)
    {
        switch (message.Type)
        {
            case SignalTypes.Registered:
                if (ConnectionId.IsValid(message.Id))
                {
                    LocalId = message.Id;
                    _isReady = true;
                    RaiseStatus(SignalingStatus.Ready, "Ready");
                    Registered?.Invoke(message.Id!, ConnectionId.Format(message.Id));
                }

                break;

            case SignalTypes.Pong:
                break;

            case SignalTypes.IncomingRequest:
                IncomingRequest?.Invoke(message);
                break;

            case SignalTypes.ConnectPending:
                ConnectPending?.Invoke(message);
                break;

            case SignalTypes.ConnectAccepted:
                ConnectAccepted?.Invoke(message);
                break;

            case SignalTypes.ConnectDeclined:
                ConnectDeclined?.Invoke(message);
                break;

            case SignalTypes.ConnectCancelled:
                ConnectCancelled?.Invoke(message);
                break;

            case SignalTypes.ConnectTimeout:
                ConnectTimeout?.Invoke(message);
                break;

            case SignalTypes.RequestCancelled:
                RequestCancelled?.Invoke(message);
                break;

            case SignalTypes.Offer:
                OfferReceived?.Invoke(message);
                break;

            case SignalTypes.Answer:
                AnswerReceived?.Invoke(message);
                break;

            case SignalTypes.IceCandidate:
                IceCandidateReceived?.Invoke(message);
                break;

            case SignalTypes.SessionEnded:
                SessionEnded?.Invoke(message);
                break;

            case SignalTypes.Error:
                ErrorReceived?.Invoke(message);
                break;

            default:
                AppLog.Warn($"Unknown signaling message type '{message.Type}'.");
                break;
        }
    }

    private void RaiseStatus(SignalingStatus status, string text)
    {
        try
        {
            StatusChanged?.Invoke(status, text);
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "Signaling status handler failed.");
        }
    }
}
