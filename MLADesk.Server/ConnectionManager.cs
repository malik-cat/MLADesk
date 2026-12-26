using System.Globalization;
using System.Net.WebSockets;
using System.Security.Cryptography;
using MLADesk.Protocol;

namespace MLADesk.Server;

/// <summary>
/// Owns all signaling state: connected clients, their 9-digit IDs, pending consent
/// requests and active relay sessions. State transitions are serialized under a single
/// lock; network sends always happen after the lock has been released.
/// </summary>
public sealed class ConnectionManager
{
    private readonly object _gate = new();
    private readonly Dictionary<string, ClientConnection> _clients = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingRequest> _pendingRequests = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ActiveSession> _sessions = new(StringComparer.Ordinal);
    private readonly ILogger<ConnectionManager> _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly TimeSpan _requestTimeout;
    private readonly DateTimeOffset _startedAt = DateTimeOffset.UtcNow;

    public ConnectionManager(IConfiguration configuration, ILogger<ConnectionManager> logger, ILoggerFactory loggerFactory)
    {
        _logger = logger;
        _loggerFactory = loggerFactory;

        int timeoutSeconds = configuration.GetValue("Signaling:RequestTimeoutSeconds", 60);
        _requestTimeout = TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 10, 600));
        MaxMessageBytes = Math.Clamp(configuration.GetValue("Signaling:MaxMessageBytes", 262_144), 16_384, 1_048_576);
    }

    public int MaxMessageBytes { get; }

    public HealthSnapshot GetHealthSnapshot()
    {
        lock (_gate)
        {
            return new HealthSnapshot(
                _clients.Count,
                _sessions.Count,
                _pendingRequests.Count,
                (long)(DateTimeOffset.UtcNow - _startedAt).TotalSeconds);
        }
    }

    public async Task<ClientConnection> RegisterAsync(WebSocket socket, string remoteAddress, CancellationToken cancellationToken)
    {
        ClientConnection connection = new(socket, remoteAddress, _loggerFactory.CreateLogger<ClientConnection>());

        lock (_gate)
        {
            connection.Id = AllocateIdLocked();
            _clients.Add(connection.Id, connection);
        }

        _logger.LogInformation("Client {Id} connected from {Remote}. Active clients: {Count}.", connection.Id, remoteAddress, ActiveClientCount);

        bool sent = await connection.SendAsync(new SignalMessage
        {
            Type = SignalTypes.Registered,
            Id = connection.Id,
            FormattedId = ConnectionId.Format(connection.Id),
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        }, cancellationToken).ConfigureAwait(false);

        if (!sent)
        {
            await UnregisterAsync(connection).ConfigureAwait(false);
        }

        return connection;
    }

    public async Task UnregisterAsync(ClientConnection connection)
    {
        List<Outbound> outbound = new();

        lock (_gate)
        {
            if (_clients.TryGetValue(connection.Id, out ClientConnection? registered) && ReferenceEquals(registered, connection))
            {
                _clients.Remove(connection.Id);
            }

            List<PendingRequest> affectedPending = _pendingRequests.Values
                .Where(request => ReferenceEquals(request.Helper, connection) || ReferenceEquals(request.Host, connection))
                .ToList();

            foreach (PendingRequest pending in affectedPending)
            {
                _pendingRequests.Remove(pending.RequestId);
                pending.TimeoutCts.Cancel();

                if (ReferenceEquals(pending.Helper, connection))
                {
                    pending.Host.PendingOutgoingRequestId = null;
                    outbound.Add(new Outbound(pending.Host, new SignalMessage
                    {
                        Type = SignalTypes.RequestCancelled,
                        RequestId = pending.RequestId,
                        FromId = connection.Id,
                        Reason = "The requester disconnected."
                    }));
                }
                else
                {
                    pending.Helper.PendingOutgoingRequestId = null;
                    outbound.Add(new Outbound(pending.Helper, new SignalMessage
                    {
                        Type = SignalTypes.ConnectDeclined,
                        RequestId = pending.RequestId,
                        FromId = connection.Id,
                        Reason = "The host disconnected."
                    }));
                }
            }

            if (!string.IsNullOrEmpty(connection.CurrentSessionId) &&
                _sessions.Remove(connection.CurrentSessionId, out ActiveSession? session))
            {
                ClientConnection other = ReferenceEquals(session.Helper, connection) ? session.Host : session.Helper;
                other.CurrentSessionId = null;
                outbound.Add(new Outbound(other, new SignalMessage
                {
                    Type = SignalTypes.SessionEnded,
                    RequestId = session.RequestId,
                    FromId = connection.Id,
                    Reason = "The peer disconnected."
                }));
            }

            connection.CurrentSessionId = null;
            connection.PendingOutgoingRequestId = null;
        }

        await SendManyAsync(outbound).ConfigureAwait(false);
        _logger.LogInformation("Client {Id} disconnected. Active clients: {Count}.", connection.Id, ActiveClientCount);
    }

    public async Task HandleMessageAsync(ClientConnection sender, SignalMessage message)
    {
        switch (message.Type)
        {
            case SignalTypes.Ping:
                await sender.SendAsync(new SignalMessage
                {
                    Type = SignalTypes.Pong,
                    Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                }).ConfigureAwait(false);
                break;

            case SignalTypes.Register:
                await sender.SendAsync(new SignalMessage
                {
                    Type = SignalTypes.Registered,
                    Id = sender.Id,
                    FormattedId = ConnectionId.Format(sender.Id)
                }).ConfigureAwait(false);
                break;

            case SignalTypes.ConnectRequest:
                await HandleConnectRequestAsync(sender, message).ConfigureAwait(false);
                break;

            case SignalTypes.CancelRequest:
                await HandleCancelRequestAsync(sender, message).ConfigureAwait(false);
                break;

            case SignalTypes.ConnectResponse:
                await HandleConnectResponseAsync(sender, message).ConfigureAwait(false);
                break;

            case SignalTypes.Offer:
            case SignalTypes.Answer:
            case SignalTypes.IceCandidate:
                await HandleRelayAsync(sender, message).ConfigureAwait(false);
                break;

            case SignalTypes.SessionEnd:
                await HandleSessionEndAsync(sender, message).ConfigureAwait(false);
                break;

            default:
                await SendErrorAsync(sender, "UNKNOWN_TYPE", $"Unsupported message type '{message.Type}'.", message.RequestId).ConfigureAwait(false);
                break;
        }
    }

    public Task SendErrorAsync(ClientConnection target, string code, string text, string? requestId = null)
    {
        return target.SendAsync(new SignalMessage
        {
            Type = SignalTypes.Error,
            Code = code,
            Message = text,
            RequestId = requestId
        });
    }

    private async Task HandleConnectRequestAsync(ClientConnection sender, SignalMessage message)
    {
        string targetId = ConnectionId.Normalize(message.TargetId);
        if (!ConnectionId.IsValid(targetId))
        {
            await SendErrorAsync(sender, "INVALID_ID", "Enter a valid 9-digit MLADesk ID.", message.RequestId).ConfigureAwait(false);
            return;
        }

        if (targetId == sender.Id)
        {
            await SendErrorAsync(sender, "INVALID_TARGET", "You cannot connect to your own desk.", message.RequestId).ConfigureAwait(false);
            return;
        }

        List<Outbound> outbound = new();
        PendingRequest? created = null;
        string? errorCode = null;
        string? errorText = null;

        lock (_gate)
        {
            if (!string.IsNullOrEmpty(sender.CurrentSessionId))
            {
                errorCode = "ALREADY_IN_SESSION";
                errorText = "You are already in a remote session.";
            }
            else if (!string.IsNullOrEmpty(sender.PendingOutgoingRequestId))
            {
                errorCode = "REQUEST_PENDING";
                errorText = "You already have a connection request waiting for an answer.";
            }
            else if (!_clients.TryGetValue(targetId, out ClientConnection? host))
            {
                errorCode = "TARGET_OFFLINE";
                errorText = $"Desk {ConnectionId.Format(targetId)} is not online.";
            }
            else if (!string.IsNullOrEmpty(host.CurrentSessionId))
            {
                errorCode = "TARGET_BUSY";
                errorText = $"Desk {ConnectionId.Format(targetId)} is already in another session.";
            }
            else
            {
                string requestId = Guid.NewGuid().ToString("N");
                created = new PendingRequest
                {
                    RequestId = requestId,
                    Helper = sender,
                    Host = host
                };

                _pendingRequests.Add(requestId, created);
                sender.PendingOutgoingRequestId = requestId;

                outbound.Add(new Outbound(sender, new SignalMessage
                {
                    Type = SignalTypes.ConnectPending,
                    RequestId = requestId,
                    TargetId = host.Id
                }));

                outbound.Add(new Outbound(host, new SignalMessage
                {
                    Type = SignalTypes.IncomingRequest,
                    RequestId = requestId,
                    FromId = sender.Id
                }));
            }
        }

        if (errorCode != null)
        {
            await SendErrorAsync(sender, errorCode, errorText ?? "Connection request failed.", message.RequestId).ConfigureAwait(false);
            return;
        }

        await SendManyAsync(outbound).ConfigureAwait(false);
        _logger.LogInformation("Connection request {RequestId}: {Helper} -> {Host}.", created!.RequestId, sender.Id, targetId);

        _ = TimeoutPendingAsync(created);
    }

    private async Task TimeoutPendingAsync(PendingRequest pending)
    {
        try
        {
            await Task.Delay(_requestTimeout, pending.TimeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        List<Outbound> outbound = new();
        lock (_gate)
        {
            if (!_pendingRequests.TryGetValue(pending.RequestId, out PendingRequest? current) || !ReferenceEquals(current, pending))
            {
                return;
            }

            _pendingRequests.Remove(pending.RequestId);
            pending.Helper.PendingOutgoingRequestId = null;

            outbound.Add(new Outbound(pending.Helper, new SignalMessage
            {
                Type = SignalTypes.ConnectTimeout,
                RequestId = pending.RequestId,
                TargetId = pending.Host.Id,
                Reason = "The host did not answer in time."
            }));

            outbound.Add(new Outbound(pending.Host, new SignalMessage
            {
                Type = SignalTypes.RequestCancelled,
                RequestId = pending.RequestId,
                FromId = pending.Helper.Id,
                Reason = "The request timed out."
            }));
        }

        await SendManyAsync(outbound).ConfigureAwait(false);
        _logger.LogInformation("Connection request {RequestId} timed out.", pending.RequestId);
    }

    private async Task HandleCancelRequestAsync(ClientConnection sender, SignalMessage message)
    {
        if (string.IsNullOrEmpty(message.RequestId))
        {
            await SendErrorAsync(sender, "INVALID_REQUEST", "A requestId is required.", message.RequestId).ConfigureAwait(false);
            return;
        }

        List<Outbound> outbound = new();
        string? errorCode = null;
        string? errorText = null;

        lock (_gate)
        {
            if (!_pendingRequests.TryGetValue(message.RequestId, out PendingRequest? pending))
            {
                errorCode = "REQUEST_NOT_FOUND";
                errorText = "That connection request is no longer pending.";
            }
            else if (!ReferenceEquals(pending.Helper, sender))
            {
                errorCode = "FORBIDDEN";
                errorText = "Only the requester can cancel this request.";
            }
            else
            {
                _pendingRequests.Remove(pending.RequestId);
                pending.TimeoutCts.Cancel();
                pending.Helper.PendingOutgoingRequestId = null;

                outbound.Add(new Outbound(pending.Host, new SignalMessage
                {
                    Type = SignalTypes.RequestCancelled,
                    RequestId = pending.RequestId,
                    FromId = sender.Id,
                    Reason = "The requester cancelled the request."
                }));

                outbound.Add(new Outbound(sender, new SignalMessage
                {
                    Type = SignalTypes.ConnectCancelled,
                    RequestId = pending.RequestId
                }));
            }
        }

        if (errorCode != null)
        {
            await SendErrorAsync(sender, errorCode, errorText ?? "Unable to cancel the request.", message.RequestId).ConfigureAwait(false);
            return;
        }

        await SendManyAsync(outbound).ConfigureAwait(false);
    }

    private async Task HandleConnectResponseAsync(ClientConnection sender, SignalMessage message)
    {
        if (string.IsNullOrEmpty(message.RequestId))
        {
            await SendErrorAsync(sender, "INVALID_REQUEST", "A requestId is required.", message.RequestId).ConfigureAwait(false);
            return;
        }

        bool accepted = message.Accept == true;
        List<Outbound> outbound = new();
        string? errorCode = null;
        string? errorText = null;
        ActiveSession? session = null;

        lock (_gate)
        {
            if (!_pendingRequests.TryGetValue(message.RequestId, out PendingRequest? pending))
            {
                errorCode = "REQUEST_NOT_FOUND";
                errorText = "That connection request is no longer pending.";
            }
            else if (!ReferenceEquals(pending.Host, sender))
            {
                errorCode = "FORBIDDEN";
                errorText = "Only the host can answer this request.";
            }
            else
            {
                _pendingRequests.Remove(pending.RequestId);
                pending.TimeoutCts.Cancel();
                pending.Helper.PendingOutgoingRequestId = null;

                if (!accepted)
                {
                    outbound.Add(new Outbound(pending.Helper, new SignalMessage
                    {
                        Type = SignalTypes.ConnectDeclined,
                        RequestId = pending.RequestId,
                        FromId = pending.Host.Id,
                        Reason = "The host declined the connection."
                    }));
                }
                else if (!string.IsNullOrEmpty(pending.Host.CurrentSessionId))
                {
                    outbound.Add(new Outbound(pending.Helper, new SignalMessage
                    {
                        Type = SignalTypes.ConnectDeclined,
                        RequestId = pending.RequestId,
                        FromId = pending.Host.Id,
                        Reason = "The host is already in another session."
                    }));
                }
                else if (!string.IsNullOrEmpty(pending.Helper.CurrentSessionId))
                {
                    outbound.Add(new Outbound(pending.Helper, new SignalMessage
                    {
                        Type = SignalTypes.ConnectDeclined,
                        RequestId = pending.RequestId,
                        FromId = pending.Host.Id,
                        Reason = "The requester is already in another session."
                    }));
                }
                else
                {
                    session = new ActiveSession
                    {
                        RequestId = pending.RequestId,
                        Helper = pending.Helper,
                        Host = pending.Host
                    };

                    _sessions.Add(session.RequestId, session);
                    session.Helper.CurrentSessionId = session.RequestId;
                    session.Host.CurrentSessionId = session.RequestId;

                    // The helper is notified first so its peer connection exists before
                    // the host's offer can arrive.
                    outbound.Add(new Outbound(session.Helper, new SignalMessage
                    {
                        Type = SignalTypes.ConnectAccepted,
                        RequestId = session.RequestId,
                        PeerId = session.Host.Id,
                        Role = "viewer"
                    }));

                    outbound.Add(new Outbound(session.Host, new SignalMessage
                    {
                        Type = SignalTypes.ConnectAccepted,
                        RequestId = session.RequestId,
                        PeerId = session.Helper.Id,
                        Role = "host"
                    }));

                    // A host that accepts one request automatically declines all other
                    // pending requests so requesters are not left waiting.
                    List<PendingRequest> otherPending = _pendingRequests.Values
                        .Where(request => ReferenceEquals(request.Host, session.Host))
                        .ToList();

                    foreach (PendingRequest other in otherPending)
                    {
                        _pendingRequests.Remove(other.RequestId);
                        other.TimeoutCts.Cancel();
                        other.Helper.PendingOutgoingRequestId = null;

                        outbound.Add(new Outbound(other.Helper, new SignalMessage
                        {
                            Type = SignalTypes.ConnectDeclined,
                            RequestId = other.RequestId,
                            FromId = session.Host.Id,
                            Reason = "The host accepted another request."
                        }));
                    }
                }
            }
        }

        if (errorCode != null)
        {
            await SendErrorAsync(sender, errorCode, errorText ?? "Unable to answer the request.", message.RequestId).ConfigureAwait(false);
            return;
        }

        await SendManyAsync(outbound).ConfigureAwait(false);

        if (session != null)
        {
            _logger.LogInformation("Session {RequestId} started: helper {Helper}, host {Host}.", session.RequestId, session.Helper.Id, session.Host.Id);
        }
    }

    private async Task HandleRelayAsync(ClientConnection sender, SignalMessage message)
    {
        if (string.IsNullOrEmpty(message.RequestId))
        {
            await SendErrorAsync(sender, "INVALID_REQUEST", "A requestId is required.", message.RequestId).ConfigureAwait(false);
            return;
        }

        ClientConnection? target = null;
        string? errorCode = null;
        string? errorText = null;

        lock (_gate)
        {
            if (!_sessions.TryGetValue(message.RequestId, out ActiveSession? session))
            {
                errorCode = "NO_SESSION";
                errorText = "The remote session is no longer active.";
            }
            else if (ReferenceEquals(session.Helper, sender))
            {
                target = session.Host;
            }
            else if (ReferenceEquals(session.Host, sender))
            {
                target = session.Helper;
            }
            else
            {
                errorCode = "FORBIDDEN";
                errorText = "You are not a member of this session.";
            }
        }

        if (errorCode != null || target == null)
        {
            await SendErrorAsync(sender, errorCode ?? "NO_SESSION", errorText ?? "Unable to relay the message.", message.RequestId).ConfigureAwait(false);
            return;
        }

        SignalMessage relay = new()
        {
            Type = message.Type,
            RequestId = message.RequestId,
            FromId = sender.Id,
            Sdp = message.Sdp,
            Candidate = message.Candidate
        };

        await target.SendAsync(relay).ConfigureAwait(false);
    }

    private async Task HandleSessionEndAsync(ClientConnection sender, SignalMessage message)
    {
        if (string.IsNullOrEmpty(message.RequestId))
        {
            return;
        }

        List<Outbound> outbound = new();
        lock (_gate)
        {
            if (!_sessions.TryGetValue(message.RequestId, out ActiveSession? session))
            {
                return;
            }

            if (!ReferenceEquals(session.Helper, sender) && !ReferenceEquals(session.Host, sender))
            {
                return;
            }

            _sessions.Remove(session.RequestId);
            session.Helper.CurrentSessionId = null;
            session.Host.CurrentSessionId = null;

            ClientConnection other = ReferenceEquals(session.Helper, sender) ? session.Host : session.Helper;
            outbound.Add(new Outbound(other, new SignalMessage
            {
                Type = SignalTypes.SessionEnded,
                RequestId = session.RequestId,
                FromId = sender.Id,
                Reason = string.IsNullOrWhiteSpace(message.Reason) ? "The session was ended by the other user." : message.Reason
            }));
        }

        await SendManyAsync(outbound).ConfigureAwait(false);
        _logger.LogInformation("Session {RequestId} ended by {Id}.", message.RequestId, sender.Id);
    }

    private async Task SendManyAsync(IEnumerable<Outbound> outbound)
    {
        foreach (Outbound item in outbound)
        {
            bool sent = await item.Target.SendAsync(item.Message).ConfigureAwait(false);
            if (!sent)
            {
                _logger.LogDebug("Could not deliver {Type} to client {Id}.", item.Message.Type, item.Target.Id);
            }
        }
    }

    private string AllocateIdLocked()
    {
        for (int attempt = 0; attempt < 1000; attempt++)
        {
            int value = RandomNumberGenerator.GetInt32(ConnectionId.MinValue, ConnectionId.MaxValue + 1);
            string id = value.ToString(CultureInfo.InvariantCulture);
            if (!_clients.ContainsKey(id))
            {
                return id;
            }
        }

        // The 900-million ID space makes this practically unreachable. If it ever
        // happens, scan sequentially rather than handing out a duplicate.
        for (int value = ConnectionId.MinValue; value <= ConnectionId.MaxValue; value++)
        {
            string id = value.ToString(CultureInfo.InvariantCulture);
            if (!_clients.ContainsKey(id))
            {
                return id;
            }
        }

        throw new InvalidOperationException("No free MLADesk connection IDs are available.");
    }

    private int ActiveClientCount
    {
        get
        {
            lock (_gate)
            {
                return _clients.Count;
            }
        }
    }

    private readonly record struct Outbound(ClientConnection Target, SignalMessage Message);
}
