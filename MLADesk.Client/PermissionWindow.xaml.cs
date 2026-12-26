using System.Media;
using System.Windows;
using System.Windows.Interop;
using MLADesk.Client.Services;

namespace MLADesk.Client;

public partial class PermissionWindow : Window
{
    public PermissionWindow(string formattedRequesterId)
    {
        InitializeComponent();
        RequesterRun.Text = formattedRequesterId;
    }

    public bool Accepted { get; private set; }
    public bool RemoteCancelled { get; private set; }

    public void CancelFromRemote()
    {
        RemoteCancelled = true;
        Close();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        AppLog.Info("Permission window loaded.");
        Activate();
        Topmost = true;
        DeclineButton.Focus();

        try
        {
            SystemSounds.Exclamation.Play();
        }
        catch
        {
        }

        IntPtr handle = new WindowInteropHelper(this).Handle;
        SecureDesktopHelper.FlashWindow(handle);
    }

    private void OnAcceptClick(object sender, RoutedEventArgs e)
    {
        AppLog.Info("Permission window: Accept clicked.");
        Accepted = true;
        Close();
    }

    private void OnDeclineClick(object sender, RoutedEventArgs e)
    {
        AppLog.Info("Permission window: Decline clicked.");
        Accepted = false;
        Close();
    }
}
