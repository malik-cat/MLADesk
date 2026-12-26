using System.Reflection;
using System.Security.Principal;
using System.Windows;
using MLADesk.Client.Models;
using MLADesk.Client.Services;
using MLADesk.Protocol;
using Clipboard = System.Windows.Clipboard;

namespace MLADesk.Client.ViewModels;

/// <summary>
/// Application state machine: signaling registration, outgoing/incoming consent,
/// WebRTC session lifecycle and the properties bound by the main window.
/// </summary>
public sealed class MainViewModel : ObservableObject, IAsyncDisposable
{
    private readonly AppSettings _settings;
    private readonly SignalingClient _signaling;
    private readonly SynchronizationContext? _uiContext;

    private readonly AsyncRelayCommand _connectCommand;
    private readonly AsyncRelayCommand _cancelCommand;
    private readonly AsyncRelayCommand _disconnectCommand;
    private readonly AsyncRelayCommand _elevateCommand;
    private readonly RelayCommand _copyIdCommand;

    private WebRtcSession? _session;
    private SessionInfo? _sessionInfo;
    private string? _pendingOutgoingRequestId;
    private string? _pendingIncomingRequestId;
    private string? _pendingOfferSdp;
    private string? _pendingAnswerSdp;
    private readonly Queue<IceCandidateDto> _pendingIceCandidates = new();

    private string _localId = string.Empty;
    private string _remoteIdInput = string.Empty;
    private SignalingStatus _status = SignalingStatus.Disconnected;
    private string _statusText = "Connecting to signaling server...";
    private bool _isConnecting;
    private bool _isInSession;
    private string _sessionPeerId = string.Empty;
    private SessionRole? _sessionRole;
    private string _sessionStatusText = string.Empty;
    private string _errorMessage = string.Empty;
    private string _noticeMessage = string.Empty;
    private bool _isServiceAvailable;
    private string _uacHelperText = "UAC helper service: checking...";
    private bool _isShuttingDown;
    private int _disposed;

    public MainViewModel(AppSettings settings)
    {
        _settings = settings;
        _uiContext = SynchronizationContext.Current;
        _signaling = new SignalingClient(settings);

        _signaling.StatusChanged += OnSignalingStatusChanged;
        _signaling.Registered += OnRegistered;
        _signaling.IncomingRequest += OnIncomingRequest;
        _signaling.ConnectPending += OnConnectPending;
        _signaling.ConnectAccepted += OnConnectAccepted;
        _signaling.ConnectDeclined += OnConnectDeclined;
        _signaling.ConnectCancelled += OnConnectCancelled;
        _signaling.ConnectTimeout += OnConnectTimeout;
        _signaling.RequestCancelled += OnRequestCancelled;
        _signaling.OfferReceived += OnOfferReceived;
        _signaling.AnswerReceived += OnAnswerReceived;
        _signaling.IceCandidateReceived += OnIceCandidateReceived;
        _signaling.SessionEnded += OnSessionEnded;
        _signaling.ErrorReceived += OnErrorReceived;

        _copyIdCommand = new RelayCommand(CopyId, () => !string.IsNullOrEmpty(_localId));
        _connectCommand = new AsyncRelayCommand(ConnectAsync, () => CanConnect);
        _cancelCommand = new AsyncRelayCommand(CancelPendingAsync, () => IsConnecting && !string.IsNullOrEmpty(_pendingOutgoingRequestId));
        _disconnectCommand = new AsyncRelayCommand(() => DisconnectAsync("Disconnected by local user."), () => IsInSession || IsConnecting);
        _elevateCommand = new AsyncRelayCommand(ElevateAsync, () => !IsElevated);

        IsElevated = AdminHelper.IsAdministrator();
        AppVersion = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? AppConfig.AppVersion;
    }

    public AppSettings Settings => _settings;

    public string LocalId
    {
        get => _localId;
        private set
        {
            if (SetProperty(ref _localId, value))
            {
                OnPropertyChanged(nameof(FormattedLocalId));
                OnPropertyChanged(nameof(HasLocalId));
                _copyIdCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string FormattedLocalId => ConnectionId.IsValid(_localId) ? ConnectionId.Format(_localId) : "--- --- ---";
    public bool HasLocalId => ConnectionId.IsValid(_localId);

    public string RemoteIdInput
    {
        get => _remoteIdInput;
        set
        {
            string filtered = FilterIdInput(value);
            if (SetProperty(ref _remoteIdInput, filtered))
            {
                OnPropertyChanged(nameof(CanConnect));
                _connectCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public SignalingStatus Status
    {
        get => _status;
        private set
        {
            if (SetProperty(ref _status, value))
            {
                OnPropertyChanged(nameof(IsReady));
                OnPropertyChanged(nameof(IsSignalingDisconnected));
                OnPropertyChanged(nameof(CanConnect));
                _connectCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsReady => Status == SignalingStatus.Ready;
    public bool IsSignalingDisconnected => Status == SignalingStatus.Disconnected;

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public bool IsConnecting
    {
        get => _isConnecting;
        private set
        {
            if (SetProperty(ref _isConnecting, value))
            {
                OnPropertyChanged(nameof(CanConnect));
                OnPropertyChanged(nameof(ShowCancelButton));
                OnPropertyChanged(nameof(ShowConnectButton));
                _connectCommand.RaiseCanExecuteChanged();
                _cancelCommand.RaiseCanExecuteChanged();
                _disconnectCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsInSession
    {
        get => _isInSession;
        private set
        {
            if (SetProperty(ref _isInSession, value))
            {
                OnPropertyChanged(nameof(SessionBannerText));
                OnPropertyChanged(nameof(CanConnect));
                _connectCommand.RaiseCanExecuteChanged();
                _disconnectCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string SessionPeerId
    {
        get => _sessionPeerId;
        private set
        {
            if (SetProperty(ref _sessionPeerId, value))
            {
                OnPropertyChanged(nameof(FormattedSessionPeerId));
                OnPropertyChanged(nameof(SessionBannerText));
            }
        }
    }

    public string FormattedSessionPeerId => ConnectionId.Format(_sessionPeerId);

    public SessionRole? SessionRole
    {
        get => _sessionRole;
        private set
        {
            if (SetProperty(ref _sessionRole, value))
            {
                OnPropertyChanged(nameof(IsHost));
                OnPropertyChanged(nameof(IsViewer));
                OnPropertyChanged(nameof(SessionBannerText));
            }
        }
    }

    public bool IsHost => SessionRole == Models.SessionRole.Host;
    public bool IsViewer => SessionRole == Models.SessionRole.Viewer;

    public string SessionBannerText
    {
        get
        {
            if (!IsInSession)
            {
                return string.Empty;
            }

            return IsHost
                ? $"Remote session active with {FormattedSessionPeerId}"
                : $"Connected to {FormattedSessionPeerId}";
        }
    }

    public string SessionStatusText
    {
        get => _sessionStatusText;
        private set => SetProperty(ref _sessionStatusText, value);
    }

    public string ErrorMessage
    {
        get => _errorMessage;
        private set
        {
            if (SetProperty(ref _errorMessage, value))
            {
                OnPropertyChanged(nameof(HasError));
            }
        }
    }

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);

    public string NoticeMessage
    {
        get => _noticeMessage;
        private set
        {
            if (SetProperty(ref _noticeMessage, value))
            {
                OnPropertyChanged(nameof(HasNotice));
            }
        }
    }

    public bool HasNotice => !string.IsNullOrWhiteSpace(NoticeMessage);

    public bool IsElevated { get; }
    public bool IsStandardMode => !IsElevated;
    public string ModeBadgeText => IsElevated ? "Admin Mode (Full Control)" : "Standard Mode";
    public string AppVersion { get; }

    public bool IsServiceAvailable
    {
        get => _isServiceAvailable;
        private set
        {
            if (SetProperty(ref _isServiceAvailable, value))
            {
                OnPropertyChanged(nameof(UacHelperText));
            }
        }
    }

    public string UacHelperText
    {
        get => _uacHelperText;
        private set => SetProperty(ref _uacHelperText, value);
    }

    public bool CanConnect => IsReady && !IsConnecting && !IsInSession && ConnectionId.IsValid(ConnectionId.Normalize(RemoteIdInput));
    public bool ShowCancelButton => IsConnecting && !IsInSession;
    public bool ShowConnectButton => !ShowCancelButton;

    public WebRtcSession? ActiveSession => _session;

    public RelayCommand CopyIdCommand => _copyIdCommand;
    public AsyncRelayCommand ConnectCommand => _connectCommand;
    public AsyncRelayCommand CancelCommand => _cancelCommand;
    public AsyncRelayCommand DisconnectCommand => _disconnectCommand;
    public AsyncRelayCommand ElevateCommand => _elevateCommand;

    public event Action<IncomingRequestInfo>? IncomingRequestReceived;
    public event Action<string>? IncomingRequestCancelled;
    public event Action<SessionInfo>? SessionStarted;
    public event Action<string>? SessionEnded;

    public void Start()
    {
        _signaling.Start();
        _ = RefreshServiceStatusAsync();
    }

    public async Task RespondToRequestAsync(string requestId, bool accept)
    {
        if (string.IsNullOrEmpty(requestId))
        {
            return;
        }

        ErrorMessage = string.Empty;
        NoticeMessage = string.Empty;

        if (accept)
        {
            _pendingIncomingRequestId = requestId;
        }

        bool sent = await _signaling.SendConnectResponseAsync(requestId, accept).ConfigureAwait(false);
        if (!sent)
        {
            Post(() => ErrorMessage = "Could not send your response. Check the signaling connection.");
            return;
        }

        if (accept)
        {
            Post(() =>
            {
                IsConnecting = true;
                StatusText = "Starting secure session...";
            });
        }
    }

    public async Task DisconnectAsync(string reason, bool sendSessionEnd = true)
    {
        WebRtcSession? session = _session;
        _session = null;

        if (session != null)
        {
            if (sendSessionEnd)
            {
                await _signaling.SendSessionEndAsync(session.RequestId, reason).ConfigureAwait(false);
            }

            await session.CloseAsync(reason).ConfigureAwait(false);
        }

        if (!string.IsNullOrEmpty(_pendingOutgoingRequestId))
        {
            await _signaling.SendCancelRequestAsync(_pendingOutgoingRequestId).ConfigureAwait(false);
            _pendingOutgoingRequestId = null;
        }

        bool hadSession = IsInSession || session != null;
        _pendingIncomingRequestId = null;
        _pendingOfferSdp = null;
        _pendingAnswerSdp = null;
        _pendingIceCandidates.Clear();

        Post(() =>
        {
            IsInSession = false;
            IsConnecting = false;
            SessionPeerId = string.Empty;
            SessionRole = null;
            SessionStatusText = string.Empty;
            StatusText = Status == SignalingStatus.Ready ? "Ready" : StatusText;
            if (hadSession)
            {
                SessionEnded?.Invoke(reason);
            }
        });
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _isShuttingDown = true;
        try
        {
            await DisconnectAsync("MLADesk is closing.", sendSessionEnd: true).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Cleanup during shutdown failed: {ex.Message}");
        }

        await _signaling.DisposeAsync().ConfigureAwait(false);
    }

    private async Task ElevateAsync()
    {
        if (IsElevated)
        {
            return;
        }

        ErrorMessage = string.Empty;
        NoticeMessage = string.Empty;

        bool started = AdminHelper.RelaunchAsAdministrator();
        if (!started)
        {
            ErrorMessage = "Administrator elevation was cancelled or could not be started.";
            return;
        }

        if (System.Windows.Application.Current is MLADesk.Client.App app)
        {
            await app.RequestExitAsync();
        }
        else
        {
            System.Windows.Application.Current?.Shutdown();
        }
    }

    private async Task ConnectAsync()
    {
        ErrorMessage = string.Empty;
        NoticeMessage = string.Empty;

        string target = ConnectionId.Normalize(RemoteIdInput);
        if (!ConnectionId.IsValid(target))
        {
            ErrorMessage = "Enter a valid 9-digit MLADesk ID.";
            return;
        }

        if (target == LocalId)
        {
            ErrorMessage = "You cannot connect to your own desk.";
            return;
        }

        if (!_signaling.IsReady)
        {
            ErrorMessage = "Not connected to the signaling server yet. Please wait a moment.";
            return;
        }

        if (IsInSession || IsConnecting)
        {
            return;
        }

        IsConnecting = true;
        StatusText = $"Sending request to {ConnectionId.Format(target)}...";

        bool sent = await _signaling.SendConnectRequestAsync(target).ConfigureAwait(false);
        if (!sent)
        {
            Post(() =>
            {
                IsConnecting = false;
                StatusText = Status == SignalingStatus.Ready ? "Ready" : StatusText;
                ErrorMessage = "Could not send the connection request. Check your network connection.";
            });
        }
    }

    private async Task CancelPendingAsync()
    {
        string? requestId = _pendingOutgoingRequestId;
        if (string.IsNullOrEmpty(requestId))
        {
            IsConnecting = false;
            return;
        }

        await _signaling.SendCancelRequestAsync(requestId).ConfigureAwait(false);
        _pendingOutgoingRequestId = null;
        Post(() =>
        {
            IsConnecting = false;
            StatusText = Status == SignalingStatus.Ready ? "Ready" : StatusText;
            ErrorMessage = string.Empty;
        });
    }

    private void CopyId()
    {
        if (!ConnectionId.IsValid(_localId))
        {
            return;
        }

        try
        {
            Clipboard.SetText(FormattedLocalId);
            NoticeMessage = "ID copied to clipboard.";
            ErrorMessage = string.Empty;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Clipboard copy failed: {ex.Message}");
            ErrorMessage = "Could not access the clipboard. Please try again.";
        }
    }

    private async Task RefreshServiceStatusAsync()
    {
        bool available = await ServiceClient.IsServiceAvailableAsync().ConfigureAwait(false);
        Post(() =>
        {
            IsServiceAvailable = available;
            UacHelperText = available
                ? "UAC helper service: active (secure desktop ready)"
                : "UAC helper service: not installed (run MLADesk.exe --install-service)";
        });
    }

    private void OnRegistered(string id, string formattedId)
    {
        Post(() =>
        {
            LocalId = id;
            ErrorMessage = string.Empty;
            NoticeMessage = string.Empty;
        });
    }

    private void OnSignalingStatusChanged(SignalingStatus status, string text)
    {
        Post(() =>
        {
            Status = status;
            if (status == SignalingStatus.Ready)
            {
                StatusText = "Ready";
            }
            else if (!IsInSession)
            {
                StatusText = text;
            }

            if (status == SignalingStatus.Disconnected && IsInSession)
            {
                _ = DisconnectAsync("The signaling connection was lost.", sendSessionEnd: false);
            }
        });
    }

    private void OnIncomingRequest(SignalMessage message)
    {
        if (string.IsNullOrEmpty(message.RequestId) || !ConnectionId.IsValid(message.FromId))
        {
            return;
        }

        Post(() =>
        {
            AppLog.Info($"Incoming request {message.RequestId} from {message.FromId}; RequireConsent={_settings.Security.RequireConsent}.");
            if (!_settings.Security.RequireConsent)
            {
                _ = RespondToRequestAsync(message.RequestId!, true);
                return;
            }

            IncomingRequestReceived?.Invoke(new IncomingRequestInfo(
                message.RequestId!,
                message.FromId!,
                ConnectionId.Format(message.FromId)));
        });
    }

    private void OnConnectPending(SignalMessage message)
    {
        Post(() =>
        {
            _pendingOutgoingRequestId = message.RequestId;
            IsConnecting = true;
            StatusText = $"Waiting for {ConnectionId.Format(message.TargetId)} to accept...";
            ErrorMessage = string.Empty;
            NoticeMessage = string.Empty;
            _cancelCommand.RaiseCanExecuteChanged();
        });
    }

    private void OnConnectAccepted(SignalMessage message)
    {
        Post(() => _ = HandleConnectAcceptedAsync(message));
    }

    private void OnConnectDeclined(SignalMessage message)
    {
        Post(() =>
        {
            _pendingOutgoingRequestId = null;
            IsConnecting = false;
            StatusText = Status == SignalingStatus.Ready ? "Ready" : StatusText;
            ErrorMessage = message.Reason ?? "The connection was declined.";
        });
    }

    private void OnConnectCancelled(SignalMessage message)
    {
        Post(() =>
        {
            _pendingOutgoingRequestId = null;
            IsConnecting = false;
            StatusText = Status == SignalingStatus.Ready ? "Ready" : StatusText;
        });
    }

    private void OnConnectTimeout(SignalMessage message)
    {
        Post(() =>
        {
            _pendingOutgoingRequestId = null;
            IsConnecting = false;
            StatusText = Status == SignalingStatus.Ready ? "Ready" : StatusText;
            ErrorMessage = message.Reason ?? "The host did not answer in time.";
        });
    }

    private void OnRequestCancelled(SignalMessage message)
    {
        Post(() =>
        {
            if (!string.IsNullOrEmpty(message.RequestId))
            {
                IncomingRequestCancelled?.Invoke(message.RequestId);
                if (_pendingIncomingRequestId == message.RequestId)
                {
                    _pendingIncomingRequestId = null;
                }
            }
        });
    }

    private void OnOfferReceived(SignalMessage message)
    {
        Post(() => _ = HandleOfferAsync(message));
    }

    private void OnAnswerReceived(SignalMessage message)
    {
        Post(() => HandleAnswer(message));
    }

    private void OnIceCandidateReceived(SignalMessage message)
    {
        Post(() =>
        {
            if (message.Candidate == null)
            {
                return;
            }

            WebRtcSession? session = _session;
            if (session != null && session.RequestId == message.RequestId)
            {
                session.AddRemoteIceCandidate(message.Candidate);
            }
            else
            {
                _pendingIceCandidates.Enqueue(message.Candidate);
            }
        });
    }

    private void OnSessionEnded(SignalMessage message)
    {
        Post(() => _ = HandleRemoteSessionEndedAsync(message));
    }

    private void OnErrorReceived(SignalMessage message)
    {
        Post(() =>
        {
            if (message.Code is "TARGET_OFFLINE" or "TARGET_BUSY" or "INVALID_TARGET" or "INVALID_ID" or "ALREADY_IN_SESSION" or "REQUEST_PENDING" or "REQUEST_NOT_FOUND")
            {
                _pendingOutgoingRequestId = null;
                IsConnecting = false;
                StatusText = Status == SignalingStatus.Ready ? "Ready" : StatusText;
            }

            ErrorMessage = message.Message ?? "The signaling server reported an error.";
        });
    }

    private async Task HandleConnectAcceptedAsync(SignalMessage message)
    {
        if (string.IsNullOrEmpty(message.RequestId) || !ConnectionId.IsValid(message.PeerId))
        {
            return;
        }

        SessionRole role = string.Equals(message.Role, "host", StringComparison.OrdinalIgnoreCase)
            ? Models.SessionRole.Host
            : Models.SessionRole.Viewer;

        if (_session != null)
        {
            await _session.CloseAsync("Replaced by a new session.").ConfigureAwait(false);
            _session = null;
        }

        SessionInfo info = new(message.RequestId, message.PeerId!, role);
        WebRtcSession session = new(_settings, role, message.RequestId, message.PeerId!);
        _session = session;
        _sessionInfo = info;
        _pendingOutgoingRequestId = null;
        _pendingIncomingRequestId = null;

        WireSessionEvents(session);

        IsConnecting = false;
        IsInSession = true;
        SessionPeerId = message.PeerId!;
        SessionRole = role;
        SessionStatusText = "Connecting...";
        StatusText = role == Models.SessionRole.Host ? "Session active" : "Connecting to host...";
        ErrorMessage = string.Empty;
        NoticeMessage = string.Empty;

        try
        {
            if (role == Models.SessionRole.Host)
            {
                SessionStarted?.Invoke(info);
                await session.StartHostAsync().ConfigureAwait(false);
            }
            else
            {
                session.StartViewer();
                SessionStarted?.Invoke(info);
            }

            if (role == Models.SessionRole.Viewer && _pendingOfferSdp != null)
            {
                string offer = _pendingOfferSdp;
                _pendingOfferSdp = null;
                await session.HandleOfferAsync(offer).ConfigureAwait(false);
            }

            if (role == Models.SessionRole.Host && _pendingAnswerSdp != null)
            {
                string answer = _pendingAnswerSdp;
                _pendingAnswerSdp = null;
                session.HandleAnswer(answer);
            }

            while (_pendingIceCandidates.Count > 0)
            {
                session.AddRemoteIceCandidate(_pendingIceCandidates.Dequeue());
            }
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "Failed to start the WebRTC session.");
            ErrorMessage = "Could not start the remote session: " + ex.Message;
            await DisconnectAsync("Session start failed.").ConfigureAwait(false);
        }
    }

    private void WireSessionEvents(WebRtcSession session)
    {
        session.LocalIceCandidate += candidate =>
        {
            if (ReferenceEquals(_session, session))
            {
                _ = _signaling.SendIceCandidateAsync(session.RequestId, candidate);
            }
        };

        session.LocalOfferReady += sdp =>
        {
            if (ReferenceEquals(_session, session))
            {
                _ = _signaling.SendOfferAsync(session.RequestId, sdp);
            }
        };

        session.LocalAnswerReady += sdp =>
        {
            if (ReferenceEquals(_session, session))
            {
                _ = _signaling.SendAnswerAsync(session.RequestId, sdp);
            }
        };

        session.StatusChanged += text =>
        {
            Post(() =>
            {
                if (ReferenceEquals(_session, session))
                {
                    SessionStatusText = text;
                }
            });
        };

        session.DataChannelOpenChanged += open =>
        {
            Post(() =>
            {
                if (ReferenceEquals(_session, session))
                {
                    SessionStatusText = open ? "Connected" : "Input channel closed";
                }
            });
        };

        session.Failed += reason =>
        {
            Post(() =>
            {
                if (ReferenceEquals(_session, session))
                {
                    ErrorMessage = reason;
                    _ = DisconnectAsync("Session failed: " + reason);
                }
            });
        };
    }

    private async Task HandleOfferAsync(SignalMessage message)
    {
        if (string.IsNullOrEmpty(message.RequestId) || string.IsNullOrEmpty(message.Sdp))
        {
            return;
        }

        WebRtcSession? session = _session;
        if (session != null && session.RequestId == message.RequestId && session.Role == Models.SessionRole.Viewer)
        {
            await session.HandleOfferAsync(message.Sdp).ConfigureAwait(false);
        }
        else
        {
            _pendingOfferSdp = message.Sdp;
        }
    }

    private void HandleAnswer(SignalMessage message)
    {
        if (string.IsNullOrEmpty(message.RequestId) || string.IsNullOrEmpty(message.Sdp))
        {
            return;
        }

        WebRtcSession? session = _session;
        if (session != null && session.RequestId == message.RequestId && session.Role == Models.SessionRole.Host)
        {
            session.HandleAnswer(message.Sdp);
        }
        else
        {
            _pendingAnswerSdp = message.Sdp;
        }
    }

    private async Task HandleRemoteSessionEndedAsync(SignalMessage message)
    {
        WebRtcSession? session = _session;
        if (session == null)
        {
            return;
        }

        if (!string.IsNullOrEmpty(message.RequestId) && session.RequestId != message.RequestId)
        {
            return;
        }

        await DisconnectAsync(message.Reason ?? "The remote session ended.", sendSessionEnd: false).ConfigureAwait(false);
    }

    private void Post(Action action)
    {
        if (_uiContext != null && SynchronizationContext.Current != _uiContext)
        {
            _uiContext.Post(_ =>
            {
                if (!_isShuttingDown)
                {
                    action();
                }
            }, null);
        }
        else
        {
            action();
        }
    }

    private static string FilterIdInput(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        char[] buffer = new char[Math.Min(11, value.Length)];
        int count = 0;
        foreach (char c in value)
        {
            if (char.IsDigit(c) || c is ' ' or '-')
            {
                if (count < buffer.Length)
                {
                    buffer[count++] = c;
                }
            }
        }

        return new string(buffer, 0, count);
    }

}
