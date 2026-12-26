using System.Diagnostics;
using System.IO;
using System.Windows.Forms;

namespace MLADesk.Client.Services;

/// <summary>
/// Installs or removes the optional LocalSystem helper with sc.exe. The client is
/// already elevated by its manifest, so no extra UAC prompt is needed.
/// </summary>
public static class ServiceInstaller
{
    private const string ServiceName = "MLADeskService";

    public static int Install()
    {
        string? executable = Environment.ProcessPath;
        if (string.IsNullOrEmpty(executable) || !File.Exists(executable))
        {
            Show("MLADesk could not determine its executable path.", MessageBoxIcon.Error);
            return 1;
        }

        string binPath = $"\\\"{executable}\\\" --service";
        int create = RunSc($"create {ServiceName} binPath= \"{binPath}\" start= auto DisplayName= \"MLADesk Secure Desktop Helper\"");
        if (create != 0)
        {
            Show("Could not create the MLADeskService. Run MLADesk as Administrator and try again.", MessageBoxIcon.Error);
            return create;
        }

        RunSc($"description {ServiceName} \"Provides Ctrl+Alt+Del and UAC secure desktop capture/input for MLADesk.\"");
        int start = RunSc($"start {ServiceName}");
        if (start != 0)
        {
            Show("MLADeskService was installed but could not be started. Check the Windows Event Log.", MessageBoxIcon.Warning);
            return start;
        }

        Show("MLADeskService installed and started. UAC secure desktop support is now available.", MessageBoxIcon.Information);
        return 0;
    }

    public static int Uninstall()
    {
        RunSc($"stop {ServiceName}");
        int delete = RunSc($"delete {ServiceName}");
        if (delete != 0)
        {
            Show("Could not remove MLADeskService. It may not be installed.", MessageBoxIcon.Warning);
            return delete;
        }

        Show("MLADeskService removed.", MessageBoxIcon.Information);
        return 0;
    }

    private static int RunSc(string arguments)
    {
        try
        {
            using Process process = new();
            process.StartInfo = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "sc.exe"),
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            process.Start();
            string output = process.StandardOutput.ReadToEnd();
            string error = process.StandardError.ReadToEnd();
            process.WaitForExit(15_000);

            if (process.ExitCode != 0)
            {
                AppLog.Warn($"sc.exe {arguments} exited with {process.ExitCode}: {output} {error}");
            }

            return process.ExitCode;
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "Could not run sc.exe.");
            return 1;
        }
    }

    private static void Show(string text, MessageBoxIcon icon)
    {
        MessageBox.Show(text, "MLADesk", MessageBoxButtons.OK, icon);
    }
}
