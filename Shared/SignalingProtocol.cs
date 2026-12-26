using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MLADesk.Protocol;

/// <summary>
/// Message type names used by the MLADesk signaling protocol.
/// </summary>
public static class SignalTypes
{
    public const string Ping = "ping";
    public const string Pong = "pong";
    public const string Register = "register";
    public const string Registered = "registered";

    public const string ConnectRequest = "connect-request";
    public const string ConnectPending = "connect-pending";
    public const string IncomingRequest = "incoming-request";
    public const string ConnectResponse = "connect-response";
    public const string ConnectAccepted = "connect-accepted";
    public const string ConnectDeclined = "connect-declined";
    public const string ConnectCancelled = "connect-cancelled";
    public const string ConnectTimeout = "connect-timeout";
    public const string CancelRequest = "cancel-request";
    public const string RequestCancelled = "request-cancelled";

    public const string Offer = "offer";
    public const string Answer = "answer";
    public const string IceCandidate = "ice-candidate";
    public const string SessionEnd = "session-end";
    public const string SessionEnded = "session-ended";
    public const string Error = "error";
}

/// <summary>
/// A single JSON envelope used in both directions. Only the properties relevant to
/// <see cref="Type"/> are populated; null properties are omitted on the wire.
/// </summary>
public sealed class SignalMessage
{
    public string Type { get; set; } = string.Empty;

    /// <summary>The 9-digit ID assigned to the receiving client.</summary>
    public string? Id { get; set; }

    /// <summary>The ID formatted as XXX XXX XXX.</summary>
    public string? FormattedId { get; set; }

    public string? RequestId { get; set; }
    public string? TargetId { get; set; }
    public string? FromId { get; set; }
    public string? PeerId { get; set; }

    /// <summary>"host" or "viewer" on a connect-accepted message.</summary>
    public string? Role { get; set; }

    public bool? Accept { get; set; }
    public string? Reason { get; set; }
    public string? Code { get; set; }
    public string? Message { get; set; }
    public string? Sdp { get; set; }
    public IceCandidateDto? Candidate { get; set; }
    public long? Timestamp { get; set; }
}

public sealed class IceCandidateDto
{
    public string Candidate { get; set; } = string.Empty;
    public string? SdpMid { get; set; }
    public ushort SdpMLineIndex { get; set; }
    public string? UsernameFragment { get; set; }
}

/// <summary>
/// Shared serializer settings so the server and client always agree on property names.
/// </summary>
public static class SignalingJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };

    public static string Serialize(SignalMessage message) => JsonSerializer.Serialize(message, Options);

    public static SignalMessage? Deserialize(string json) => JsonSerializer.Deserialize<SignalMessage>(json, Options);
}

/// <summary>
/// Helpers for the 9-digit MLADesk connection ID.
/// </summary>
public static class ConnectionId
{
    public const int Length = 9;
    public const int MinValue = 100_000_000;
    public const int MaxValue = 999_999_999;

    public static string Normalize(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return string.Empty;
        }

        Span<char> digits = stackalloc char[Length];
        int count = 0;
        foreach (char c in input)
        {
            if (c is >= '0' and <= '9')
            {
                if (count >= Length)
                {
                    return string.Empty;
                }

                digits[count++] = c;
            }
            else if (c is ' ' or '-' or '\t')
            {
                continue;
            }
            else
            {
                return string.Empty;
            }
        }

        return count == Length ? new string(digits) : string.Empty;
    }

    public static bool IsValid(string? id)
    {
        if (string.IsNullOrEmpty(id) || id.Length != Length)
        {
            return false;
        }

        if (id[0] == '0')
        {
            return false;
        }

        foreach (char c in id)
        {
            if (c is < '0' or > '9')
            {
                return false;
            }
        }

        return true;
    }

    public static string Format(string? id)
    {
        if (string.IsNullOrEmpty(id))
        {
            return "--- --- ---";
        }

        string digits = Normalize(id);
        if (digits.Length != Length)
        {
            return id;
        }

        return string.Create(CultureInfo.InvariantCulture, $"{digits.AsSpan(0, 3)} {digits.AsSpan(3, 3)} {digits.AsSpan(6, 3)}");
    }
}
