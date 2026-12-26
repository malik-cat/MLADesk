using System.Reflection;
using MLADesk.Client.Models;

namespace MLADesk.Client;

/// <summary>
/// Embedded configuration for the portable MLADesk.exe. No external appsettings.json
/// is required. Change the constants below (or set the optional MLADESK_* environment
/// variables) before publishing to point at your own signaling and TURN servers.
/// </summary>
public static class AppConfig
{
    public const string AppName = "MLADesk";
    public const string AppVersion = "1.0.0";

    // Signaling server. Local default for testing; use wss://your-domain/ws in production.
    public const string SignalingUrl = "ws://localhost:8080/ws";
    public const int ReconnectDelaySeconds = 3;
    public const int RequestTimeoutSeconds = 60;
    public const int PingIntervalSeconds = 20;

    // Public STUN servers. These are free and require no account.
    public static readonly string[] StunUrls =
    {
        "stun:stun.l.google.com:19302",
        "stun:stun1.l.google.com:19302",
        "stun:stun.cloudflare.com:3478"
    };

    // Self-hosted coturn relay. Disabled by default; enable it for strict/symmetric NATs.
    public const bool TurnEnabled = false;
    public static readonly string[] TurnUrls =
    {
        "turn:turn.example.com:3478?transport=udp",
        "turn:turn.example.com:3478?transport=tcp"
    };
    public const string TurnUsername = "mladesk";
    public const string TurnCredential = "replace-with-a-strong-password";
    public const bool ForceRelay = false;

    // Video and capture defaults.
    public const int TargetBitrateKbps = 4000;
    public const int MaxFrameRate = 30;
    public const int EncoderSpeed = 7;
    public const int KeyFrameIntervalFrames = 120;
    public const int EncoderThreads = 0;
    public const int MonitorIndex = 0;
    public const int MaxWidth = 1920;
    public const int MaxHeight = 1080;
    public const bool DrawCursor = true;

    // Security and UI defaults.
    public const bool AllowRemoteInput = true;
    public const bool RequireConsent = true;
    public const bool MinimizeToTrayOnClose = true;

    public static AppSettings CreateSettings()
    {
        string signalingUrl = GetEmbeddedSignalingUrl() ?? SignalingUrl;
        if (Environment.GetEnvironmentVariable("MLADESK_SIGNALING_URL") is { Length: > 0 } envSignaling)
        {
            signalingUrl = envSignaling.Trim();
        }

        bool turnEnabled = TurnEnabled;
        if (bool.TryParse(Environment.GetEnvironmentVariable("MLADESK_TURN_ENABLED"), out bool envTurnEnabled))
        {
            turnEnabled = envTurnEnabled;
        }

        string[] turnUrls = TurnUrls;
        string? envTurnUrls = Environment.GetEnvironmentVariable("MLADESK_TURN_URL");
        if (!string.IsNullOrWhiteSpace(envTurnUrls))
        {
            turnUrls = envTurnUrls.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            turnEnabled = true;
        }

        string turnUsername = Environment.GetEnvironmentVariable("MLADESK_TURN_USERNAME") is { Length: > 0 } envUser
            ? envUser
            : TurnUsername;
        string turnCredential = Environment.GetEnvironmentVariable("MLADESK_TURN_CREDENTIAL") is { Length: > 0 } envCredential
            ? envCredential
            : TurnCredential;

        bool forceRelay = ForceRelay;
        if (bool.TryParse(Environment.GetEnvironmentVariable("MLADESK_FORCE_RELAY"), out bool envForceRelay))
        {
            forceRelay = envForceRelay;
        }

        AppSettings settings = new()
        {
            Signaling = new SignalingSettings
            {
                Url = signalingUrl,
                ReconnectDelaySeconds = ReconnectDelaySeconds,
                RequestTimeoutSeconds = RequestTimeoutSeconds,
                PingIntervalSeconds = PingIntervalSeconds
            },
            WebRtc = new WebRtcSettings
            {
                IceServers = new List<IceServerSettings>
                {
                    new()
                    {
                        Enabled = true,
                        Urls = StunUrls.ToArray(),
                        Username = string.Empty,
                        Credential = string.Empty
                    },
                    new()
                    {
                        Enabled = turnEnabled && turnUrls.Length > 0,
                        Urls = turnUrls.ToArray(),
                        Username = turnUsername,
                        Credential = turnCredential
                    }
                },
                ForceRelay = forceRelay,
                TargetBitrateKbps = TargetBitrateKbps,
                MaxFrameRate = MaxFrameRate,
                EncoderSpeed = EncoderSpeed,
                KeyFrameIntervalFrames = KeyFrameIntervalFrames,
                EncoderThreads = EncoderThreads
            },
            Capture = new CaptureSettings
            {
                MonitorIndex = MonitorIndex,
                MaxWidth = MaxWidth,
                MaxHeight = MaxHeight,
                DrawCursor = DrawCursor
            },
            Security = new SecuritySettings
            {
                AllowRemoteInput = AllowRemoteInput,
                RequireConsent = RequireConsent
            },
            Ui = new UiSettings
            {
                MinimizeToTrayOnClose = MinimizeToTrayOnClose
            }
        };

        settings.Normalize();
        return settings;
    }

    private static string? GetEmbeddedSignalingUrl()
    {
        return typeof(AppConfig).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute =>
                attribute.Key == "MlADeskSignalingUrl" &&
                !string.IsNullOrWhiteSpace(attribute.Value))
            ?.Value;
    }
}
