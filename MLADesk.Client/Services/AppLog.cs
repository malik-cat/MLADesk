using System.Diagnostics;
using System.IO;
using System.Text;

namespace MLADesk.Client.Services;

/// <summary>
/// Small thread-safe file logger. WPF applications have no console, so diagnostics go
/// to %LOCALAPPDATA%\MLADesk\logs\mladesk.log.
/// </summary>
public static class AppLog
{
    private static readonly object Gate = new();
    private static readonly string LogDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MLADesk",
        "logs");
    private static readonly string LogPath = Path.Combine(LogDirectory, "mladesk.log");
    private const long MaxLogBytes = 5 * 1024 * 1024;

    public static string FilePath => LogPath;

    public static void Info(string message) => Write("INFO", message, null);

    public static void Warn(string message) => Write("WARN", message, null);

    public static void Error(string message) => Write("ERROR", message, null);

    public static void Error(Exception exception, string message) => Write("ERROR", message, exception);

    private static void Write(string level, string message, Exception? exception)
    {
        string line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} [{level}] {message}";
        if (exception != null)
        {
            line += Environment.NewLine + exception;
        }

        Debug.WriteLine(line);

        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(LogDirectory);
                FileInfo info = new(LogPath);
                if (info.Exists && info.Length > MaxLogBytes)
                {
                    string oldPath = LogPath + ".old";
                    File.Delete(oldPath);
                    File.Move(LogPath, oldPath);
                }

                File.AppendAllText(LogPath, line + Environment.NewLine, Encoding.UTF8);
            }
            catch
            {
                // Logging must never take down a remote session.
            }
        }
    }
}
