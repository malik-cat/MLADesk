using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using MLADesk.Client.Models;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace MLADesk.Client.Services;

public readonly record struct CaptureBounds(int Left, int Top, int Width, int Height);

public sealed class CapturedFrame
{
    public byte[] Bgra { get; init; } = Array.Empty<byte>();
    public int Width { get; init; }
    public int Height { get; init; }
    public int Stride { get; init; }
    public int Left { get; init; }
    public int Top { get; init; }
}

public interface IScreenCapturer : IDisposable
{
    CaptureBounds Bounds { get; }
    bool TryCaptureFrame(int timeoutMs, out CapturedFrame frame);
}

public static class ScreenCaptureFactory
{
    public static IScreenCapturer Create(CaptureSettings settings)
    {
        try
        {
            DxgiScreenCapturer dxgi = new(settings.MonitorIndex, settings.DrawCursor);
            AppLog.Info($"DXGI Desktop Duplication initialized for monitor {settings.MonitorIndex} ({dxgi.Bounds.Width}x{dxgi.Bounds.Height}).");
            return dxgi;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"DXGI capture unavailable ({ex.Message}); falling back to GDI BitBlt.");
            return new GdiScreenCapturer(settings.DrawCursor);
        }
    }
}

/// <summary>
/// Desktop Duplication API capture through Vortice. Frames are copied from a staging
/// texture into a reusable BGRA buffer, and the hardware cursor shape supplied by
/// DXGI is composited onto each frame.
/// </summary>
public sealed class DxgiScreenCapturer : IScreenCapturer
{
    private readonly int _monitorIndex;
    private readonly bool _drawCursor;

    private IDXGIFactory1? _factory;
    private IDXGIAdapter1? _adapter;
    private IDXGIOutput? _output;
    private IDXGIOutput1? _output1;
    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private IDXGIOutputDuplication? _duplication;
    private ID3D11Texture2D? _stagingTexture;

    private int _width;
    private int _height;
    private CaptureBounds _bounds;
    private byte[] _frameBuffer = Array.Empty<byte>();
    private bool _disposed;

    private IntPtr _cursorShapeBuffer;
    private int _cursorShapeCapacity;
    private byte[] _cursorShape = Array.Empty<byte>();
    private OutduplPointerShapeInfo _cursorShapeInfo;
    private bool _cursorVisible;
    private int _cursorX;
    private int _cursorY;

    public DxgiScreenCapturer(int monitorIndex, bool drawCursor)
    {
        _monitorIndex = Math.Max(0, monitorIndex);
        _drawCursor = drawCursor;
        Initialize();
    }

    public CaptureBounds Bounds => _bounds;

    public bool TryCaptureFrame(int timeoutMs, out CapturedFrame frame)
    {
        frame = null!;
        if (_disposed || _duplication == null || _stagingTexture == null || _context == null)
        {
            return false;
        }

        Result result = _duplication.AcquireNextFrame((uint)Math.Max(0, timeoutMs), out OutduplFrameInfo frameInfo, out IDXGIResource? desktopResource);
        if (result == Vortice.DXGI.ResultCode.WaitTimeout)
        {
            return false;
        }

        if (result.Failure)
        {
            AppLog.Warn($"DXGI AcquireNextFrame failed: {result.Description}");
            Reinitialize();
            return false;
        }

        try
        {
            if (desktopResource == null)
            {
                return false;
            }

            using (desktopResource)
            using (ID3D11Texture2D desktopTexture = desktopResource.QueryInterface<ID3D11Texture2D>())
            {
                _context.CopyResource(_stagingTexture, desktopTexture);
            }

            int rowBytes = _width * 4;
            int required = rowBytes * _height;
            if (_frameBuffer.Length != required)
            {
                _frameBuffer = new byte[required];
            }

            MappedSubresource mapped = _context.Map(_stagingTexture, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                for (int y = 0; y < _height; y++)
                {
                    Marshal.Copy(IntPtr.Add(mapped.DataPointer, checked((int)(y * mapped.RowPitch))), _frameBuffer, y * rowBytes, rowBytes);
                }
            }
            finally
            {
                _context.Unmap(_stagingTexture, 0);
            }

            if (_drawCursor)
            {
                UpdateCursor(frameInfo);
                DrawCursor();
            }

            frame = new CapturedFrame
            {
                Bgra = _frameBuffer,
                Width = _width,
                Height = _height,
                Stride = rowBytes,
                Left = _bounds.Left,
                Top = _bounds.Top
            };
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"DXGI frame copy failed: {ex.Message}");
            Reinitialize();
            return false;
        }
        finally
        {
            try
            {
                _duplication?.ReleaseFrame();
            }
            catch (SharpGenException)
            {
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ReleaseGraphics();
        if (_cursorShapeBuffer != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_cursorShapeBuffer);
            _cursorShapeBuffer = IntPtr.Zero;
        }
    }

    private void Initialize()
    {
        _factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();

        int outputNumber = 0;
        for (uint adapterIndex = 0; ; adapterIndex++)
        {
            Result adapterResult = _factory.EnumAdapters1(adapterIndex, out IDXGIAdapter1? adapter);
            if (adapterResult.Failure || adapter == null)
            {
                break;
            }

            bool selected = false;
            for (uint outputIndex = 0; ; outputIndex++)
            {
                Result outputResult = adapter.EnumOutputs(outputIndex, out IDXGIOutput? output);
                if (outputResult.Failure || output == null)
                {
                    break;
                }

                if (outputNumber == _monitorIndex)
                {
                    _adapter = adapter;
                    _output = output;
                    selected = true;
                    break;
                }

                output.Dispose();
                outputNumber++;
            }

            if (selected)
            {
                break;
            }

            adapter.Dispose();
        }

        if (_adapter == null || _output == null)
        {
            throw new InvalidOperationException($"Monitor {_monitorIndex} was not found.");
        }

        OutputDescription outputDescription = _output.Description;
        _bounds = new CaptureBounds(
            outputDescription.DesktopCoordinates.Left,
            outputDescription.DesktopCoordinates.Top,
            outputDescription.DesktopCoordinates.Right - outputDescription.DesktopCoordinates.Left,
            outputDescription.DesktopCoordinates.Bottom - outputDescription.DesktopCoordinates.Top);

        _output1 = _output.QueryInterface<IDXGIOutput1>();

        FeatureLevel[] featureLevels =
        {
            FeatureLevel.Level_11_1,
            FeatureLevel.Level_11_0,
            FeatureLevel.Level_10_1,
            FeatureLevel.Level_10_0
        };

        Result deviceResult = D3D11.D3D11CreateDevice(
            _adapter,
            DriverType.Unknown,
            DeviceCreationFlags.BgraSupport,
            featureLevels,
            out ID3D11Device? device,
            out ID3D11DeviceContext? context);

        if (deviceResult.Failure || device == null || context == null)
        {
            throw new InvalidOperationException($"D3D11CreateDevice failed: {deviceResult.Description}");
        }

        _device = device;
        _context = context;
        _duplication = _output1.DuplicateOutput(_device);

        OutduplDescription duplicationDescription = _duplication.Description;
        _width = (int)duplicationDescription.ModeDescription.Width;
        _height = (int)duplicationDescription.ModeDescription.Height;

        if (_width <= 0 || _height <= 0)
        {
            _width = _bounds.Width;
            _height = _bounds.Height;
        }

        Texture2DDescription stagingDescription = new()
        {
            Width = (uint)_width,
            Height = (uint)_height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Read,
            MiscFlags = ResourceOptionFlags.None
        };

        _stagingTexture = _device.CreateTexture2D(stagingDescription);
        _frameBuffer = new byte[_width * _height * 4];
    }

    private void Reinitialize()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            ReleaseGraphics();
            Initialize();
            AppLog.Info("DXGI Desktop Duplication reinitialized.");
        }
        catch (Exception ex)
        {
            AppLog.Warn($"DXGI reinitialization failed: {ex.Message}");
        }
    }

    private void ReleaseGraphics()
    {
        _duplication?.Dispose();
        _duplication = null;
        _stagingTexture?.Dispose();
        _stagingTexture = null;
        _context?.Dispose();
        _context = null;
        _device?.Dispose();
        _device = null;
        _output1?.Dispose();
        _output1 = null;
        _output?.Dispose();
        _output = null;
        _adapter?.Dispose();
        _adapter = null;
        _factory?.Dispose();
        _factory = null;
    }

    private void UpdateCursor(OutduplFrameInfo frameInfo)
    {
        if (_duplication == null)
        {
            return;
        }

        _cursorVisible = frameInfo.PointerPosition.Visible;
        _cursorX = frameInfo.PointerPosition.Position.X;
        _cursorY = frameInfo.PointerPosition.Position.Y;

        uint bufferSize = frameInfo.PointerShapeBufferSize;
        if (bufferSize == 0)
        {
            return;
        }

        if (bufferSize > _cursorShapeCapacity)
        {
            if (_cursorShapeBuffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_cursorShapeBuffer);
            }

            _cursorShapeCapacity = (int)bufferSize;
            _cursorShapeBuffer = Marshal.AllocHGlobal(_cursorShapeCapacity);
        }

        Result shapeResult = _duplication.GetFramePointerShape(bufferSize, _cursorShapeBuffer, out uint requiredSize, out OutduplPointerShapeInfo shapeInfo);
        if (shapeResult.Failure)
        {
            return;
        }

        int length = (int)Math.Min((long)shapeInfo.Pitch * shapeInfo.Height, Math.Min(requiredSize, bufferSize));
        if (length <= 0)
        {
            return;
        }

        if (_cursorShape.Length != length)
        {
            _cursorShape = new byte[length];
        }

        Marshal.Copy(_cursorShapeBuffer, _cursorShape, 0, length);
        _cursorShapeInfo = shapeInfo;
    }

    private void DrawCursor()
    {
        if (!_cursorVisible || _cursorShape.Length == 0 || _cursorShapeInfo.Width == 0 || _cursorShapeInfo.Height == 0)
        {
            return;
        }

        int shapeWidth = (int)_cursorShapeInfo.Width;
        int shapeHeight = (int)_cursorShapeInfo.Height;
        int pitch = (int)_cursorShapeInfo.Pitch;
        int startX = _cursorX - _cursorShapeInfo.HotSpot.X;
        int startY = _cursorY - _cursorShapeInfo.HotSpot.Y;

        switch (_cursorShapeInfo.Type)
        {
            case 0:
                DrawMonochromeCursor(shapeWidth, shapeHeight, pitch, startX, startY);
                break;
            case 1:
                DrawColorCursor(shapeWidth, shapeHeight, pitch, startX, startY, masked: false);
                break;
            case 2:
                DrawColorCursor(shapeWidth, shapeHeight, pitch, startX, startY, masked: true);
                break;
        }
    }

    private void DrawColorCursor(int shapeWidth, int shapeHeight, int pitch, int startX, int startY, bool masked)
    {
        int maskPitch = ((shapeWidth + 31) / 32) * 4;
        int maskOffset = pitch * shapeHeight;

        for (int y = 0; y < shapeHeight; y++)
        {
            int dstY = startY + y;
            if (dstY < 0 || dstY >= _height)
            {
                continue;
            }

            for (int x = 0; x < shapeWidth; x++)
            {
                int dstX = startX + x;
                if (dstX < 0 || dstX >= _width)
                {
                    continue;
                }

                if (masked)
                {
                    int maskIndex = maskOffset + y * maskPitch + (x >> 3);
                    if (maskIndex >= _cursorShape.Length)
                    {
                        continue;
                    }

                    if (((_cursorShape[maskIndex] >> (7 - (x & 7))) & 1) == 0)
                    {
                        continue;
                    }
                }

                int srcIndex = y * pitch + x * 4;
                if (srcIndex + 3 >= _cursorShape.Length)
                {
                    continue;
                }

                byte b = _cursorShape[srcIndex];
                byte g = _cursorShape[srcIndex + 1];
                byte r = _cursorShape[srcIndex + 2];
                byte a = _cursorShape[srcIndex + 3];

                if (a == 0)
                {
                    continue;
                }

                int dstIndex = (dstY * _width + dstX) * 4;
                if (a == 255)
                {
                    _frameBuffer[dstIndex] = b;
                    _frameBuffer[dstIndex + 1] = g;
                    _frameBuffer[dstIndex + 2] = r;
                    _frameBuffer[dstIndex + 3] = 255;
                }
                else
                {
                    int inv = 255 - a;
                    _frameBuffer[dstIndex] = (byte)((b * a + _frameBuffer[dstIndex] * inv) / 255);
                    _frameBuffer[dstIndex + 1] = (byte)((g * a + _frameBuffer[dstIndex + 1] * inv) / 255);
                    _frameBuffer[dstIndex + 2] = (byte)((r * a + _frameBuffer[dstIndex + 2] * inv) / 255);
                    _frameBuffer[dstIndex + 3] = 255;
                }
            }
        }
    }

    private void DrawMonochromeCursor(int shapeWidth, int shapeHeight, int pitch, int startX, int startY)
    {
        int xorOffset = pitch * shapeHeight;

        for (int y = 0; y < shapeHeight; y++)
        {
            int dstY = startY + y;
            if (dstY < 0 || dstY >= _height)
            {
                continue;
            }

            for (int x = 0; x < shapeWidth; x++)
            {
                int dstX = startX + x;
                if (dstX < 0 || dstX >= _width)
                {
                    continue;
                }

                int byteIndex = y * pitch + (x >> 3);
                int bit = 7 - (x & 7);
                int xorIndex = xorOffset + byteIndex;
                if (byteIndex >= _cursorShape.Length || xorIndex >= _cursorShape.Length)
                {
                    continue;
                }

                bool andBit = ((_cursorShape[byteIndex] >> bit) & 1) != 0;
                bool xorBit = ((_cursorShape[xorIndex] >> bit) & 1) != 0;

                int dstIndex = (dstY * _width + dstX) * 4;
                if (andBit && !xorBit)
                {
                    continue;
                }

                if (andBit && xorBit)
                {
                    _frameBuffer[dstIndex] = (byte)(255 - _frameBuffer[dstIndex]);
                    _frameBuffer[dstIndex + 1] = (byte)(255 - _frameBuffer[dstIndex + 1]);
                    _frameBuffer[dstIndex + 2] = (byte)(255 - _frameBuffer[dstIndex + 2]);
                }
                else
                {
                    byte value = xorBit ? (byte)255 : (byte)0;
                    _frameBuffer[dstIndex] = value;
                    _frameBuffer[dstIndex + 1] = value;
                    _frameBuffer[dstIndex + 2] = value;
                }

                _frameBuffer[dstIndex + 3] = 255;
            }
        }
    }
}

/// <summary>
/// GDI BitBlt capture used as a fallback when DXGI is unavailable and by the secure
/// desktop helper. It captures the desktop of the calling thread, so a thread attached
/// with <see cref="SecureDesktopHelper.EnsureThreadOnInputDesktop"/> captures Winlogon.
/// </summary>
public sealed class GdiScreenCapturer : IScreenCapturer
{
    private const int SmCxScreen = 0;
    private const int SmCyScreen = 1;
    private const uint Srccopy = 0x00CC0020;
    private const uint Captureblt = 0x40000000;
    private const uint DibRgbColors = 0;

    private readonly bool _drawCursor;
    private readonly int _width;
    private readonly int _height;
    private readonly IntPtr _screenDc;
    private readonly IntPtr _memoryDc;
    private readonly IntPtr _bitmap;
    private readonly IntPtr _oldObject;
    private byte[] _frameBuffer;
    private bool _disposed;

    public GdiScreenCapturer(bool drawCursor)
    {
        _drawCursor = drawCursor;
        _width = Math.Max(1, GetSystemMetrics(SmCxScreen));
        _height = Math.Max(1, GetSystemMetrics(SmCyScreen));
        _frameBuffer = new byte[_width * _height * 4];

        _screenDc = GetDC(IntPtr.Zero);
        _memoryDc = CreateCompatibleDC(_screenDc);
        _bitmap = CreateCompatibleBitmap(_screenDc, _width, _height);
        _oldObject = SelectObject(_memoryDc, _bitmap);
    }

    public CaptureBounds Bounds => new(0, 0, _width, _height);

    public bool TryCaptureFrame(int timeoutMs, out CapturedFrame frame)
    {
        frame = null!;
        if (_disposed)
        {
            return false;
        }

        if (!BitBlt(_memoryDc, 0, 0, _width, _height, _screenDc, 0, 0, Srccopy | Captureblt))
        {
            return false;
        }

        if (_drawCursor)
        {
            DrawCursor();
        }

        BitmapInfoHeader header = new()
        {
            Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
            Width = _width,
            Height = -_height,
            Planes = 1,
            BitCount = 32,
            Compression = 0,
            SizeImage = (uint)(_width * _height * 4)
        };

        BitmapInfo info = new() { Header = header };
        int scanLines = GetDIBits(_memoryDc, _bitmap, 0, (uint)_height, _frameBuffer, ref info, DibRgbColors);
        if (scanLines == 0)
        {
            return false;
        }

        frame = new CapturedFrame
        {
            Bgra = _frameBuffer,
            Width = _width,
            Height = _height,
            Stride = _width * 4,
            Left = 0,
            Top = 0
        };
        return true;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        SelectObject(_memoryDc, _oldObject);
        DeleteObject(_bitmap);
        DeleteDC(_memoryDc);
        ReleaseDC(IntPtr.Zero, _screenDc);
    }

    private void DrawCursor()
    {
        CursorInfo cursorInfo = new() { Size = (uint)Marshal.SizeOf<CursorInfo>() };
        if (!GetCursorInfo(ref cursorInfo) || (cursorInfo.Flags & 1) == 0 || cursorInfo.Handle == IntPtr.Zero)
        {
            return;
        }

        if (!GetIconInfo(cursorInfo.Handle, out IconInfo iconInfo))
        {
            return;
        }

        try
        {
            int x = cursorInfo.Position.X - iconInfo.HotspotX;
            int y = cursorInfo.Position.Y - iconInfo.HotspotY;
            DrawIconEx(_memoryDc, x, y, cursorInfo.Handle, 0, 0, 0, IntPtr.Zero, 0x0003);
        }
        finally
        {
            if (iconInfo.MaskBitmap != IntPtr.Zero)
            {
                DeleteObject(iconInfo.MaskBitmap);
            }

            if (iconInfo.ColorBitmap != IntPtr.Zero)
            {
                DeleteObject(iconInfo.ColorBitmap);
            }
        }
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hDc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr hDc, int width, int height);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hDc, IntPtr hObject);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(IntPtr hDc);

    [DllImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BitBlt(IntPtr hdcDest, int xDest, int yDest, int width, int height, IntPtr hdcSrc, int xSrc, int ySrc, uint rop);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(IntPtr hdc, IntPtr hBitmap, uint startScan, uint cLines, byte[] lpvBits, ref BitmapInfo lpbmi, uint usage);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorInfo(ref CursorInfo pci);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetIconInfo(IntPtr hIcon, out IconInfo piconinfo);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DrawIconEx(IntPtr hdc, int xLeft, int yTop, IntPtr hIcon, int cxWidth, int cyWidth, uint istepIfAniCur, IntPtr hbrFlickerFreeDraw, uint diFlags);

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public uint ClrUsed;
        public uint ClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public BitmapInfoHeader Header;
        public uint Colors;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorInfo
    {
        public uint Size;
        public uint Flags;
        public IntPtr Handle;
        public Point Position;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo
    {
        [MarshalAs(UnmanagedType.Bool)]
        public bool IsIcon;
        public int HotspotX;
        public int HotspotY;
        public IntPtr MaskBitmap;
        public IntPtr ColorBitmap;
    }
}

/// <summary>
/// Bilinear BGRA downscaler. Capture stays at native resolution unless the configured
/// maximum width or height is exceeded.
/// </summary>
public static class FrameScaler
{
    public static void GetTargetSize(int sourceWidth, int sourceHeight, int maxWidth, int maxHeight, out int targetWidth, out int targetHeight)
    {
        if (sourceWidth <= maxWidth && sourceHeight <= maxHeight)
        {
            targetWidth = sourceWidth;
            targetHeight = sourceHeight;
            return;
        }

        double scale = Math.Min(maxWidth / (double)sourceWidth, maxHeight / (double)sourceHeight);
        targetWidth = Math.Max(2, (int)Math.Round(sourceWidth * scale));
        targetHeight = Math.Max(2, (int)Math.Round(sourceHeight * scale));

        if (targetWidth > 2)
        {
            targetWidth &= ~1;
        }

        if (targetHeight > 2)
        {
            targetHeight &= ~1;
        }
    }

    public static byte[] ScaleBgra(byte[] source, int sourceWidth, int sourceHeight, int targetWidth, int targetHeight, byte[]? destination = null)
    {
        int required = targetWidth * targetHeight * 4;
        if (destination == null || destination.Length != required)
        {
            destination = new byte[required];
        }

        int[] x0 = new int[targetWidth];
        int[] x1 = new int[targetWidth];
        float[] fx = new float[targetWidth];

        for (int x = 0; x < targetWidth; x++)
        {
            float sx = (x + 0.5f) * sourceWidth / targetWidth - 0.5f;
            if (sx < 0)
            {
                sx = 0;
            }

            int ix = (int)sx;
            if (ix >= sourceWidth - 1)
            {
                ix = sourceWidth - 1;
                x0[x] = ix;
                x1[x] = ix;
                fx[x] = 0;
            }
            else
            {
                x0[x] = ix;
                x1[x] = ix + 1;
                fx[x] = sx - ix;
            }
        }

        for (int y = 0; y < targetHeight; y++)
        {
            float sy = (y + 0.5f) * sourceHeight / targetHeight - 0.5f;
            if (sy < 0)
            {
                sy = 0;
            }

            int iy = (int)sy;
            int y0;
            int y1;
            float fy;
            if (iy >= sourceHeight - 1)
            {
                y0 = sourceHeight - 1;
                y1 = y0;
                fy = 0;
            }
            else
            {
                y0 = iy;
                y1 = iy + 1;
                fy = sy - iy;
            }

            int dstRow = y * targetWidth * 4;
            int srcRow0 = y0 * sourceWidth * 4;
            int srcRow1 = y1 * sourceWidth * 4;

            for (int x = 0; x < targetWidth; x++)
            {
                int i00 = srcRow0 + x0[x] * 4;
                int i10 = srcRow0 + x1[x] * 4;
                int i01 = srcRow1 + x0[x] * 4;
                int i11 = srcRow1 + x1[x] * 4;
                float wx = fx[x];
                float wy = fy;
                float w00 = (1 - wx) * (1 - wy);
                float w10 = wx * (1 - wy);
                float w01 = (1 - wx) * wy;
                float w11 = wx * wy;

                int d = dstRow + x * 4;
                destination[d] = (byte)(source[i00] * w00 + source[i10] * w10 + source[i01] * w01 + source[i11] * w11);
                destination[d + 1] = (byte)(source[i00 + 1] * w00 + source[i10 + 1] * w10 + source[i01 + 1] * w01 + source[i11 + 1] * w11);
                destination[d + 2] = (byte)(source[i00 + 2] * w00 + source[i10 + 2] * w10 + source[i01 + 2] * w01 + source[i11 + 2] * w11);
                destination[d + 3] = 255;
            }
        }

        return destination;
    }
}
