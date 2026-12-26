using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace MLADesk.Client.Services;

/// <summary>
/// Win32 helpers for the interactive input desktop. A thread that has no windows or
/// hooks can call <see cref="EnsureThreadOnInputDesktop"/> to follow the current input
/// desktop (Default, Winlogon/UAC, or another secure desktop). When MLADesk runs as
/// LocalSystem this lets the capture and input worker threads reach the UAC desktop.
/// </summary>
public static class SecureDesktopHelper
{
    private const uint TokenAdjustPrivileges = 0x0020;
    private const uint TokenQuery = 0x0008;
    private const uint SePrivilegeEnabled = 0x00000002;

    [DllImport("sas.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SendSAS([MarshalAs(UnmanagedType.Bool)] bool asUser);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LookupPrivilegeValue(string? systemName, string name, out Luid luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AdjustTokenPrivileges(IntPtr tokenHandle, [MarshalAs(UnmanagedType.Bool)] bool disableAllPrivileges, ref TokenPrivileges newState, int bufferLength, IntPtr previousState, IntPtr returnLength);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll")]
    private static extern void CloseHandle(IntPtr handle);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlashWindowEx(ref FlashWindowInfo flashInfo);

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenPrivileges
    {
        public uint PrivilegeCount;
        public Luid Luid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashWindowInfo
    {
        public uint Size;
        public IntPtr Hwnd;
        public uint Flags;
        public uint Count;
        public uint Timeout;
    }

    /// <summary>Returns the name of the current input desktop, or an empty string if it cannot be opened.</summary>
    public static string GetInputDesktopName() => AdminHelper.GetInputDesktopName();

    public static bool IsSecureDesktop(string? desktopName) => AdminHelper.IsSecureDesktop(desktopName);

    /// <summary>
    /// Attaches the calling thread to the current input desktop. Call this only from a
    /// dedicated worker thread that has not created windows or hooks.
    /// </summary>
    public static bool EnsureThreadOnInputDesktop() => AdminHelper.EnsureThreadOnInputDesktop();

    /// <summary>
    /// Enables SeTcbPrivilege for the current process. LocalSystem services have this
    /// privilege; an elevated interactive process usually does not.
    /// </summary>
    public static bool EnableTcbPrivilege() => EnablePrivilege("SeTcbPrivilege");

    public static bool EnablePrivilege(string privilegeName)
    {
        IntPtr token = IntPtr.Zero;
        try
        {
            if (!OpenProcessToken(GetCurrentProcess(), TokenAdjustPrivileges | TokenQuery, out token))
            {
                return false;
            }

            if (!LookupPrivilegeValue(null, privilegeName, out Luid luid))
            {
                return false;
            }

            TokenPrivileges privileges = new()
            {
                PrivilegeCount = 1,
                Luid = luid,
                Attributes = SePrivilegeEnabled
            };

            if (!AdjustTokenPrivileges(token, false, ref privileges, 0, IntPtr.Zero, IntPtr.Zero))
            {
                return false;
            }

            return Marshal.GetLastWin32Error() == 0;
        }
        finally
        {
            if (token != IntPtr.Zero)
            {
                CloseHandle(token);
            }
        }
    }

    public static bool TrySendSas(bool asUser)
    {
        try
        {
            EnableTcbPrivilege();
            return SendSAS(asUser);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    /// <summary>
    /// Sends Ctrl+Alt+Del. The LocalSystem MLADesk service is asked first because
    /// SendSAS works reliably from session 0; direct SendSAS and a SendInput fallback
    /// are attempted for elevated interactive installs.
    /// </summary>
    public static async Task<bool> SendCtrlAltDelAsync()
    {
        if (await ServiceClient.SendSasAsync().ConfigureAwait(false))
        {
            return true;
        }

        if (TrySendSas(true) || TrySendSas(false))
        {
            return true;
        }

        return SendCtrlAltDelViaSendInput();
    }

    public static void FlashWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        FlashWindowInfo info = new()
        {
            Size = (uint)Marshal.SizeOf<FlashWindowInfo>(),
            Hwnd = hwnd,
            Flags = 0x00000003 | 0x0000000C,
            Count = 4,
            Timeout = 0
        };

        FlashWindowEx(ref info);
    }

    private static bool SendCtrlAltDelViaSendInput()
    {
        try
        {
            InputController.SendKeySequence(
                (0x11, 0x1D, false), // Ctrl
                (0x12, 0x38, false), // Alt
                (0x2E, 0x53, true)); // Delete (extended)
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Ctrl+Alt+Del fallback failed: {ex.Message}");
            return false;
        }
    }
}
