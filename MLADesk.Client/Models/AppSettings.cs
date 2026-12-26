namespace MLADesk.Client.Models;

public sealed class AppSettings
{
    public SignalingSettings Signaling { get; set; } = new();
    public WebRtcSettings WebRtc { get; set; } = new();
    public CaptureSettings Capture { get; set; } = new();
    public SecuritySettings Security { get; set; } = new();
    public UiSettings Ui { get; set; } = new();

    public void Normalize()
    {
        Signaling ??= new SignalingSettings();
        WebRtc ??= new WebRtcSettings();
        Capture ??= new CaptureSettings();
        Security ??= new SecuritySettings();
        Ui ??= new UiSettings();

        if (string.IsNullOrWhiteSpace(Signaling.Url))
        {
            Signaling.Url = AppConfig.SignalingUrl;
        }

        Signaling.ReconnectDelaySeconds = Math.Clamp(Signaling.ReconnectDelaySeconds, 1, 60);
        Signaling.RequestTimeoutSeconds = Math.Clamp(Signaling.RequestTimeoutSeconds, 10, 600);
        Signaling.PingIntervalSeconds = Math.Clamp(Signaling.PingIntervalSeconds, 5, 120);

        WebRtc.IceServers ??= new List<IceServerSettings>();
        WebRtc.IceServers.RemoveAll(server => server == null);
        foreach (IceServerSettings server in WebRtc.IceServers)
        {
            server.Urls ??= Array.Empty<string>();
            server.Urls = server.Urls.Where(url => !string.IsNullOrWhiteSpace(url)).Select(url => url.Trim()).ToArray();
        }

        WebRtc.TargetBitrateKbps = Math.Clamp(WebRtc.TargetBitrateKbps, 250, 20_000);
        WebRtc.MaxFrameRate = Math.Clamp(WebRtc.MaxFrameRate, 5, 60);
        WebRtc.EncoderSpeed = Math.Clamp(WebRtc.EncoderSpeed, 5, 9);
        WebRtc.KeyFrameIntervalFrames = Math.Clamp(WebRtc.KeyFrameIntervalFrames, 30, 3600);
        WebRtc.EncoderThreads = Math.Clamp(WebRtc.EncoderThreads, 0, 32);

        Capture.MonitorIndex = Math.Max(0, Capture.MonitorIndex);
        Capture.MaxWidth = Math.Clamp(Capture.MaxWidth, 640, 7680);
        Capture.MaxHeight = Math.Clamp(Capture.MaxHeight, 360, 4320);
    }
}

public sealed class SignalingSettings
{
    public string Url { get; set; } = AppConfig.SignalingUrl;
    public int ReconnectDelaySeconds { get; set; } = AppConfig.ReconnectDelaySeconds;
    public int RequestTimeoutSeconds { get; set; } = AppConfig.RequestTimeoutSeconds;
    public int PingIntervalSeconds { get; set; } = AppConfig.PingIntervalSeconds;
}

public sealed class WebRtcSettings
{
    public List<IceServerSettings> IceServers { get; set; } = new();
    public bool ForceRelay { get; set; }
    public int TargetBitrateKbps { get; set; } = AppConfig.TargetBitrateKbps;
    public int MaxFrameRate { get; set; } = AppConfig.MaxFrameRate;
    public int EncoderSpeed { get; set; } = AppConfig.EncoderSpeed;
    public int KeyFrameIntervalFrames { get; set; } = AppConfig.KeyFrameIntervalFrames;
    public int EncoderThreads { get; set; }
}

public sealed class IceServerSettings
{
    public bool Enabled { get; set; } = true;
    public string[] Urls { get; set; } = Array.Empty<string>();
    public string? Username { get; set; }
    public string? Credential { get; set; }
}

public sealed class CaptureSettings
{
    public int MonitorIndex { get; set; }
    public int MaxWidth { get; set; } = AppConfig.MaxWidth;
    public int MaxHeight { get; set; } = AppConfig.MaxHeight;
    public bool DrawCursor { get; set; } = true;
}

public sealed class SecuritySettings
{
    public bool AllowRemoteInput { get; set; } = true;
    public bool RequireConsent { get; set; } = true;
}

public sealed class UiSettings
{
    public bool MinimizeToTrayOnClose { get; set; } = true;
}
