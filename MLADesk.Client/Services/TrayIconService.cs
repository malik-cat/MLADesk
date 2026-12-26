using System.ComponentModel;
using System.Drawing;
using MLADesk.Client.ViewModels;
using WinForms = System.Windows.Forms;

namespace MLADesk.Client.Services;

/// <summary>
/// Notification-area icon with the MLADesk tooltip, quick actions and Exit command.
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private readonly MainViewModel _viewModel;
    private readonly MainWindow _window;
    private readonly WinForms.NotifyIcon _notifyIcon;
    private readonly WinForms.ContextMenuStrip _menu;
    private readonly WinForms.ToolStripMenuItem _disconnectItem;
    private readonly WinForms.ToolStripMenuItem _copyItem;
    private bool _disposed;

    public TrayIconService(MainViewModel viewModel, MainWindow window)
    {
        _viewModel = viewModel;
        _window = window;

        _menu = new WinForms.ContextMenuStrip();
        WinForms.ToolStripMenuItem openItem = new("Open MLADesk");
        openItem.Click += (_, _) => ShowMainWindow();
        _copyItem = new WinForms.ToolStripMenuItem("Copy ID");
        _copyItem.Click += (_, _) => _viewModel.CopyIdCommand.Execute(null);
        _disconnectItem = new WinForms.ToolStripMenuItem("Disconnect");
        _disconnectItem.Click += (_, _) => _viewModel.DisconnectCommand.Execute(null);
        WinForms.ToolStripMenuItem exitItem = new("Exit MLADesk");
        exitItem.Click += (_, _) => ((App)System.Windows.Application.Current).ExitApplication();

        _menu.Items.Add(openItem);
        _menu.Items.Add(_copyItem);
        _menu.Items.Add(_disconnectItem);
        _menu.Items.Add(new WinForms.ToolStripSeparator());
        _menu.Items.Add(exitItem);
        _menu.Opening += (_, _) =>
        {
            _copyItem.Enabled = _viewModel.HasLocalId;
            _disconnectItem.Enabled = _viewModel.IsInSession || _viewModel.IsConnecting;
        };

        Icon icon = SystemIcons.Application;
        try
        {
            string? executable = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(executable))
            {
                Icon? extracted = Icon.ExtractAssociatedIcon(executable);
                if (extracted != null)
                {
                    icon = extracted;
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Could not load the application icon for the tray: {ex.Message}");
        }

        _notifyIcon = new WinForms.NotifyIcon
        {
            Icon = icon,
            ContextMenuStrip = _menu,
            Visible = false
        };
        _notifyIcon.DoubleClick += (_, _) => ShowMainWindow();
        _notifyIcon.BalloonTipClicked += (_, _) => ShowMainWindow();
    }

    public void Initialize()
    {
        _notifyIcon.Visible = true;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        UpdateTooltip();
    }

    public void ShowBalloon(string title, string text)
    {
        if (_disposed)
        {
            return;
        }

        _notifyIcon.ShowBalloonTip(3000, title, text, WinForms.ToolTipIcon.Info);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _menu.Dispose();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.StatusText) or nameof(MainViewModel.FormattedLocalId) or nameof(MainViewModel.IsInSession) or nameof(MainViewModel.SessionBannerText))
        {
            UpdateTooltip();
        }
    }

    private void UpdateTooltip()
    {
        string state = _viewModel.IsInSession
            ? $"In session with {_viewModel.FormattedSessionPeerId}"
            : _viewModel.StatusText;

        string text = $"MLADesk - {state} | ID {_viewModel.FormattedLocalId}";
        if (text.Length > 63)
        {
            text = text[..63];
        }

        _notifyIcon.Text = text;
    }

    private void ShowMainWindow()
    {
        if (!_window.IsVisible)
        {
            _window.Show();
        }

        if (_window.WindowState == System.Windows.WindowState.Minimized)
        {
            _window.WindowState = System.Windows.WindowState.Normal;
        }

        _window.Activate();
        _window.Topmost = true;
        _window.Topmost = false;
        _window.Focus();
    }
}
