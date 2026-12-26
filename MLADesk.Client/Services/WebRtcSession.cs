using System.Diagnostics;
using System.Net;
using MLADesk.Client.Models;
using MLADesk.Protocol;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;
using SIPSorceryMedia.Encoders;

namespace MLADesk.Client.Services;

/// <summary>
/// One WebRTC remote desktop session. The host offers a send-only VP8 video track and
/// an ordered "input" data channel. The viewer answers with a receive-only track,
/// decodes VP8 into RGB frames and sends mouse/keyboard messages over the data channel.
/// </summary>
public sealed class WebRtcSession : IAsyncDisposable
{
    // SIPSorceryMedia.Encoders 10.0.4 was compiled against an older Abstractions
    // enum layout, so its SupportedFormats list reports the wrong codec name.
    // Build the VP8 format explicitly so SDP always negotiates rtpmap:96 VP8/90000.
    private static readonly VideoFormat Vp8Format = new(VideoCodecsEnum.VP8, 96, 90000, string.Empty)
    {
        FormatName = "VP8"
    };

    private readonly AppSettings _settings;
    private readonly SessionRole _role;
    private readonly string _requestId;
    private readonly string _peerId;
    private readonly RTCPeerConnection _pc;

    private readonly VpxVideoEncoder? _codec;
    private readonly InputController? _inputController;

    private readonly object _codecLock = new();
    private readonly object _dataChannelLock = new();
    private readonly object _videoSendLock = new();
    private readonly object _candidateLock = new();
    private readonly Queue<IceCandidateDto> _pendingRemoteCandidates = new();

    private RTCDataChannel? _dataChannel;
    private SecureHelperHost? _secureHelper;
    private Thread? _captureThread;
    private CancellationTokenSource _captureCts = new();

    private bool _remoteDescriptionSet;
    private int _closed;
    private int _failed;
    private int _dataChannelOpen;
    private int _pictures;
    private int _secureActive;
    private volatile bool _forceKeyFrame;

    private byte[] _lastFrame = Array.Empty<byte>();
    private int _lastFrameWidth;
    private int _lastFrameHeight;
    private bool _hasLastFrame;
    private long _lastEncodeTicks;

    private uint _remoteSsrc;
    private ushort _lastSequenceNumber;
    private bool _haveSequenceNumber;
    private long _lastKeyFrameRequestTicks = long.MinValue / 2;

    public WebRtcSession(AppSettings settings, SessionRole role, string requestId, string peerId)
    {
        _settings = settings;
        _role = role;
        _requestId = requestId;
        _peerId = peerId;

        _pc = new RTCPeerConnection(BuildRtcConfiguration(settings.WebRtc));
        WirePeerConnectionEvents();

        _codec = new VpxVideoEncoder
        {
            TargetKbps = (uint)settings.WebRtc.TargetBitrateKbps
        };

        if (role == SessionRole.Host)
        {
            _inputController = new InputController(settings.Security.AllowRemoteInput);
        }
        else
        {
            _pc.OnVideoFrameReceived += OnVideoFrameReceived;
            _pc.OnRtpPacketReceived += OnRtpPacketReceived;
        }
    }

    public SessionRole Role => _role;
    public string RequestId => _requestId;
    public string PeerId => _peerId;
    public bool IsDataChannelOpen => Volatile.Read(ref _dataChannelOpen) != 0;
    public bool IsSecureDesktopActive => Volatile.Read(ref _secureActive) != 0;

    public event Action<IceCandidateDto>? LocalIceCandidate;
    public event Action<string>? LocalOfferReady;
    public event Action<string>? LocalAnswerReady;
    public event Action<string>? StatusChanged;
    public event Action<bool>? DataChannelOpenChanged;
    public event Action<DecodedFrame>? FrameDecoded;
    public event Action<string>? Failed;

    /// <summary>Raised for every data-channel payload received by the host (diagnostics).</summary>
    public event Action<byte[]>? RawDataReceived;

    public async Task StartHostAsync()
    {
        if (_role != SessionRole.Host || _codec == null)
        {
            throw new InvalidOperationException("StartHostAsync is only valid on the host side.");
        }

        MediaStreamTrack videoTrack = new(new List<VideoFormat> { Vp8Format }, MediaStreamStatusEnum.SendOnly);
        _pc.addTrack(videoTrack);

        RTCDataChannel dataChannel = await _pc.createDataChannel("input", new RTCDataChannelInit { ordered = true }).ConfigureAwait(false);
        AttachDataChannel(dataChannel);

        RTCSessionDescriptionInit offer = _pc.createOffer(new RTCOfferOptions());
        SetDescriptionResultEnum result = await _pc.setLocalDescription(offer).ConfigureAwait(false);
        if (result != SetDescriptionResultEnum.OK)
        {
            Fail($"Could not create the WebRTC offer: {result}.");
            return;
        }

        if (string.IsNullOrEmpty(offer.sdp))
        {
            Fail("The WebRTC offer did not contain an SDP description.");
            return;
        }

        LocalOfferReady?.Invoke(offer.sdp);
    }

    public void StartViewer()
    {
        if (_role != SessionRole.Viewer || _codec == null)
        {
            throw new InvalidOperationException("StartViewer is only valid on the viewer side.");
        }

        MediaStreamTrack videoTrack = new(new List<VideoFormat> { Vp8Format }, MediaStreamStatusEnum.RecvOnly);
        _pc.addTrack(videoTrack);
    }

    public async Task HandleOfferAsync(string sdp)
    {
        if (_role != SessionRole.Viewer || string.IsNullOrWhiteSpace(sdp))
        {
            return;
        }

        SetDescriptionResultEnum remoteResult = _pc.setRemoteDescription(new RTCSessionDescriptionInit
        {
            type = RTCSdpType.offer,
            sdp = sdp
        });

        if (remoteResult != SetDescriptionResultEnum.OK)
        {
            Fail($"Could not apply the remote offer: {remoteResult}.");
            return;
        }

        lock (_candidateLock)
        {
            _remoteDescriptionSet = true;
        }

        ApplyPendingRemoteCandidates();

        RTCSessionDescriptionInit answer = _pc.createAnswer(new RTCAnswerOptions());
        SetDescriptionResultEnum localResult = await _pc.setLocalDescription(answer).ConfigureAwait(false);
        if (localResult != SetDescriptionResultEnum.OK)
        {
            Fail($"Could not create the WebRTC answer: {localResult}.");
            return;
        }

        if (string.IsNullOrEmpty(answer.sdp))
        {
            Fail("The WebRTC answer did not contain an SDP description.");
            return;
        }

        LocalAnswerReady?.Invoke(answer.sdp);
    }

    public void HandleAnswer(string sdp)
    {
        if (_role != SessionRole.Host || string.IsNullOrWhiteSpace(sdp))
        {
            return;
        }

        SetDescriptionResultEnum result = _pc.setRemoteDescription(new RTCSessionDescriptionInit
        {
            type = RTCSdpType.answer,
            sdp = sdp
        });

        if (result != SetDescriptionResultEnum.OK)
        {
            Fail($"Could not apply the remote answer: {result}.");
            return;
        }

        lock (_candidateLock)
        {
            _remoteDescriptionSet = true;
        }

        ApplyPendingRemoteCandidates();
    }

    public void AddRemoteIceCandidate(IceCandidateDto candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate.Candidate))
        {
            return;
        }

        lock (_candidateLock)
        {
            if (!_remoteDescriptionSet)
            {
                _pendingRemoteCandidates.Enqueue(candidate);
                return;
            }
        }

        AddIceCandidateCore(candidate);
    }

    public void SendInput(byte[] data)
    {
        if (_role != SessionRole.Viewer || data.Length == 0)
        {
            return;
        }

        RTCDataChannel? channel = _dataChannel;
        if (channel == null || channel.readyState != RTCDataChannelState.open)
        {
            return;
        }

        lock (_dataChannelLock)
        {
            try
            {
                channel.send(data, 0, data.Length);
            }
            catch (Exception ex)
            {
                AppLog.Warn($"Input send failed: {ex.Message}");
            }
        }
    }

    public void SendCtrlAltDel()
    {
        SendInput(InputProtocol.Control(RemoteControlCommand.CtrlAltDel));
    }

    public async Task CloseAsync(string reason)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }

        _captureCts.Cancel();

        try
        {
            _pc.Close(reason);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Peer connection close failed: {ex.Message}");
        }

        if (_captureThread != null && _captureThread.IsAlive && Thread.CurrentThread.ManagedThreadId != _captureThread.ManagedThreadId)
        {
            _captureThread.Join(TimeSpan.FromSeconds(2));
        }

        SecureHelperHost? helper = Interlocked.Exchange(ref _secureHelper, null);
        if (helper != null)
        {
            await helper.DisposeAsync().ConfigureAwait(false);
        }

        _inputController?.Dispose();

        lock (_codecLock)
        {
            _codec?.Dispose();
        }

        _pc.Dispose();
        _captureCts.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        await CloseAsync("Session closed.").ConfigureAwait(false);
    }

    private static RTCConfiguration BuildRtcConfiguration(WebRtcSettings settings)
    {
        RTCConfiguration configuration = new()
        {
            iceServers = new List<RTCIceServer>(),
            X_ICEIncludeAllInterfaceAddresses = true,
            X_GatherTimeoutMs = 15_000
        };

        foreach (IceServerSettings server in settings.IceServers)
        {
            if (!server.Enabled)
            {
                continue;
            }

            foreach (string url in server.Urls)
            {
                if (string.IsNullOrWhiteSpace(url))
                {
                    continue;
                }

                configuration.iceServers.Add(new RTCIceServer
                {
                    urls = url,
                    username = server.Username ?? string.Empty,
                    credential = server.Credential ?? string.Empty,
                    credentialType = RTCIceCredentialType.password
                });
            }
        }

        if (settings.ForceRelay)
        {
            configuration.iceTransportPolicy = RTCIceTransportPolicy.relay;
        }

        return configuration;
    }

    private void WirePeerConnectionEvents()
    {
        _pc.onicecandidate += candidate =>
        {
            if (candidate == null || Volatile.Read(ref _closed) != 0)
            {
                return;
            }

            LocalIceCandidate?.Invoke(new IceCandidateDto
            {
                Candidate = candidate.candidate,
                SdpMid = candidate.sdpMid,
                SdpMLineIndex = candidate.sdpMLineIndex,
                UsernameFragment = candidate.usernameFragment
            });
        };

        _pc.onicecandidateerror += (candidate, error) => AppLog.Warn($"ICE candidate error: {error}");

        _pc.onconnectionstatechange += OnConnectionStateChanged;
        _pc.oniceconnectionstatechange += state =>
        {
            if (Volatile.Read(ref _closed) == 0)
            {
                StatusChanged?.Invoke($"ICE: {state}");
            }
        };

        _pc.ondatachannel += AttachDataChannel;
        _pc.OnReceiveReport += OnReceiveReport;
    }

    private void OnConnectionStateChanged(RTCPeerConnectionState state)
    {
        if (Volatile.Read(ref _closed) != 0)
        {
            return;
        }

        StatusChanged?.Invoke(state switch
        {
            RTCPeerConnectionState.connected => "Connected",
            RTCPeerConnectionState.connecting => "Connecting...",
            RTCPeerConnectionState.disconnected => "Connection interrupted",
            RTCPeerConnectionState.failed => "Connection failed",
            RTCPeerConnectionState.closed => "Disconnected",
            _ => state.ToString()
        });

        if (state == RTCPeerConnectionState.connected)
        {
            if (_role == SessionRole.Host)
            {
                StartCaptureThread();
                _ = StartSecureHelperAsync();
            }
        }
        else if (state == RTCPeerConnectionState.failed)
        {
            Fail("The WebRTC connection failed. A TURN relay may be required on this network.");
        }
        else if (state == RTCPeerConnectionState.disconnected)
        {
            _ = FailIfStillDisconnectedAsync();
        }
    }

    private async Task FailIfStillDisconnectedAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(8)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (Volatile.Read(ref _closed) == 0 && _pc.connectionState == RTCPeerConnectionState.disconnected)
        {
            Fail("The connection to the peer was lost.");
        }
    }

    private void AttachDataChannel(RTCDataChannel channel)
    {
        RTCDataChannel? previous = Interlocked.CompareExchange(ref _dataChannel, channel, null);
        if (previous != null && !ReferenceEquals(previous, channel))
        {
            return;
        }

        channel.onopen += () => OnDataChannelOpen(channel);
        channel.onclose += () => OnDataChannelClosed(channel);
        channel.onerror += message => AppLog.Warn($"Data channel error: {message}");
        channel.onmessage += (_, _, data) => OnDataChannelMessage(data);

        if (channel.readyState == RTCDataChannelState.open)
        {
            OnDataChannelOpen(channel);
        }
    }

    private void OnDataChannelOpen(RTCDataChannel channel)
    {
        if (!ReferenceEquals(channel, _dataChannel) || Volatile.Read(ref _closed) != 0)
        {
            return;
        }

        if (Interlocked.Exchange(ref _dataChannelOpen, 1) == 0)
        {
            StatusChanged?.Invoke("Input channel ready");
            DataChannelOpenChanged?.Invoke(true);
        }
    }

    private void OnDataChannelClosed(RTCDataChannel channel)
    {
        if (!ReferenceEquals(channel, _dataChannel))
        {
            return;
        }

        if (Interlocked.Exchange(ref _dataChannelOpen, 0) != 0)
        {
            DataChannelOpenChanged?.Invoke(false);
        }
    }

    private void OnDataChannelMessage(byte[] data)
    {
        if (data == null || data.Length == 0 || _role != SessionRole.Host)
        {
            return;
        }

        RawDataReceived?.Invoke(data);

        SecureHelperHost? helper = _secureHelper;
        if (helper != null && helper.IsSecureActive)
        {
            _ = helper.SendInputAsync(data);
        }
        else
        {
            _inputController?.HandleMessage(data);
        }
    }

    private void OnReceiveReport(IPEndPoint remoteEndPoint, SDPMediaTypesEnum media, RTCPCompoundPacket report)
    {
        if (_role != SessionRole.Host || media != SDPMediaTypesEnum.video)
        {
            return;
        }

        bool wantsKeyFrame = false;

        if (report.FeedbackMessages != null)
        {
            foreach (RTCPFeedback feedback in report.FeedbackMessages)
            {
                if (feedback.Header.PayloadFeedbackMessageType is PSFBFeedbackTypesEnum.PLI or PSFBFeedbackTypesEnum.FIR)
                {
                    wantsKeyFrame = true;
                    break;
                }
            }
        }

        if (!wantsKeyFrame && report.Feedback != null)
        {
            wantsKeyFrame = report.Feedback.Header.PayloadFeedbackMessageType is PSFBFeedbackTypesEnum.PLI or PSFBFeedbackTypesEnum.FIR;
        }

        if (wantsKeyFrame)
        {
            RequestLocalKeyFrame();
        }
    }

    private void RequestLocalKeyFrame()
    {
        _forceKeyFrame = true;
        lock (_codecLock)
        {
            _codec?.ForceKeyFrame();
        }
    }

    private void StartCaptureThread()
    {
        if (_captureThread != null || Volatile.Read(ref _closed) != 0)
        {
            return;
        }

        _captureThread = new Thread(CaptureThreadProc)
        {
            IsBackground = true,
            Name = "MLADesk-Capture"
        };
        _captureThread.Start();
    }

    private void CaptureThreadProc()
    {
        SecureDesktopHelper.EnsureThreadOnInputDesktop();
        string lastDesktop = SecureDesktopHelper.GetInputDesktopName();
        long lastDesktopCheck = Environment.TickCount64;

        IScreenCapturer? capturer = null;
        byte[]? scaledBuffer = null;
        long frameIntervalTicks = Stopwatch.Frequency / Math.Max(1, _settings.WebRtc.MaxFrameRate);

        try
        {
            while (!_captureCts.IsCancellationRequested && Volatile.Read(ref _closed) == 0)
            {
                if (IsSecureDesktopActive)
                {
                    Thread.Sleep(40);
                    continue;
                }

                if (capturer == null)
                {
                    capturer = ScreenCaptureFactory.Create(_settings.Capture);
                    CaptureBounds bounds = capturer.Bounds;
                    _inputController?.SetCaptureBounds(bounds.Left, bounds.Top, bounds.Width, bounds.Height);
                }

                long now = Environment.TickCount64;
                if (now - lastDesktopCheck >= 500)
                {
                    lastDesktopCheck = now;
                    string currentDesktop = SecureDesktopHelper.GetInputDesktopName();
                    if (!string.IsNullOrEmpty(currentDesktop) && !currentDesktop.Equals(lastDesktop, StringComparison.OrdinalIgnoreCase))
                    {
                        lastDesktop = currentDesktop;
                        SecureDesktopHelper.EnsureThreadOnInputDesktop();
                        capturer.Dispose();
                        capturer = null;
                        continue;
                    }
                }

                bool captured = capturer.TryCaptureFrame(16, out CapturedFrame frame);
                if (!captured)
                {
                    if (_forceKeyFrame && _hasLastFrame)
                    {
                        _forceKeyFrame = false;
                        EncodeAndSend(_lastFrame, _lastFrameWidth, _lastFrameHeight, forceKeyFrame: true);
                    }

                    continue;
                }

                long nowTicks = Stopwatch.GetTimestamp();
                if (nowTicks - _lastEncodeTicks < frameIntervalTicks)
                {
                    continue;
                }

                _lastEncodeTicks = nowTicks;

                FrameScaler.GetTargetSize(frame.Width, frame.Height, _settings.Capture.MaxWidth, _settings.Capture.MaxHeight, out int targetWidth, out int targetHeight);
                byte[] pixels = frame.Bgra;
                int width = frame.Width;
                int height = frame.Height;

                if (targetWidth != width || targetHeight != height)
                {
                    scaledBuffer = FrameScaler.ScaleBgra(frame.Bgra, frame.Width, frame.Height, targetWidth, targetHeight, scaledBuffer);
                    pixels = scaledBuffer;
                    width = targetWidth;
                    height = targetHeight;
                }

                int required = width * height * 4;
                if (_lastFrame.Length != required)
                {
                    _lastFrame = new byte[required];
                }

                Buffer.BlockCopy(pixels, 0, _lastFrame, 0, required);
                _lastFrameWidth = width;
                _lastFrameHeight = height;
                _hasLastFrame = true;

                bool force = _forceKeyFrame;
                _forceKeyFrame = false;
                EncodeAndSend(pixels, width, height, force);
            }
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "Host capture loop failed.");
            Fail("Screen capture failed: " + ex.Message);
        }
        finally
        {
            capturer?.Dispose();
        }
    }

    private void EncodeAndSend(byte[] bgra, int width, int height, bool forceKeyFrame)
    {
        if (_codec == null || Volatile.Read(ref _closed) != 0)
        {
            return;
        }

        byte[]? encoded;
        lock (_codecLock)
        {
            if (forceKeyFrame)
            {
                _codec.ForceKeyFrame();
            }

            encoded = _codec.EncodeVideo(width, height, bgra, VideoPixelFormatsEnum.Bgra, VideoCodecsEnum.VP8);
        }

        if (encoded is not { Length: > 0 } || _pc.connectionState != RTCPeerConnectionState.connected)
        {
            return;
        }

        SendVideoFrame(encoded);
    }

    private void SendVideoFrame(byte[] encoded)
    {
        if (Volatile.Read(ref _closed) != 0 || _pc.connectionState != RTCPeerConnectionState.connected)
        {
            return;
        }

        lock (_videoSendLock)
        {
            try
            {
                _pc.SendVideo(0, encoded);
            }
            catch (Exception ex)
            {
                AppLog.Warn($"Video send failed: {ex.Message}");
            }
        }
    }

    private async Task StartSecureHelperAsync()
    {
        if (_role != SessionRole.Host || Volatile.Read(ref _closed) != 0)
        {
            return;
        }

        string pipeName = SecureHelperHost.CreatePipeName();
        SecureHelperHost helper = new(
            pipeName,
            OnSecureHelperFrame,
            OnSecureHelperStateChanged);

        _secureHelper = helper;
        bool started = await helper.StartAsync().ConfigureAwait(false);
        if (!started)
        {
            if (ReferenceEquals(_secureHelper, helper))
            {
                _secureHelper = null;
            }

            await helper.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void OnSecureHelperFrame(byte[] encodedFrame)
    {
        if (encodedFrame.Length == 0 || Volatile.Read(ref _closed) != 0)
        {
            return;
        }

        SendVideoFrame(encodedFrame);
    }

    private void OnSecureHelperStateChanged(bool active)
    {
        Volatile.Write(ref _secureActive, active ? 1 : 0);

        if (active)
        {
            StatusChanged?.Invoke("Secure desktop (UAC) active");
        }
        else
        {
            RequestLocalKeyFrame();
            StatusChanged?.Invoke("Desktop capture resumed");
        }
    }

    private void OnVideoFrameReceived(IPEndPoint remoteEndPoint, uint timestamp, byte[] frame, VideoFormat format)
    {
        if (_codec == null || _role != SessionRole.Viewer || Volatile.Read(ref _closed) != 0)
        {
            return;
        }

        lock (_codecLock)
        {
            _pictures = 0;
            try
            {
                foreach (VideoSample sample in _codec.DecodeVideo(frame, VideoPixelFormatsEnum.Bgr, VideoCodecsEnum.VP8))
                {
                    _pictures++;
                    int bytesPerPixel = sample.PixelFormat is VideoPixelFormatsEnum.Bgra or VideoPixelFormatsEnum.Rgba ? 4 : 3;
                    int stride = checked((int)sample.Width * bytesPerPixel);
                    if (Volatile.Read(ref _closed) == 0)
                    {
                        FrameDecoded?.Invoke(new DecodedFrame(sample.Sample, (int)sample.Width, (int)sample.Height, stride, sample.PixelFormat));
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn($"VP8 decode failed: {ex.Message}");
            }

            if (_pictures == 0)
            {
                RequestKeyFrame("a frame decoded to no picture");
            }
        }
    }

    private void OnRtpPacketReceived(IPEndPoint remoteEndPoint, SDPMediaTypesEnum media, RTPPacket packet)
    {
        if (media != SDPMediaTypesEnum.video || Volatile.Read(ref _closed) != 0)
        {
            return;
        }

        ushort sequenceNumber = packet.Header.SequenceNumber;

        if (Interlocked.CompareExchange(ref _remoteSsrc, packet.Header.SyncSource, 0) == 0)
        {
            RequestKeyFrame("video started");
        }
        else if (_haveSequenceNumber)
        {
            ushort step = (ushort)(sequenceNumber - _lastSequenceNumber);
            if (step == 0 || step >= 0x8000)
            {
                return;
            }

            if (step > 1)
            {
                RequestKeyFrame($"{step - 1} RTP packets were lost");
            }
        }

        _lastSequenceNumber = sequenceNumber;
        _haveSequenceNumber = true;
    }

    private void RequestKeyFrame(string reason)
    {
        uint remoteSsrc = Volatile.Read(ref _remoteSsrc);
        long now = Environment.TickCount64;
        long last = Interlocked.Read(ref _lastKeyFrameRequestTicks);

        if (remoteSsrc == 0 || now - last < 1000 || Interlocked.CompareExchange(ref _lastKeyFrameRequestTicks, now, last) != last)
        {
            return;
        }

        uint localSsrc = _pc.VideoRtcpSession?.Ssrc ?? 0;

        _ = Task.Run(() =>
        {
            try
            {
                if (Volatile.Read(ref _closed) == 0)
                {
                    _pc.SendRtcpFeedback(SDPMediaTypesEnum.video, new RTCPFeedback(localSsrc, remoteSsrc, PSFBFeedbackTypesEnum.PLI));
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn($"Could not request a key frame ({reason}): {ex.Message}");
            }
        });
    }

    private void ApplyPendingRemoteCandidates()
    {
        List<IceCandidateDto> candidates;
        lock (_candidateLock)
        {
            candidates = _pendingRemoteCandidates.ToList();
            _pendingRemoteCandidates.Clear();
        }

        foreach (IceCandidateDto candidate in candidates)
        {
            AddIceCandidateCore(candidate);
        }
    }

    private void AddIceCandidateCore(IceCandidateDto candidate)
    {
        try
        {
            _pc.addIceCandidate(new RTCIceCandidateInit
            {
                candidate = candidate.Candidate,
                sdpMid = candidate.SdpMid,
                sdpMLineIndex = candidate.SdpMLineIndex,
                usernameFragment = candidate.UsernameFragment
            });
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Could not add remote ICE candidate: {ex.Message}");
        }
    }

    private void Fail(string reason)
    {
        if (Volatile.Read(ref _closed) != 0 || Interlocked.Exchange(ref _failed, 1) != 0)
        {
            return;
        }

        AppLog.Warn($"WebRTC session failed: {reason}");
        Failed?.Invoke(reason);
    }
}
