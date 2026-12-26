using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using MLADesk.Protocol;

namespace MLADesk.Client.Services;

/// <summary>
/// Executes remote mouse and keyboard messages on the host with Win32 SendInput.
/// Messages are processed on a dedicated thread that follows the current input
/// desktop, so the same code path works on the normal desktop and, when MLADesk has
/// SYSTEM access, on the UAC secure desktop.
/// </summary>
public sealed class InputController : IDisposable
{
    private const uint InputMouse = 0;
    private const uint InputKeyboard = 1;

    private const uint MouseEventMove = 0x0001;
    private const uint MouseEventLeftDown = 0x0002;
    private const uint MouseEventLeftUp = 0x0004;
    private const uint MouseEventRightDown = 0x0008;
    private const uint MouseEventRightUp = 0x0010;
    private const uint MouseEventMiddleDown = 0x0020;
    private const uint MouseEventMiddleUp = 0x0040;
    private const uint MouseEventWheel = 0x0800;
    private const uint MouseEventVirtualDesk = 0x4000;
    private const uint MouseEventAbsolute = 0x8000;

    private const uint KeyEventExtendedKey = 0x0001;
    private const uint KeyEventKeyUp = 0x0002;
    private const uint KeyEventScanCode = 0x0008;

    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;
    private const int SmCxScreen = 0;
    private const int SmCyScreen = 1;

    private readonly bool _allowInput;
    private readonly BlockingCollection<byte[]> _queue = new(new ConcurrentQueue<byte[]>());
    private readonly Thread _worker;
    private int _disposed;
    private int _captureLeft;
    private int _captureTop;
    private int _captureWidth = 1920;
    private int _captureHeight = 1080;

    public InputController(bool allowInput)
    {
        _allowInput = allowInput;
        _captureWidth = Math.Max(1, GetSystemMetrics(SmCxScreen));
        _captureHeight = Math.Max(1, GetSystemMetrics(SmCyScreen));

        _worker = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Name = "MLADesk-Input"
        };
        _worker.Start();
    }

    /// <summary>Sets the desktop rectangle that remote normalized coordinates refer to.</summary>
    public void SetCaptureBounds(int left, int top, int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            return;
        }

        Volatile.Write(ref _captureLeft, left);
        Volatile.Write(ref _captureTop, top);
        Volatile.Write(ref _captureWidth, width);
        Volatile.Write(ref _captureHeight, height);
    }

    public void HandleMessage(byte[] data)
    {
        if (!_allowInput || data == null || data.Length == 0 || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        byte[] copy = new byte[data.Length];
        Buffer.BlockCopy(data, 0, copy, 0, data.Length);

        try
        {
            _queue.Add(copy);
        }
        catch (InvalidOperationException)
        {
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _queue.CompleteAdding();
        if (_worker.IsAlive && Thread.CurrentThread.ManagedThreadId != _worker.ManagedThreadId)
        {
            _worker.Join(TimeSpan.FromSeconds(2));
        }

        _queue.Dispose();
    }

    /// <summary>Used by the Ctrl+Alt+Del fallback path.</summary>
    internal static void SendKeySequence(params (ushort VirtualKey, ushort ScanCode, bool Extended)[] keys)
    {
        List<INPUT> inputs = new(keys.Length * 2);
        foreach ((ushort virtualKey, ushort scanCode, bool extended) in keys)
        {
            inputs.Add(CreateKeyInput(virtualKey, scanCode, extended, false));
        }

        for (int i = keys.Length - 1; i >= 0; i--)
        {
            inputs.Add(CreateKeyInput(keys[i].VirtualKey, keys[i].ScanCode, keys[i].Extended, true));
        }

        SendInputs(inputs.ToArray());
    }

    private void WorkerLoop()
    {
        SecureDesktopHelper.EnsureThreadOnInputDesktop();
        string lastDesktop = SecureDesktopHelper.GetInputDesktopName();
        long lastDesktopCheck = Environment.TickCount64;

        while (!_queue.IsCompleted)
        {
            byte[]? data;
            try
            {
                if (!_queue.TryTake(out data, 200))
                {
                    CheckDesktop(ref lastDesktop, ref lastDesktopCheck, force: false);
                    continue;
                }
            }
            catch (InvalidOperationException)
            {
                break;
            }

            CheckDesktop(ref lastDesktop, ref lastDesktopCheck, force: true);

            try
            {
                ProcessMessage(data);
            }
            catch (Exception ex)
            {
                AppLog.Warn($"Input injection failed: {ex.Message}");
            }
        }
    }

    private static void CheckDesktop(ref string lastDesktop, ref long lastCheck, bool force)
    {
        long now = Environment.TickCount64;
        if (!force && now - lastCheck < 500)
        {
            return;
        }

        lastCheck = now;
        string current = SecureDesktopHelper.GetInputDesktopName();
        if (!string.IsNullOrEmpty(current) && !current.Equals(lastDesktop, StringComparison.OrdinalIgnoreCase))
        {
            lastDesktop = current;
            SecureDesktopHelper.EnsureThreadOnInputDesktop();
        }
    }

    private void ProcessMessage(byte[] data)
    {
        ReadOnlySpan<byte> span = data;

        if (InputProtocol.TryReadMouseMove(span, out ushort nx, out ushort ny))
        {
            SendAbsoluteMouseMove(nx, ny);
            return;
        }

        if (InputProtocol.TryReadMouseButton(span, out RemoteMouseButton button, out bool down))
        {
            uint flags = button switch
            {
                RemoteMouseButton.Left => down ? MouseEventLeftDown : MouseEventLeftUp,
                RemoteMouseButton.Right => down ? MouseEventRightDown : MouseEventRightUp,
                RemoteMouseButton.Middle => down ? MouseEventMiddleDown : MouseEventMiddleUp,
                _ => 0
            };

            if (flags != 0)
            {
                SendMouseInput(flags, 0, 0, 0);
            }

            return;
        }

        if (InputProtocol.TryReadMouseWheel(span, out short delta))
        {
            SendMouseInput(MouseEventWheel, 0, 0, unchecked((uint)(int)delta));
            return;
        }

        if (InputProtocol.TryReadKey(span, out ushort virtualKey, out ushort scanCode, out bool extended, out bool keyUp))
        {
            SendInputs(new[] { CreateKeyInput(virtualKey, scanCode, extended, keyUp) });
            return;
        }

        if (InputProtocol.TryReadControl(span, out RemoteControlCommand command))
        {
            if (command == RemoteControlCommand.CtrlAltDel)
            {
                _ = SecureDesktopHelper.SendCtrlAltDelAsync();
            }
        }
    }

    private void SendAbsoluteMouseMove(ushort normalizedX, ushort normalizedY)
    {
        int left = Volatile.Read(ref _captureLeft);
        int top = Volatile.Read(ref _captureTop);
        int width = Math.Max(1, Volatile.Read(ref _captureWidth));
        int height = Math.Max(1, Volatile.Read(ref _captureHeight));

        int screenX = left + (int)Math.Round(normalizedX / 65535.0 * (width - 1));
        int screenY = top + (int)Math.Round(normalizedY / 65535.0 * (height - 1));

        int virtualLeft = GetSystemMetrics(SmXVirtualScreen);
        int virtualTop = GetSystemMetrics(SmYVirtualScreen);
        int virtualWidth = Math.Max(1, GetSystemMetrics(SmCxVirtualScreen));
        int virtualHeight = Math.Max(1, GetSystemMetrics(SmCyVirtualScreen));

        int absoluteX = (int)Math.Round((screenX - virtualLeft) * 65535.0 / Math.Max(1, virtualWidth - 1));
        int absoluteY = (int)Math.Round((screenY - virtualTop) * 65535.0 / Math.Max(1, virtualHeight - 1));

        absoluteX = Math.Clamp(absoluteX, 0, 65535);
        absoluteY = Math.Clamp(absoluteY, 0, 65535);

        SendMouseInput(MouseEventMove | MouseEventAbsolute | MouseEventVirtualDesk, absoluteX, absoluteY, 0);
    }

    private static void SendMouseInput(uint flags, int dx, int dy, uint mouseData)
    {
        INPUT input = new()
        {
            Type = InputMouse,
            Union = new InputUnion
            {
                Mouse = new MOUSEINPUT
                {
                    Dx = dx,
                    Dy = dy,
                    MouseData = mouseData,
                    Flags = flags,
                    Time = 0,
                    ExtraInfo = IntPtr.Zero
                }
            }
        };

        SendInputs(new[] { input });
    }

    private static INPUT CreateKeyInput(ushort virtualKey, ushort scanCode, bool extended, bool keyUp)
    {
        uint flags = 0;
        ushort wVk = virtualKey;
        ushort wScan = scanCode;

        if (scanCode != 0)
        {
            flags |= KeyEventScanCode;
            wVk = 0;
            if (extended)
            {
                flags |= KeyEventExtendedKey;
            }
        }

        if (keyUp)
        {
            flags |= KeyEventKeyUp;
        }

        return new INPUT
        {
            Type = InputKeyboard,
            Union = new InputUnion
            {
                Keyboard = new KEYBDINPUT
                {
                    VirtualKey = wVk,
                    ScanCode = wScan,
                    Flags = flags,
                    Time = 0,
                    ExtraInfo = IntPtr.Zero
                }
            }
        };
    }

    private static void SendInputs(INPUT[] inputs)
    {
        if (inputs.Length == 0)
        {
            return;
        }

        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        if (sent != inputs.Length)
        {
            int error = Marshal.GetLastWin32Error();
            AppLog.Warn($"SendInput injected {sent}/{inputs.Length} events (Win32 error {error}).");
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint Type;
        public InputUnion Union;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)]
        public MOUSEINPUT Mouse;

        [FieldOffset(0)]
        public KEYBDINPUT Keyboard;

        [FieldOffset(0)]
        public HARDWAREINPUT Hardware;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint Msg;
        public ushort ParamL;
        public ushort ParamH;
    }
}
