using System.Threading;
using System.Windows;
using System.Windows.Threading;
using MLADesk.Client.Models;
using MLADesk.Client.Services;
using MLADesk.Client.ViewModels;
using Application = System.Windows.Application;
using MessageBox = System.Windows.MessageBox;

namespace MLADesk.Client;

public partial class App : Application
{
    private bool _exiting;
    private bool _disposed;

    public MainViewModel? ViewModel { get; private set; }
    public MainWindow? MainWindowInstance { get; private set; }
    public TrayIconService? Tray { get; private set; }
    public AppSettings? Settings { get; private set; }
    public bool IsExiting => _exiting;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        SIPSorcery.LogFactory.Set(new SipsorceryLoggerFactory());

        try
        {
            Settings = AppConfig.CreateSettings();
            AppLog.Info($"Signaling URL: {Settings.Signaling.Url}");
            ViewModel = new MainViewModel(Settings);
            MainWindowInstance = new MainWindow(ViewModel, Settings);
            MainWindow = MainWindowInstance;
            MainWindowInstance.Show();

            Tray = new TrayIconService(ViewModel, MainWindowInstance);
            Tray.Initialize();

            ViewModel.Start();
            AppLog.Info("MLADesk started.");
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "MLADesk failed to start.");
            MessageBox.Show("MLADesk could not start:\n\n" + ex.Message, "MLADesk", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    public async void ExitApplication()
    {
        await RequestExitAsync();
    }

    public async Task RequestExitAsync()
    {
        if (_exiting)
        {
            return;
        }

        _exiting = true;
        AppLog.Info("MLADesk is exiting.");

        try
        {
            if (ViewModel != null)
            {
                await ViewModel.DisposeAsync();
            }
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "Error while shutting down.");
        }

        Tray?.Dispose();
        Tray = null;
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (!_disposed)
        {
            _disposed = true;
            Tray?.Dispose();
            Tray = null;

            if (ViewModel != null)
            {
                try
                {
                    Task.Run(async () => await ViewModel.DisposeAsync()).Wait(TimeSpan.FromSeconds(3));
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"Final cleanup warning: {ex.Message}");
                }
            }
        }

        base.OnExit(e);
    }
}
