using System.IO;
using System.IO.Pipes;
using System.Text;

namespace MLADesk.Client.Services;

/// <summary>
/// Client side of the optional LocalSystem helper service. Every call fails soft when
/// the service is not installed, so MLADesk still works as an elevated desktop app.
/// </summary>
public static class ServiceClient
{
    public const string PipeName = "MLADesk.Service";

    public static async Task<string?> SendCommandAsync(string command, int timeoutMs = 1500)
    {
        try
        {
            using NamedPipeClientStream pipe = new(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            using CancellationTokenSource timeout = new(timeoutMs);
            await pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);

            using StreamWriter writer = new(pipe, new UTF8Encoding(false), 1024, leaveOpen: true) { AutoFlush = true };
            using StreamReader reader = new(pipe, Encoding.UTF8, false, 1024, leaveOpen: true);

            await writer.WriteLineAsync(command.AsMemory(), timeout.Token).ConfigureAwait(false);
            string? response = await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false);
            return response;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static async Task<bool> IsServiceAvailableAsync()
    {
        string? response = await SendCommandAsync("PING", 600).ConfigureAwait(false);
        return response != null && response.StartsWith("OK", StringComparison.Ordinal);
    }

    public static async Task<bool> SendSasAsync()
    {
        string? response = await SendCommandAsync("SEND_SAS", 2500).ConfigureAwait(false);
        return response != null && response.StartsWith("OK", StringComparison.Ordinal);
    }

    public static async Task<bool> StartSecureHelperAsync(string pipeName)
    {
        string? response = await SendCommandAsync("START_SECURE_HELPER " + pipeName, 4000).ConfigureAwait(false);
        return response != null && response.StartsWith("OK", StringComparison.Ordinal);
    }
}
