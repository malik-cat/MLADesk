using SIPSorceryMedia.Abstractions;

namespace MLADesk.Client.Models;

public enum SessionRole
{
    Host,
    Viewer
}

public enum SignalingStatus
{
    Disconnected,
    Connecting,
    Ready
}

public sealed record SessionInfo(string RequestId, string PeerId, SessionRole Role);

public sealed record DecodedFrame(byte[] Data, int Width, int Height, int Stride, VideoPixelFormatsEnum Format);

public sealed record IncomingRequestInfo(string RequestId, string FromId, string FormattedFromId);

public sealed record PendingConnectionInfo(string RequestId, string TargetId, string FormattedTargetId);
