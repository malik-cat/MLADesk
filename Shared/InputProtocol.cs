using System.Buffers.Binary;

namespace MLADesk.Protocol;

public enum InputOpcode : byte
{
    MouseMove = 1,
    MouseButton = 2,
    MouseWheel = 3,
    Key = 4,
    Control = 5
}

public enum RemoteMouseButton : byte
{
    Left = 1,
    Right = 2,
    Middle = 3
}

public enum RemoteControlCommand : byte
{
    CtrlAltDel = 1
}

/// <summary>
/// Compact binary messages sent over the WebRTC "input" data channel.
/// All multi-byte values are big-endian.
/// </summary>
public static class InputProtocol
{
    public const int MaxMessageSize = 16;

    public static byte[] MouseMove(ushort normalizedX, ushort normalizedY)
    {
        byte[] message = new byte[5];
        message[0] = (byte)InputOpcode.MouseMove;
        BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(1, 2), normalizedX);
        BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(3, 2), normalizedY);
        return message;
    }

    public static byte[] MouseButton(RemoteMouseButton button, bool down)
    {
        return new byte[] { (byte)InputOpcode.MouseButton, (byte)button, down ? (byte)1 : (byte)0 };
    }

    public static byte[] MouseWheel(short delta)
    {
        byte[] message = new byte[3];
        message[0] = (byte)InputOpcode.MouseWheel;
        BinaryPrimitives.WriteInt16BigEndian(message.AsSpan(1, 2), delta);
        return message;
    }

    public static byte[] Key(ushort virtualKey, ushort scanCode, bool extended, bool keyUp)
    {
        byte[] message = new byte[6];
        message[0] = (byte)InputOpcode.Key;
        BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(1, 2), virtualKey);
        BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(3, 2), scanCode);
        message[5] = (byte)((extended ? 1 : 0) | (keyUp ? 2 : 0));
        return message;
    }

    public static byte[] Control(RemoteControlCommand command)
    {
        return new byte[] { (byte)InputOpcode.Control, (byte)command };
    }

    public static bool TryReadMouseMove(ReadOnlySpan<byte> data, out ushort x, out ushort y)
    {
        if (data.Length >= 5 && data[0] == (byte)InputOpcode.MouseMove)
        {
            x = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(1, 2));
            y = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(3, 2));
            return true;
        }

        x = 0;
        y = 0;
        return false;
    }

    public static bool TryReadMouseButton(ReadOnlySpan<byte> data, out RemoteMouseButton button, out bool down)
    {
        if (data.Length >= 3 && data[0] == (byte)InputOpcode.MouseButton)
        {
            button = (RemoteMouseButton)data[1];
            down = data[2] != 0;
            return button is RemoteMouseButton.Left or RemoteMouseButton.Right or RemoteMouseButton.Middle;
        }

        button = default;
        down = false;
        return false;
    }

    public static bool TryReadMouseWheel(ReadOnlySpan<byte> data, out short delta)
    {
        if (data.Length >= 3 && data[0] == (byte)InputOpcode.MouseWheel)
        {
            delta = BinaryPrimitives.ReadInt16BigEndian(data.Slice(1, 2));
            return true;
        }

        delta = 0;
        return false;
    }

    public static bool TryReadKey(ReadOnlySpan<byte> data, out ushort virtualKey, out ushort scanCode, out bool extended, out bool keyUp)
    {
        if (data.Length >= 6 && data[0] == (byte)InputOpcode.Key)
        {
            virtualKey = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(1, 2));
            scanCode = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(3, 2));
            extended = (data[5] & 1) != 0;
            keyUp = (data[5] & 2) != 0;
            return true;
        }

        virtualKey = 0;
        scanCode = 0;
        extended = false;
        keyUp = false;
        return false;
    }

    public static bool TryReadControl(ReadOnlySpan<byte> data, out RemoteControlCommand command)
    {
        if (data.Length >= 2 && data[0] == (byte)InputOpcode.Control)
        {
            command = (RemoteControlCommand)data[1];
            return true;
        }

        command = default;
        return false;
    }
}
