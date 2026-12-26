using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MLADesk.Client.Models;
using MLADesk.Client.Services;
using MLADesk.Client.ViewModels;
using MLADesk.Protocol;
using SIPSorceryMedia.Abstractions;
using Brush = System.Windows.Media.Brush;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Point = System.Windows.Point;

namespace MLADesk.Client;

public partial class ViewerWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly WebRtcSession? _session;
    private readonly object _frameLock = new();
    private readonly Dictionary<int, KeyStroke> _pressedKeys = new();
    private readonly HashSet<Key> _localKeys = new();
    private readonly HashSet<RemoteMouseButton> _pressedButtons = new();

    private DecodedFrame? _latestFrame;
    private WriteableBitmap? _bitmap;
    private int _renderScheduled;
    private int _remoteWidth;
    private int _remoteHeight;
    private bool _hasFrame;
    private bool _inputChannelOpen;
    private string _lastSessionStatus = "Connecting...";
    private bool _isFullscreen;
    private WindowStyle _previousWindowStyle;
    private WindowState _previousWindowState;
    private ResizeMode _previousResizeMode;
    private bool _previousTopmost;
    private bool _closing;

    public ViewerWindow(MainViewModel viewModel, SessionInfo info)
    {
        InitializeComponent();
        _viewModel = viewModel;
        _session = viewModel.ActiveSession;

        if (_session != null)
        {
            _session.FrameDecoded += OnFrameDecoded;
            _session.StatusChanged += OnSessionStatusChanged;
            _session.DataChannelOpenChanged += OnDataChannelOpenChanged;
            _session.Failed += OnSessionFailed;
            _inputChannelOpen = _session.IsDataChannelOpen;
        }

        UpdateStatusText();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        RemoteImage.Focus();
        Activate();
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_closing)
        {
            return;
        }

        _closing = true;
        ReleaseAllInput();

        if (_session != null)
        {
            _session.FrameDecoded -= OnFrameDecoded;
            _session.StatusChanged -= OnSessionStatusChanged;
            _session.DataChannelOpenChanged -= OnDataChannelOpenChanged;
            _session.Failed -= OnSessionFailed;
        }

        if (_viewModel.ActiveSession != null)
        {
            _ = _viewModel.DisconnectAsync("Viewer window closed.");
        }
    }

    private void OnFrameDecoded(DecodedFrame frame)
    {
        lock (_frameLock)
        {
            _latestFrame = frame;
        }

        if (Interlocked.Exchange(ref _renderScheduled, 1) == 0)
        {
            ScheduleRender();
        }
    }

    private void ScheduleRender()
    {
        try
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(RenderLatestFrame));
        }
        catch (Exception ex) when (ex is TaskCanceledException or InvalidOperationException)
        {
            Interlocked.Exchange(ref _renderScheduled, 0);
        }
    }

    private void RenderLatestFrame()
    {
        DecodedFrame? frame;
        lock (_frameLock)
        {
            frame = _latestFrame;
            _latestFrame = null;
        }

        if (frame == null || _closing)
        {
            Interlocked.Exchange(ref _renderScheduled, 0);
            return;
        }

        try
        {
            PixelFormat pixelFormat = frame.Format switch
            {
                VideoPixelFormatsEnum.Bgra => PixelFormats.Bgra32,
                VideoPixelFormatsEnum.Rgb => PixelFormats.Rgb24,
                _ => PixelFormats.Bgr24
            };

            if (_bitmap == null || _bitmap.PixelWidth != frame.Width || _bitmap.PixelHeight != frame.Height || _bitmap.Format != pixelFormat)
            {
                _bitmap = new WriteableBitmap(frame.Width, frame.Height, 96, 96, pixelFormat, null);
                RemoteImage.Source = _bitmap;
            }

            _bitmap.WritePixels(new Int32Rect(0, 0, frame.Width, frame.Height), frame.Data, frame.Stride, 0);

            Volatile.Write(ref _remoteWidth, frame.Width);
            Volatile.Write(ref _remoteHeight, frame.Height);

            if (!_hasFrame)
            {
                _hasFrame = true;
                ConnectingOverlay.Visibility = Visibility.Collapsed;
            }

            UpdateStatusText();
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Frame render failed: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _renderScheduled, 0);

            bool hasNewFrame;
            lock (_frameLock)
            {
                hasNewFrame = _latestFrame != null;
            }

            if (hasNewFrame && Interlocked.Exchange(ref _renderScheduled, 1) == 0)
            {
                ScheduleRender();
            }
        }
    }

    private void OnSessionStatusChanged(string text)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _lastSessionStatus = text;
            UpdateStatusText();
        }));
    }

    private void OnDataChannelOpenChanged(bool open)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _inputChannelOpen = open;
            UpdateStatusText();
        }));
    }

    private void OnSessionFailed(string reason)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _lastSessionStatus = "Session failed: " + reason;
            UpdateStatusText();
        }));
    }

    private void UpdateStatusText()
    {
        if (_hasFrame)
        {
            int width = Volatile.Read(ref _remoteWidth);
            int height = Volatile.Read(ref _remoteHeight);
            string text = $"Connected  •  {width} × {height}";
            if (_session?.IsSecureDesktopActive == true)
            {
                text += "  •  Secure desktop";
            }

            if (!_inputChannelOpen)
            {
                text += "  •  Input channel closed";
            }

            StatusText.Text = text;
            StatusDot.Fill = (Brush)FindResource("SuccessBrush");
            ConnectingSubtext.Text = _lastSessionStatus;
        }
        else
        {
            StatusText.Text = string.IsNullOrWhiteSpace(_lastSessionStatus) ? "Connecting..." : _lastSessionStatus;
            StatusDot.Fill = (Brush)FindResource("WarningBrush");
            ConnectingSubtext.Text = _lastSessionStatus;
        }
    }

    private void OnDisconnectClick(object sender, RoutedEventArgs e)
    {
        _ = _viewModel.DisconnectAsync("Disconnected by viewer.");
    }

    private void OnFullscreenClick(object sender, RoutedEventArgs e)
    {
        ToggleFullscreen();
    }

    private void OnCtrlAltDelClick(object sender, RoutedEventArgs e)
    {
        if (_session == null || !_inputChannelOpen)
        {
            _lastSessionStatus = "Input channel is not ready yet.";
            UpdateStatusText();
            return;
        }

        _session.SendCtrlAltDel();
        _lastSessionStatus = "Sent Ctrl+Alt+Del";
        UpdateStatusText();
    }

    private void ToggleFullscreen()
    {
        if (_isFullscreen)
        {
            ExitFullscreen();
        }
        else
        {
            EnterFullscreen();
        }
    }

    private void EnterFullscreen()
    {
        _previousWindowStyle = WindowStyle;
        _previousWindowState = WindowState;
        _previousResizeMode = ResizeMode;
        _previousTopmost = Topmost;

        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        WindowState = WindowState.Maximized;
        Topmost = false;
        _isFullscreen = true;
        FullscreenButton.Content = "Exit Fullscreen";
        RemoteImage.Focus();
    }

    private void ExitFullscreen()
    {
        WindowStyle = _previousWindowStyle;
        ResizeMode = _previousResizeMode;
        WindowState = _previousWindowState;
        Topmost = _previousTopmost;
        _isFullscreen = false;
        FullscreenButton.Content = "Fullscreen";
        RemoteImage.Focus();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        Key key = GetEffectiveKey(e);

        if (key == Key.F11)
        {
            _localKeys.Add(key);
            ToggleFullscreen();
            e.Handled = true;
            return;
        }

        if (key == Key.Escape && _isFullscreen)
        {
            _localKeys.Add(key);
            ExitFullscreen();
            e.Handled = true;
            return;
        }

        e.Handled = true;

        if (_session == null || !_inputChannelOpen)
        {
            return;
        }

        if (!TryGetKeyStroke(key, out KeyStroke stroke))
        {
            return;
        }

        int identity = GetKeyIdentity(stroke);
        _pressedKeys[identity] = stroke;
        _session.SendInput(InputProtocol.Key(stroke.VirtualKey, stroke.ScanCode, stroke.Extended, keyUp: false));
    }

    private void OnPreviewKeyUp(object sender, KeyEventArgs e)
    {
        Key key = GetEffectiveKey(e);

        if (_localKeys.Remove(key))
        {
            e.Handled = true;
            return;
        }

        e.Handled = true;

        if (_session == null || !_inputChannelOpen)
        {
            return;
        }

        if (!TryGetKeyStroke(key, out KeyStroke stroke))
        {
            return;
        }

        int identity = GetKeyIdentity(stroke);
        _pressedKeys.Remove(identity);
        _session.SendInput(InputProtocol.Key(stroke.VirtualKey, stroke.ScanCode, stroke.Extended, keyUp: true));
    }

    private void OnDeactivated(object? sender, EventArgs e)
    {
        ReleaseAllInput();
    }

    private void ReleaseAllInput()
    {
        if (_session != null && _inputChannelOpen)
        {
            foreach (KeyStroke stroke in _pressedKeys.Values)
            {
                _session.SendInput(InputProtocol.Key(stroke.VirtualKey, stroke.ScanCode, stroke.Extended, keyUp: true));
            }

            foreach (RemoteMouseButton button in _pressedButtons)
            {
                _session.SendInput(InputProtocol.MouseButton(button, down: false));
            }
        }

        _pressedKeys.Clear();
        _pressedButtons.Clear();

        if (RemoteImage.IsMouseCaptured)
        {
            RemoteImage.ReleaseMouseCapture();
        }
    }

    private void OnImageMouseMove(object sender, MouseEventArgs e)
    {
        if (_session == null || !_inputChannelOpen)
        {
            return;
        }

        if (TryMapToRemote(e.GetPosition(RemoteImage), out ushort x, out ushort y))
        {
            _session.SendInput(InputProtocol.MouseMove(x, y));
        }
    }

    private void OnImageMouseDown(object sender, MouseButtonEventArgs e)
    {
        RemoteMouseButton? button = e.ChangedButton switch
        {
            MouseButton.Left => RemoteMouseButton.Left,
            MouseButton.Right => RemoteMouseButton.Right,
            MouseButton.Middle => RemoteMouseButton.Middle,
            _ => null
        };

        if (button.HasValue)
        {
            HandleMouseButtonDown(button.Value, e);
        }
    }

    private void OnImageMouseUp(object sender, MouseButtonEventArgs e)
    {
        RemoteMouseButton? button = e.ChangedButton switch
        {
            MouseButton.Left => RemoteMouseButton.Left,
            MouseButton.Right => RemoteMouseButton.Right,
            MouseButton.Middle => RemoteMouseButton.Middle,
            _ => null
        };

        if (button.HasValue)
        {
            HandleMouseButtonUp(button.Value, e);
        }
    }

    private void HandleMouseButtonDown(RemoteMouseButton button, MouseButtonEventArgs e)
    {
        RemoteImage.Focus();
        e.Handled = true;

        if (_session == null || !_inputChannelOpen)
        {
            return;
        }

        if (TryMapToRemote(e.GetPosition(RemoteImage), out ushort x, out ushort y))
        {
            _session.SendInput(InputProtocol.MouseMove(x, y));
        }

        if (_pressedButtons.Add(button))
        {
            _session.SendInput(InputProtocol.MouseButton(button, down: true));
        }

        if (!RemoteImage.IsMouseCaptured)
        {
            RemoteImage.CaptureMouse();
        }
    }

    private void HandleMouseButtonUp(RemoteMouseButton button, MouseButtonEventArgs e)
    {
        e.Handled = true;

        if (_session != null && _inputChannelOpen)
        {
            if (TryMapToRemote(e.GetPosition(RemoteImage), out ushort x, out ushort y))
            {
                _session.SendInput(InputProtocol.MouseMove(x, y));
            }

            if (_pressedButtons.Remove(button))
            {
                _session.SendInput(InputProtocol.MouseButton(button, down: false));
            }
        }
        else
        {
            _pressedButtons.Remove(button);
        }

        if (_pressedButtons.Count == 0 && RemoteImage.IsMouseCaptured)
        {
            RemoteImage.ReleaseMouseCapture();
        }
    }

    private void OnImageMouseWheel(object sender, MouseWheelEventArgs e)
    {
        e.Handled = true;

        if (_session == null || !_inputChannelOpen)
        {
            return;
        }

        if (TryMapToRemote(e.GetPosition(RemoteImage), out ushort x, out ushort y))
        {
            _session.SendInput(InputProtocol.MouseMove(x, y));
        }

        short delta = (short)Math.Clamp(e.Delta, short.MinValue, short.MaxValue);
        _session.SendInput(InputProtocol.MouseWheel(delta));
    }

    private void OnImageLostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_session == null || !_inputChannelOpen)
        {
            _pressedButtons.Clear();
            return;
        }

        foreach (RemoteMouseButton button in _pressedButtons)
        {
            _session.SendInput(InputProtocol.MouseButton(button, down: false));
        }

        _pressedButtons.Clear();
    }

    private bool TryMapToRemote(Point point, out ushort normalizedX, out ushort normalizedY)
    {
        normalizedX = 0;
        normalizedY = 0;

        if (!_hasFrame)
        {
            return false;
        }

        int remoteWidth = Volatile.Read(ref _remoteWidth);
        int remoteHeight = Volatile.Read(ref _remoteHeight);
        double actualWidth = RemoteImage.ActualWidth;
        double actualHeight = RemoteImage.ActualHeight;

        if (remoteWidth <= 0 || remoteHeight <= 0 || actualWidth <= 0 || actualHeight <= 0)
        {
            return false;
        }

        double scale = Math.Min(actualWidth / remoteWidth, actualHeight / remoteHeight);
        double renderedWidth = remoteWidth * scale;
        double renderedHeight = remoteHeight * scale;
        double offsetX = (actualWidth - renderedWidth) / 2.0;
        double offsetY = (actualHeight - renderedHeight) / 2.0;

        double normalized = (point.X - offsetX) / renderedWidth;
        double normalizedVertical = (point.Y - offsetY) / renderedHeight;

        normalized = Math.Clamp(normalized, 0.0, 1.0);
        normalizedVertical = Math.Clamp(normalizedVertical, 0.0, 1.0);

        normalizedX = (ushort)Math.Round(normalized * 65535.0);
        normalizedY = (ushort)Math.Round(normalizedVertical * 65535.0);
        return true;
    }

    private static Key GetEffectiveKey(KeyEventArgs e)
    {
        if (e.Key == Key.System)
        {
            return e.SystemKey;
        }

        if (e.Key == Key.ImeProcessed)
        {
            return e.ImeProcessedKey;
        }

        if (e.Key == Key.DeadCharProcessed)
        {
            return e.DeadCharProcessedKey;
        }

        return e.Key;
    }

    private static bool TryGetKeyStroke(Key key, out KeyStroke stroke)
    {
        int virtualKey = KeyInterop.VirtualKeyFromKey(key);
        if (virtualKey <= 0)
        {
            stroke = default;
            return false;
        }

        uint scanCodeEx = MapVirtualKey((uint)virtualKey, 4);
        ushort scanCode = (ushort)(scanCodeEx & 0xFF);
        bool extended = ((scanCodeEx >> 16) & 0xFF) == 0xE0;

        if (scanCode == 0)
        {
            scanCode = (ushort)(MapVirtualKey((uint)virtualKey, 0) & 0xFF);
        }

        stroke = new KeyStroke((ushort)virtualKey, scanCode, extended);
        return true;
    }

    private static int GetKeyIdentity(KeyStroke stroke)
    {
        return HashCode.Combine(stroke.VirtualKey, stroke.ScanCode, stroke.Extended);
    }

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint uCode, uint uMapType);

    private readonly record struct KeyStroke(ushort VirtualKey, ushort ScanCode, bool Extended);
}
