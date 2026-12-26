# Third-party notices

MLADesk is MIT-licensed. The client and server use the following free and open-source components. No paid SDKs, paid plugins, or proprietary codecs are used.

| Component | Version | License | Use |
|---|---|---|---|
| SIPSorcery | 10.0.23 | BSD-3-Clause | WebRTC peer connection, ICE/STUN/TURN, DTLS-SRTP, SCTP data channel |
| SIPSorceryMedia.Abstractions | 10.0.23 | BSD-3-Clause | Media format and codec abstractions |
| SIPSorceryMedia.Encoders | 10.0.4 | BSD-3-Clause | VP8 encoder/decoder wrapper and bundled `vpxmd.dll` |
| libvpx / vpxmd.dll | bundled by SIPSorceryMedia.Encoders | BSD-3-Clause with patent grant | Royalty-free VP8 codec implementation |
| Vortice.Direct3D11 | 3.9.0 | MIT | Direct3D 11 interop for Desktop Duplication |
| Vortice.DXGI | 3.9.0 | MIT | DXGI adapter/output enumeration and Desktop Duplication |
| Vortice.DirectX / Vortice.Mathematics | 3.9.0 | MIT | Vortice dependencies |
| BouncyCastle.Cryptography | transitive | MIT | TLS/DTLS cryptography used by SIPSorcery |
| Microsoft.Extensions.Logging.Abstractions | 9.0.0 | MIT | Logging abstractions required by SIPSorceryMedia.Encoders |
| System.ServiceProcess.ServiceController | 8.0.1 | MIT | Optional LocalSystem helper service |
| .NET 8 / ASP.NET Core 8 / WPF | 8.0 | MIT | Runtime and web server |
| Caddy (deployment only) | 2.x | Apache-2.0 | Automatic TLS reverse proxy in `deploy/docker-compose.yml` |
| coturn (deployment only) | 4.19.2 | BSD-3-Clause | Self-hosted STUN/TURN relay |

## Notes

- `SIPSorceryMedia.Encoders` ships `vpxmd.dll` (libvpx) as a native content file. The portable client sets `IncludeAllContentForSelfExtract=true` so the DLL is packed inside `MLADesk.exe` and extracted by the .NET single-file host at runtime.
- `SIPSorcery.VP9` is not used by the current client; VP8 via `SIPSorceryMedia.Encoders` is the active codec.
- The official MLADesk icon was generated from the user-supplied `MLADesk.jpg` artwork and converted to `Assets/MLADesk.ico` and `Assets/MLADesk.png`.
- Full license texts are available from the respective NuGet packages and project repositories:
  - https://github.com/sipsorcery-org/sipsorcery
  - https://github.com/sipsorcery-org/SIPSorceryMedia.Encoders
  - https://github.com/amerkoleci/Vortice.Windows
  - https://github.com/bcgit/bc-csharp
  - https://github.com/coturn/coturn
  - https://github.com/caddyserver/caddy
