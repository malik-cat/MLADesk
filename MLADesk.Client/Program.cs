using System.ServiceProcess;
using MLADesk.Client.Services;

namespace MLADesk.Client;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Any(arg => arg.Equals("--service", StringComparison.OrdinalIgnoreCase)))
        {
            ServiceBase.Run(new MlADeskWindowsService());
            return 0;
        }

        if (args.Any(arg => arg.Equals("--secure-helper", StringComparison.OrdinalIgnoreCase)))
        {
            return SecureDesktopHelperProcess.Run(args);
        }

        if (args.Any(arg => arg.Equals("--install-service", StringComparison.OrdinalIgnoreCase)))
        {
            return ServiceInstaller.Install();
        }

        if (args.Any(arg => arg.Equals("--uninstall-service", StringComparison.OrdinalIgnoreCase)))
        {
            return ServiceInstaller.Uninstall();
        }

        App application = new();
        application.InitializeComponent();
        return application.Run();
    }
}
