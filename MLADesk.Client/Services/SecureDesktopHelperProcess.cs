using System.IO;
using System.IO.Pipes;
using MLADesk.Protocol;
using SIPSorceryMedia.Abstractions;
using SIPSorceryMedia.Encoders;

namespace MLADesk.Client.Services;

/// <summary>
/// Runs as LocalSystem on WinSta0\Winlogon. While the input desktop is the secure
/// desktop, it captures the screen with GDI, encodes VP8 frames and sends them to the
/// interactive MLADesk client over a named pipe. Input messages from the client are
/// injected on the secure desktop by <see cref="InputController"/>.
/// </summary>
public static class SecureDesktopHelperProcess
{
    public static int Run(string[] args)
    {
        int index = Array.IndexOf(args, "--secure-helper");
        if (index < 0 || index + 1 >= args.Length)
        {
            return 2;
        }

        string pipeName = args[index + 1];
        using NamedPipeClientStream pipe = new(".", pipeName, PipeDirection.InOut, PipeOptions.None);
        try
        {
            pipe.Connect(10_000);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException)
        {
            AppLog.Warn($"Secure helper could not connect to pipe: {ex.Message}");
            return 3;
        }

        using CancellationTokenSource cts = new();
        using InputController inputController = new(true);
        SemaphoreSlim writeLock = new(1, 1);

        Thread inputThread = new(() => InputReadLoop(pipe, inputController, cts))
        {
            IsBackground = true,
            Name = "MLADesk-SecureInput"
        };
        inputThread.Start();

        try
        {
            CaptureLoop(pipe, writeLock, cts.Token);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
        }
        finally
        {
            cts.Cancel();
            try
            {
                pipe.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        return 0;
    }

    private static void CaptureLoop(Stream pipe, SemaphoreSlim writeLock, CancellationToken cancellationToken)
    {
        using GdiScreenCapturer capturer = new(true);
        using VpxVideoEncoder codec = new() { TargetKbps = 900 };

        bool lastActive = false;
        byte[]? scaledBuffer = null;

        while (!cancellationToken.IsCancellationRequested)
        {
            string desktopName = SecureDesktopHelper.GetInputDesktopName();
            bool active = SecureDesktopHelper.IsSecureDesktop(desktopName);

            if (active != lastActive)
            {
                lastActive = active;
                WriteStatus(pipe, writeLock, active, cancellationToken);
                if (active)
                {
                    codec.ForceKeyFrame();
                }
            }

            if (!active)
            {
                Thread.Sleep(200);
                continue;
            }

            if (capturer.TryCaptureFrame(0, out CapturedFrame frame))
            {
                FrameScaler.GetTargetSize(frame.Width, frame.Height, 1280, 720, out int targetWidth, out int targetHeight);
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

                byte[]? encoded = codec.EncodeVideo(width, height, pixels, VideoPixelFormatsEnum.Bgra, VideoCodecsEnum.VP8);
                if (encoded is { Length: > 0 })
                {
                    byte[] message = SecureHelperProtocol.Pack(SecureHelperProtocol.Frame, encoded);
                    SecureHelperProtocol.Write(pipe, message, writeLock, cancellationToken);
                }
            }

            Thread.Sleep(100);
        }
    }

    private static void WriteStatus(Stream pipe, SemaphoreSlim writeLock, bool active, CancellationToken cancellationToken)
    {
        byte[] payload = { active ? (byte)1 : (byte)0 };
        byte[] message = SecureHelperProtocol.Pack(SecureHelperProtocol.Status, payload);
        SecureHelperProtocol.Write(pipe, message, writeLock, cancellationToken);
    }

    private static void InputReadLoop(Stream pipe, InputController inputController, CancellationTokenSource cts)
    {
        try
        {
            while (!cts.IsCancellationRequested)
            {
                (byte Type, byte[] Payload)? message = SecureHelperProtocol.Read(pipe, cts.Token);
                if (message == null)
                {
                    break;
                }

                if (message.Value.Type == SecureHelperProtocol.Input)
                {
                    inputController.HandleMessage(message.Value.Payload);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
        }
        finally
        {
            cts.Cancel();
        }
    }
}
