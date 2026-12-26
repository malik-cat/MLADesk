using System.Windows;
using MLADesk.Client.Models;
using MLADesk.Client.Services;
using MLADesk.Client.ViewModels;
using Application = System.Windows.Application;

namespace MLADesk.Client;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly AppSettings _settings;
    private readonly Queue<IncomingRequestInfo> _permissionQueue = new();

    private PermissionWindow? _permissionWindow;
    private IncomingRequestInfo? _currentPermission;
    private ViewerWindow? _viewerWindow;
    private bool _closingViewer;
    private bool _trayHintShown;

    public MainWindow(MainViewModel viewModel, AppSettings settings)
    {
        InitializeComponent();
        _viewModel = viewModel;
        _settings = settings;
        DataContext = viewModel;

        _viewModel.IncomingRequestReceived += OnIncomingRequest;
        _viewModel.IncomingRequestCancelled += OnIncomingRequestCancelled;
        _viewModel.SessionStarted += OnSessionStarted;
        _viewModel.SessionEnded += OnSessionEnded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        RemoteIdTextBox.Focus();
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        App app = (App)Application.Current;

        if (app.IsExiting)
        {
            return;
        }

        if (_settings.Ui.MinimizeToTrayOnClose)
        {
            e.Cancel = true;
            Hide();

            if (!_trayHintShown)
            {
                _trayHintShown = true;
                app.Tray?.ShowBalloon("MLADesk is still running", "MLADesk is in the notification area. Right-click the tray icon and choose Exit to quit.");
            }
        }
        else
        {
            e.Cancel = true;
            app.ExitApplication();
        }
    }

    private void OnIncomingRequest(IncomingRequestInfo info)
    {
        _permissionQueue.Enqueue(info);
        ShowNextPermission();
    }

    private void OnIncomingRequestCancelled(string requestId)
    {
        if (_currentPermission?.RequestId == requestId)
        {
            _permissionWindow?.CancelFromRemote();
            return;
        }

        if (_permissionQueue.Count == 0)
        {
            return;
        }

        List<IncomingRequestInfo> remaining = _permissionQueue.Where(item => item.RequestId != requestId).ToList();
        _permissionQueue.Clear();
        foreach (IncomingRequestInfo item in remaining)
        {
            _permissionQueue.Enqueue(item);
        }
    }

    private void ShowNextPermission()
    {
        if (_permissionWindow != null)
        {
            return;
        }

        while (_permissionQueue.Count > 0)
        {
            IncomingRequestInfo info = _permissionQueue.Dequeue();
            _currentPermission = info;

            PermissionWindow dialog = new(info.FormattedFromId);
            _permissionWindow = dialog;
            AppLog.Info($"Showing permission dialog for request {info.RequestId}.");
            dialog.ShowDialog();

            bool accepted = dialog.Accepted;
            bool remoteCancelled = dialog.RemoteCancelled;
            AppLog.Info($"Permission dialog closed: accepted={accepted}, remoteCancelled={remoteCancelled}.");

            _permissionWindow = null;
            _currentPermission = null;

            if (!remoteCancelled)
            {
                _ = _viewModel.RespondToRequestAsync(info.RequestId, accepted);
            }

            if (accepted)
            {
                // The server declines every other pending request for this host.
                _permissionQueue.Clear();
                break;
            }
        }
    }

    private void OnSessionStarted(SessionInfo info)
    {
        if (info.Role != SessionRole.Viewer)
        {
            return;
        }

        _closingViewer = false;
        ViewerWindow viewer = new(_viewModel, info);
        _viewerWindow = viewer;
        viewer.Closed += (_, _) =>
        {
            if (ReferenceEquals(_viewerWindow, viewer))
            {
                _viewerWindow = null;
            }

            if (!_closingViewer)
            {
                _ = _viewModel.DisconnectAsync("Viewer window closed.");
            }
        };
        viewer.Show();
        viewer.Activate();
    }

    private void OnSessionEnded(string reason)
    {
        if (_viewerWindow != null)
        {
            _closingViewer = true;
            try
            {
                _viewerWindow.Close();
            }
            catch (InvalidOperationException)
            {
            }

            _viewerWindow = null;
            _closingViewer = false;
        }
    }
}
