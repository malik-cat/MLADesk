using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Text;

namespace MLADesk.Client.Services;

/// <summary>
/// Optional LocalSystem service. It provides three things an elevated interactive
/// process cannot do reliably on its own:
///   1. SendSAS for Ctrl+Alt+Del.
///   2. Launch the interactive MLADesk client in the active console session.
///   3. Launch a SYSTEM helper on WinSta0\Winlogon so UAC secure desktop frames and
///      input can be relayed to the interactive client over a named pipe.
/// Install with: MLADesk.exe --install-service
/// </summary>
public sealed class MlADeskWindowsService : ServiceBase
{
    private const uint TokenAllAccess = 0x000F01FF;
    private const uint MaximumAllowed = 0x02000000;
    private const int SecurityImpersonation = 2;
    private const int TokenPrimary = 1;
    private const int TokenSessionId = 12;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint CreateNoWindow = 0x08000000;

    private CancellationTokenSource? _cts;
    private Task? _acceptTask;

    public MlADeskWindowsService()
    {
        ServiceName = "MLADeskService";
        CanStop = true;
        CanShutdown = true;
        AutoLog = true;
    }

    protected override void OnStart(string[] args)
    {
        SecureDesktopHelper.EnableTcbPrivilege();
        SecureDesktopHelper.EnablePrivilege("SeAssignPrimaryTokenPrivilege");
        SecureDesktopHelper.EnablePrivilege("SeIncreaseQuotaPrivilege");

        _cts = new CancellationTokenSource();
        _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
        AppLog.Info("MLADeskService started.");
    }

    protected override void OnStop()
    {
        StopService();
    }

    protected override void OnShutdown()
    {
        StopService();
        base.OnShutdown();
    }

    private void StopService()
    {
        try
        {
            _cts?.Cancel();
            _acceptTask?.Wait(TimeSpan.FromSeconds(3));
        }
        catch (AggregateException)
        {
        }

        _cts?.Dispose();
        _cts = null;
        AppLog.Info("MLADeskService stopped.");
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = new NamedPipeServerStream(
                    ServiceClient.PipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                NamedPipeServerStream connectedPipe = pipe;
                pipe = null;
                _ = Task.Run(() => HandleClientAsync(connectedPipe, cancellationToken), cancellationToken);
            }
            catch (OperationCanceledException)
            {
                pipe?.Dispose();
                break;
            }
            catch (Exception ex)
            {
                pipe?.Dispose();
                AppLog.Error(ex, "MLADeskService pipe accept failed.");
                try
                {
                    await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private static async Task HandleClientAsync(NamedPipeServerStream pipe, CancellationToken cancellationToken)
    {
        using (pipe)
        using (StreamReader reader = new(pipe, Encoding.UTF8, false, 1024, leaveOpen: true))
        using (StreamWriter writer = new(pipe, new UTF8Encoding(false), 1024, leaveOpen: true) { AutoFlush = true })
        {
            try
            {
                while (!cancellationToken.IsCancellationRequested && pipe.IsConnected)
                {
                    string? line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                    if (line == null)
                    {
                        break;
                    }

                    string response = ExecuteCommand(line.Trim());
                    await writer.WriteLineAsync(response.AsMemory(), cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
            {
            }
        }
    }

    private static string ExecuteCommand(string command)
    {
        try
        {
            if (command.Equals("PING", StringComparison.OrdinalIgnoreCase))
            {
                return "OK PONG";
            }

            if (command.Equals("SEND_SAS", StringComparison.OrdinalIgnoreCase))
            {
                SecureDesktopHelper.EnableTcbPrivilege();
                return SecureDesktopHelper.TrySendSas(false) ? "OK" : "ERR SendSAS failed.";
            }

            if (command.StartsWith("START_SECURE_HELPER ", StringComparison.OrdinalIgnoreCase))
            {
                string pipeName = command["START_SECURE_HELPER ".Length..].Trim();
                if (!IsValidPipeName(pipeName))
                {
                    return "ERR Invalid helper pipe name.";
                }

                return LaunchSecureHelper(pipeName);
            }

            if (command.Equals("LAUNCH", StringComparison.OrdinalIgnoreCase))
            {
                return LaunchInteractiveClient();
            }

            if (command.Equals("STATUS", StringComparison.OrdinalIgnoreCase))
            {
                return $"OK {WTSGetActiveConsoleSessionId()} {SecureDesktopHelper.GetInputDesktopName()}";
            }

            return "ERR Unknown command.";
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, $"Service command '{command}' failed.");
            return "ERR " + ex.Message.Replace('\r', ' ').Replace('\n', ' ');
        }
    }

    private static bool IsValidPipeName(string pipeName)
    {
        return pipeName.Length is > 0 and <= 200 &&
               pipeName.StartsWith("MLADesk.Secure.", StringComparison.Ordinal) &&
               pipeName.All(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_');
    }

    private static string LaunchSecureHelper(string pipeName)
    {
        uint sessionId = WTSGetActiveConsoleSessionId();
        if (sessionId == uint.MaxValue)
        {
            return "ERR No active console session.";
        }

        IntPtr processToken = IntPtr.Zero;
        IntPtr primaryToken = IntPtr.Zero;
        try
        {
            if (!OpenProcessToken(GetCurrentProcess(), TokenAllAccess, out processToken))
            {
                return $"ERR OpenProcessToken failed: {new Win32Exception(Marshal.GetLastWin32Error()).Message}";
            }

            if (!DuplicateTokenEx(processToken, MaximumAllowed, IntPtr.Zero, SecurityImpersonation, TokenPrimary, out primaryToken))
            {
                return $"ERR DuplicateTokenEx failed: {new Win32Exception(Marshal.GetLastWin32Error()).Message}";
            }

            if (!SetTokenInformation(primaryToken, TokenSessionId, ref sessionId, sizeof(uint)))
            {
                return $"ERR SetTokenInformation failed: {new Win32Exception(Marshal.GetLastWin32Error()).Message}";
            }

            return LaunchWithToken(primaryToken, $"--secure-helper \"{pipeName}\"", "WinSta0\\Winlogon", noWindow: true);
        }
        finally
        {
            if (primaryToken != IntPtr.Zero)
            {
                CloseHandle(primaryToken);
            }

            if (processToken != IntPtr.Zero)
            {
                CloseHandle(processToken);
            }
        }
    }

    private static string LaunchInteractiveClient()
    {
        uint sessionId = WTSGetActiveConsoleSessionId();
        if (sessionId == uint.MaxValue)
        {
            return "ERR No active console session.";
        }

        IntPtr userToken = IntPtr.Zero;
        IntPtr primaryToken = IntPtr.Zero;
        try
        {
            if (!WTSQueryUserToken(sessionId, out userToken))
            {
                return $"ERR WTSQueryUserToken failed: {new Win32Exception(Marshal.GetLastWin32Error()).Message}";
            }

            if (!DuplicateTokenEx(userToken, MaximumAllowed, IntPtr.Zero, SecurityImpersonation, TokenPrimary, out primaryToken))
            {
                return $"ERR DuplicateTokenEx failed: {new Win32Exception(Marshal.GetLastWin32Error()).Message}";
            }

            return LaunchWithToken(primaryToken, string.Empty, "winsta0\\default", noWindow: false);
        }
        finally
        {
            if (primaryToken != IntPtr.Zero)
            {
                CloseHandle(primaryToken);
            }

            if (userToken != IntPtr.Zero)
            {
                CloseHandle(userToken);
            }
        }
    }

    private static string LaunchWithToken(IntPtr token, string arguments, string desktop, bool noWindow)
    {
        string? executable = Environment.ProcessPath;
        if (string.IsNullOrEmpty(executable) || !File.Exists(executable))
        {
            return "ERR Could not determine the MLADesk executable path.";
        }

        string commandLine = $"\"{executable}\"" + (string.IsNullOrWhiteSpace(arguments) ? string.Empty : " " + arguments);
        IntPtr environment = IntPtr.Zero;
        bool environmentCreated = CreateEnvironmentBlock(out environment, token, false);

        STARTUPINFO startupInfo = new()
        {
            cb = Marshal.SizeOf<STARTUPINFO>(),
            lpDesktop = desktop
        };

        uint creationFlags = CreateUnicodeEnvironment | (noWindow ? CreateNoWindow : 0);
        string? workingDirectory = Path.GetDirectoryName(executable);

        bool created = CreateProcessAsUser(
            token,
            executable,
            new StringBuilder(commandLine),
            IntPtr.Zero,
            IntPtr.Zero,
            false,
            creationFlags,
            environmentCreated ? environment : IntPtr.Zero,
            workingDirectory,
            ref startupInfo,
            out PROCESS_INFORMATION processInformation);

        int error = created ? 0 : Marshal.GetLastWin32Error();

        if (environmentCreated && environment != IntPtr.Zero)
        {
            DestroyEnvironmentBlock(environment);
        }

        if (!created)
        {
            return $"ERR CreateProcessAsUser failed: {new Win32Exception(error).Message}";
        }

        CloseHandle(processInformation.hThread);
        CloseHandle(processInformation.hProcess);
        return $"OK {processInformation.dwProcessId}";
    }

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQueryUserToken(uint sessionId, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateTokenEx(IntPtr existingToken, uint desiredAccess, IntPtr tokenAttributes, int impersonationLevel, int tokenType, out IntPtr newToken);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetTokenInformation(IntPtr tokenHandle, int tokenInformationClass, ref uint tokenInformation, int tokenInformationLength);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessAsUser(
        IntPtr hToken,
        string? lpApplicationName,
        StringBuilder lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string? lpCurrentDirectory,
        ref STARTUPINFO lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateEnvironmentBlock(out IntPtr lpEnvironment, IntPtr hToken, [MarshalAs(UnmanagedType.Bool)] bool bInherit);

    [DllImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyEnvironmentBlock(IntPtr lpEnvironment);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public uint dwProcessId;
        public uint dwThreadId;
    }
}
