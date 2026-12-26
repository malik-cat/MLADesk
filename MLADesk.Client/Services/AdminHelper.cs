using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace MLADesk.Client.Services;

/// <summary>
/// Administrator-mode helpers for the portable executable:
///   * detect whether the current process is elevated;
///   * relaunch the same MLADesk.exe with Verb="runas" (one-click UAC elevation);
///   * open the active input desktop and attach a worker thread to it so UAC
///     prompts and other secure desktops can be captured and controlled.
/// </summary>
public static class AdminHelper
{
    private const uint DesktopReadObjects = 0x0001;
    private const uint DesktopWriteObjects = 0x0080;
    private const uint DesktopSwitchDesktop = 0x0100;
    private const int UoiName = 2;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenInputDesktop(uint dwFlags, [MarshalAs(UnmanagedType.Bool)] bool fInherit, uint dwDesiredAccess);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseDesktop(IntPtr hDesktop);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetThreadDesktop(uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetThreadDesktop(IntPtr hDesktop);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetUserObjectInformation(IntPtr hObj, int nIndex, StringBuilder pvInfo, int nLength, out int lpnLengthNeeded);

    public static bool IsAdministrator()
    {
        try
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            WindowsPrincipal principal = new(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Starts a new instance of the current single-file executable with the "runas"
    /// verb. Returns true only when the elevated process was actually created. The
    /// caller should exit the current standard-mode instance after a successful start.
    /// </summary>
    public static bool RelaunchAsAdministrator()
    {
        string? executable = Environment.ProcessPath;
        if (string.IsNullOrEmpty(executable) || !File.Exists(executable))
        {
            AppLog.Error("Could not determine the MLADesk executable path for elevation.");
            return false;
        }

        try
        {
            ProcessStartInfo startInfo = new()
            {
                FileName = executable,
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = Path.GetDirectoryName(executable) ?? Environment.CurrentDirectory
            };

            Process? process = Process.Start(startInfo);
            if (process == null)
            {
                AppLog.Warn("The elevated MLADesk process was not created.");
                return false;
            }

            AppLog.Info($"Started elevated MLADesk process {process.Id}.");
            return true;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // ERROR_CANCELLED: the user declined the UAC prompt.
            AppLog.Info("Administrator elevation was cancelled by the user.");
            return false;
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "Administrator elevation failed.");
            return false;
        }
    }

    /// <summary>Returns the name of the current input desktop, or an empty string if it cannot be opened.</summary>
    public static string GetInputDesktopName()
    {
        IntPtr desktop = OpenInputDesktop(0, false, DesktopReadObjects | DesktopWriteObjects | DesktopSwitchDesktop);
        if (desktop == IntPtr.Zero)
        {
            return string.Empty;
        }

        try
        {
            StringBuilder name = new(256);
            if (GetUserObjectInformation(desktop, UoiName, name, name.Capacity * sizeof(char), out _))
            {
                return name.ToString();
            }

            return string.Empty;
        }
        finally
        {
            CloseDesktop(desktop);
        }
    }

    public static bool IsSecureDesktop(string? desktopName)
    {
        return !string.IsNullOrEmpty(desktopName) &&
               !desktopName.Equals("Default", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Calls OpenInputDesktop and SetThreadDesktop so the calling thread is attached
    /// to the active input desktop (Default, Winlogon/UAC, or another secure desktop).
    /// Call only from a dedicated worker thread that has not created windows or hooks.
    /// </summary>
    public static bool EnsureThreadOnInputDesktop()
    {
        IntPtr inputDesktop = OpenInputDesktop(0, false, DesktopReadObjects | DesktopWriteObjects | DesktopSwitchDesktop);
        if (inputDesktop == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            IntPtr currentDesktop = GetThreadDesktop(GetCurrentThreadId());
            if (currentDesktop == inputDesktop)
            {
                return true;
            }

            if (SetThreadDesktop(inputDesktop))
            {
                return true;
            }

            int error = Marshal.GetLastWin32Error();
            AppLog.Warn($"SetThreadDesktop failed with Win32 error {error}.");
            return false;
        }
        finally
        {
            CloseDesktop(inputDesktop);
        }
    }
}
