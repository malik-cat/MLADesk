using System.Buffers.Binary;
using System.IO;

namespace MLADesk.Client.Services;

/// <summary>
/// Framing used on the named pipe between the interactive MLADesk client and the
/// SYSTEM secure-desktop helper: [type:1][length:4 little-endian][payload].
/// </summary>
public static class SecureHelperProtocol
{
    public const byte Frame = 1;
    public const byte Status = 2;
    public const byte Input = 3;
    public const int HeaderSize = 5;
    public const int MaxPayloadSize = 16 * 1024 * 1024;

    public static byte[] Pack(byte type, ReadOnlySpan<byte> payload)
    {
        byte[] message = new byte[HeaderSize + payload.Length];
        message[0] = type;
        BinaryPrimitives.WriteInt32LittleEndian(message.AsSpan(1, 4), payload.Length);
        payload.CopyTo(message.AsSpan(HeaderSize));
        return message;
    }

    public static async Task WriteAsync(Stream stream, byte[] message, SemaphoreSlim writeLock, CancellationToken cancellationToken)
    {
        await writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await stream.WriteAsync(message, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            writeLock.Release();
        }
    }

    public static void Write(Stream stream, byte[] message, SemaphoreSlim writeLock, CancellationToken cancellationToken)
    {
        writeLock.Wait(cancellationToken);
        try
        {
            stream.Write(message, 0, message.Length);
            stream.Flush();
        }
        finally
        {
            writeLock.Release();
        }
    }

    public static (byte Type, byte[] Payload)? Read(Stream stream, CancellationToken cancellationToken)
    {
        byte[] header = new byte[HeaderSize];
        if (!ReadExactly(stream, header, cancellationToken))
        {
            return null;
        }

        byte type = header[0];
        int length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(1, 4));
        if (length < 0 || length > MaxPayloadSize)
        {
            return null;
        }

        byte[] payload = new byte[length];
        if (length > 0 && !ReadExactly(stream, payload, cancellationToken))
        {
            return null;
        }

        return (type, payload);
    }

    private static bool ReadExactly(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int read = stream.Read(buffer, offset, buffer.Length - offset);
            if (read == 0)
            {
                return false;
            }

            offset += read;
        }

        return true;
    }

    public static async Task<(byte Type, byte[] Payload)?> ReadAsync(Stream stream, CancellationToken cancellationToken)
    {
        byte[] header = new byte[HeaderSize];
        if (!await ReadExactlyAsync(stream, header, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        byte type = header[0];
        int length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(1, 4));
        if (length < 0 || length > MaxPayloadSize)
        {
            return null;
        }

        byte[] payload = new byte[length];
        if (length > 0 && !await ReadExactlyAsync(stream, payload, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return (type, payload);
    }

    private static async Task<bool> ReadExactlyAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return false;
            }

            offset += read;
        }

        return true;
    }
}
