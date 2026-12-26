<p align="center">
  <img src="docs/assets/banner.png" alt="MLADesk - Secure remote desktop. Free. Open source. Portable." width="100%">
</p>

<p align="center">
  <a href="https://github.com/malik-cat/MLADesk/releases/latest"><img alt="Download MLADesk" src="https://img.shields.io/badge/Download-MLADesk.exe-2563EB?style=for-the-badge&logo=windows&logoColor=white"></a>
  <a href="LICENSE"><img alt="MIT License" src="https://img.shields.io/badge/License-MIT-16A34A?style=for-the-badge"></a>
  <a href="https://github.com/malik-cat/MLADesk/stargazers"><img alt="GitHub stars" src="https://img.shields.io/github/stars/malik-cat/MLADesk?style=for-the-badge&logo=github"></a>
  <a href="https://github.com/malik-cat/MLADesk/issues"><img alt="Issues welcome" src="https://img.shields.io/badge/Issues-welcome-8B5CF6?style=for-the-badge&logo=github"></a>
</p>

<p align="center">
  <img alt=".NET 8" src="https://img.shields.io/badge/.NET-8.0-512BD4?logo=dotnet&logoColor=white">
  <img alt="Windows 10 and 11 x64" src="https://img.shields.io/badge/Windows-10%20%7C%2011%20x64-0078D6?logo=windows&logoColor=white">
  <img alt="WebRTC DTLS-SRTP" src="https://img.shields.io/badge/WebRTC-DTLS--SRTP-0EA5E9">
  <img alt="VP8 royalty-free codec" src="https://img.shields.io/badge/VP8-Royalty--Free-22C55E">
  <img alt="Single-file portable exe" src="https://img.shields.io/badge/Portable-Single%20EXE-F59E0B">
  <img alt="Open source" src="https://img.shields.io/badge/Open%20Source-MIT-0F172A">
</p>

<p align="center">
  <strong>Your desk. Your ID. Your infrastructure.</strong><br>
  A free, open-source remote desktop for Windows that feels simple like AnyDesk — without paid SDKs, proprietary codecs, or monthly subscriptions.
</p>

<p align="center">
  <a href="https://github.com/malik-cat/MLADesk/releases/latest"><strong>⬇️ Download for Windows</strong></a>
  &nbsp;•&nbsp;
  <a href="deploy/README.md"><strong>🚀 Deploy the server</strong></a>
  &nbsp;•&nbsp;
  <a href="https://github.com/malik-cat/MLADesk/issues"><strong>💬 Report an issue</strong></a>
</p>

---

## Why MLADesk?

Most remote desktop tools are either expensive, closed-source, or force you through someone else's cloud. MLADesk gives you the full stack — client, signaling server, and TURN relay — under your control.

- **Free forever, no paid SDKs** — MIT-licensed client and server. No proprietary codecs. No license keys.
- **One portable executable** — `MLADesk.exe` is a single-file, self-contained Windows app. No installer, no .NET runtime download, no loose DLLs, no config file.
- **Consent first** — incoming connections never auto-start. The host sees a clear **Accept / Decline** dialog before any screen or input is shared.
- **Built for the real internet** — WebRTC with DTLS-SRTP encryption, public STUN, and optional self-hosted coturn for strict/symmetric NATs.
- **Smooth Windows capture** — DXGI Desktop Duplication with hardware cursor compositing, VP8 video, and a GDI fallback.
- **Full control when you need it** — mouse, wheel, keyboard, and Ctrl+Alt+Del over a WebRTC data channel, plus one-click **Run as Administrator**.
- **Yours to self-host** — a lightweight ASP.NET Core signaling server and a Docker Compose deployment with Caddy TLS and coturn.

<p align="center">
  <img src="docs/assets/dashboard.png" alt="MLADesk main dashboard - This Desk and Remote Desk" width="900">
  <br>
  <sub><strong>One clean window.</strong> Host and helper are the same app. Share your ID or connect to someone else's.</sub>
</p>

---

## Features at a glance

| | |
|---|---|
| **9-digit connection ID** | Unique ID formatted as `XXX XXX XXX` with one-click **Copy ID**. |
| **Mandatory consent** | Requester ID, warning message, **Accept** and **Decline** buttons, topmost dialog. |
| **WebRTC video** | `SIPSorcery` peer connection with VP8 encoding/decoding through `SIPSorceryMedia.Encoders`. |
| **DXGI capture** | `Vortice.Direct3D11` + `Vortice.DXGI` Desktop Duplication with cursor overlay and GDI fallback. |
| **Remote input** | Mouse move, left/right/middle click, wheel, keyboard scan codes, and Ctrl+Alt+Del over a data channel. |
| **Viewer window** | Resizable `MLADesk - Remote Session` window with Disconnect, Fullscreen, and Send Ctrl+Alt+Del. |
| **Tray integration** | Tooltip, Open, Copy ID, Disconnect, and Exit. |
| **Admin mode** | Starts as `asInvoker`; **Run as Administrator** relaunches the same exe with `Verb="runas"`. |
| **UAC helper (optional)** | LocalSystem service for `SendSAS` and secure-desktop capture/input on `WinSta0\Winlogon`. |
| **Branding** | Official MLADesk logo in the executable, windows, header, permission dialog, viewer, and tray. |

---

## How it works

```mermaid
flowchart LR
    Host["🖥️ Host PC<br/>MLADesk.exe"]
    Helper["🎧 Helper PC<br/>MLADesk.exe"]
    Signal["☁️ MLADesk.Server<br/>WebSocket signaling"]
    Turn["🔁 coturn<br/>TURN relay (optional)"]

    Host <-->|"register ID, consent, SDP, ICE"| Signal
    Helper <-->|"register ID, request, SDP, ICE"| Signal
    Helper <==>|"encrypted WebRTC<br/>VP8 video + input data channel"| Host
    Helper -.->|"strict NAT fallback"| Turn
    Turn -.-> Host
```

1. Both apps connect to `MLADesk.Server` and receive a random 9-digit ID.
2. The helper enters the host's ID and sends a connection request.
3. The host sees the requester's ID and chooses **Accept** or **Decline**.
4. After **Accept**, the two apps exchange WebRTC SDP/ICE through the signaling server.
5. Video and input then flow over an encrypted peer-to-peer WebRTC connection. The signaling server is not in the media path.
6. On strict or symmetric NATs, coturn relays the encrypted media.

---

## Download & try it

### Option A — Download the release

Go to **[Releases](https://github.com/malik-cat/MLADesk/releases/latest)** and download:

- `MLADesk.exe` — portable client
- `MLADesk.Server.exe` — portable signaling server

> **Note:** The default build points to `ws://localhost:8080/ws` for local testing. To connect across cities/countries, deploy the server and set `AppConfig.SignalingUrl` to your public `wss://` address, then rebuild with `Publish.bat` (or set `MLADESK_SIGNALING_URL` before launching).

### Option B — Build the portable client

Requirements: .NET 8 SDK on the build machine.

```bat
Publish.bat
```

Output:

```text
Release_Portable\MLADesk.exe
```

The folder is verified to contain only `MLADesk.exe` (about 75 MB). Copy that single file to any Windows 10/11 x64 PC and double-click it.

---

## Deploy the server for global connections

The recommended free setup is an **Oracle Cloud Always Free VM** running Docker Compose:

```text
Oracle Cloud VM (Ubuntu)
  ├── signaling   → MLADesk.Server (ASP.NET Core 8)
  ├── caddy       → HTTPS + wss://your-domain/ws
  └── coturn      → STUN/TURN relay (UDP 3478 + 49160-49200)
```

**Full step-by-step guide:** [`deploy/README.md`](deploy/README.md)

Then set your public URL in `MLADesk.Client/AppConfig.cs`:

```csharp
public const string SignalingUrl = "wss://desk.yourdomain.com/ws";

public const bool TurnEnabled = true;
public static readonly string[] TurnUrls =
{
    "turn:desk.yourdomain.com:3478?transport=udp",
    "turn:desk.yourdomain.com:3478?transport=tcp"
};
public const string TurnUsername = "mladesk";
public const string TurnCredential = "your-strong-password";
```

Run `Publish.bat` again and share `Release_Portable\MLADesk.exe`.

---

## Configuration

No external `appsettings.json` is needed by the portable client. Defaults live in [`MLADesk.Client/AppConfig.cs`](MLADesk.Client/AppConfig.cs):

| Constant | Default | Purpose |
|---|---|---|
| `SignalingUrl` | `ws://localhost:8080/ws` | WebSocket signaling endpoint |
| `StunUrls` | Google + Cloudflare STUN | Public NAT traversal |
| `TurnEnabled` | `false` | Enable your self-hosted coturn |
| `TurnUrls` | `turn:turn.example.com:3478...` | TURN relay URLs |
| `TurnUsername` / `TurnCredential` | example values | TURN long-term credentials |
| `ForceRelay` | `false` | Force media through TURN |
| `TargetBitrateKbps` | `4000` | VP8 target bitrate |
| `MaxFrameRate` | `30` | Capture/encode frame rate |
| `MaxWidth` / `MaxHeight` | `1920` / `1080` | Capture downscale limit |
| `RequireConsent` | `true` | Mandatory host approval |
| `AllowRemoteInput` | `true` | Enable remote mouse/keyboard |

Runtime overrides (no rebuild required):

```powershell
$env:MLADESK_SIGNALING_URL = "wss://desk.yourdomain.com/ws"
$env:MLADESK_TURN_ENABLED = "true"
$env:MLADESK_TURN_URL = "turn:desk.yourdomain.com:3478?transport=udp,turn:desk.yourdomain.com:3478?transport=tcp"
$env:MLADESK_TURN_USERNAME = "mladesk"
$env:MLADESK_TURN_CREDENTIAL = "your-strong-password"
.\MLADesk.exe
```

You can also bake a signaling URL at publish time without editing source:

```powershell
dotnet publish MLADesk.Client\MLADesk.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:IncludeAllContentForSelfExtract=true -p:EnableCompressionInSingleFile=true `
  -p:AssemblyName=MLADesk -p:MlADeskSignalingUrl=wss://desk.yourdomain.com/ws `
  -p:DebugType=None -p:DebugSymbols=false -o Release_Portable
```

---

## Security & privacy

- **Explicit consent is mandatory.** Screen capture and input start only after the host clicks **Accept**.
- **Encrypted media.** WebRTC uses DTLS-SRTP. The signaling server only relays SDP/ICE; it never sees the desktop stream.
- **TURN stays encrypted.** coturn relays encrypted packets; it does not decrypt them.
- **Self-hosted control.** You own the signaling server, TURN credentials, and logs.
- **Least privilege by default.** The client starts as `asInvoker`; elevation is an explicit user action.
- **Optional UAC helper.** The LocalSystem service is opt-in and can be removed with `MLADesk.exe --uninstall-service`.
- **No hidden extras.** MLADesk does not include audio streaming, file transfer, or clipboard sync.

> Treat your 9-digit ID like a session invite. Decline requests from people you do not know.

---

## Administrator mode and UAC

- `app.manifest` uses `requestedExecutionLevel level="asInvoker"` so double-clicking `MLADesk.exe` never triggers a UAC prompt.
- The header badge shows **Standard Mode** or **Admin Mode (Full Control)**.
- **Run as Administrator** calls `AdminHelper.RelaunchAsAdministrator()`, starting the same `Environment.ProcessPath` with `Verb="runas"`.
- Admin Mode allows remote input into elevated windows such as Task Manager and installers.
- For **Send Ctrl+Alt+Del** and UAC secure-desktop capture, install the optional LocalSystem service from an elevated prompt:

```powershell
.\MLADesk.exe --install-service
```

Remove it with:

```powershell
.\MLADesk.exe --uninstall-service
```

---

## Tech stack

| Layer | Technology |
|---|---|
| Client UI | WPF, .NET 8, C# 12 |
| Portable packaging | .NET single-file, self-contained, compressed, native DLL extraction |
| WebRTC | [SIPSorcery](https://github.com/sipsorcery-org/sipsorcery) |
| VP8 codec | [SIPSorceryMedia.Encoders](https://github.com/sipsorcery-org/SIPSorceryMedia.Encoders) (libvpx `vpxmd.dll` bundled) |
| Screen capture | [Vortice.Windows](https://github.com/amerkoleci/Vortice.Windows) — Direct3D 11 + DXGI Desktop Duplication |
| Input injection | Win32 `SendInput` |
| Signaling server | ASP.NET Core 8, WebSockets, JSON protocol |
| Deployment | Docker Compose, Caddy (automatic TLS), coturn |
| Icon artwork | Official MLADesk artwork (`MLADesk.jpg` → multi-size `MLADesk.ico` / `MLADesk.png`) |

---

## Project structure

```text
MLADesk/
├── MLADesk.sln
├── Publish.bat                  Portable single-file client build
├── Dockerfile                   Signaling server image
├── docs/assets/                 Banner, logo, dashboard screenshot
├── Shared/
│   ├── SignalingProtocol.cs     JSON signaling protocol + 9-digit ID helpers
│   └── InputProtocol.cs         Binary input messages
├── MLADesk.Client/              WPF client (MLADesk.csproj)
│   ├── AppConfig.cs             Embedded server/STUN/TURN/video defaults
│   ├── app.manifest             asInvoker + PerMonitorV2 DPI
│   ├── MainWindow.xaml(.cs)     Dashboard + consent queue
│   ├── PermissionWindow.xaml    Accept / Decline dialog
│   ├── ViewerWindow.xaml(.cs)   Remote session + toolbar + input
│   ├── Services/                WebRTC, DXGI capture, input, admin, secure desktop, tray
│   └── Assets/                  Official MLADesk.ico + MLADesk.png
├── MLADesk.Server/              ASP.NET Core 8 WebSocket signaling server
└── deploy/                      Docker Compose + Caddy + coturn + Oracle Cloud guide
```

---

## Contributing

Contributions, bug reports, and deployment feedback are welcome.

1. Fork the repository.
2. Create a branch: `git checkout -b feature/your-feature`.
3. Build and test: `dotnet build MLADesk.sln -c Release`.
4. Open a pull request with a clear description and screenshots for UI changes.

If MLADesk is useful to you, **star the repo** — it helps other people discover a free, self-hosted alternative.

---

## License

MLADesk is released under the **MIT License**. See [`LICENSE`](LICENSE).

Third-party components and licenses are listed in [`THIRD-PARTY-NOTICES.md`](THIRD-PARTY-NOTICES.md).

<p align="center">
  <img src="docs/assets/logo.png" alt="MLADesk logo" width="72">
  <br>
  <strong>MLADesk</strong> — Secure remote desktop. Free. Open source. Portable.
</p>
