using System.IO;
using System.IO.Pipes;

namespace MLADesk.Client.Services;

/// <summary>
/// Host side of the secure-desktop bridge. It creates a named pipe, asks the
/// LocalSystem service to launch MLADesk.exe --secure-helper on Winlogon, receives
/// encoded VP8 frames while UAC is on screen and forwards input back to the helper.
/// </summary>
public sealed class SecureHelperHost : IAsyncDisposable
{
    private readonly string _pipeName;
    private readonly Action<byte[]> _frameReceived;
    private readonly Action<bool> _secureStateChanged;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private NamedPipeServerStream? _pipe;
    private Task? _waitTask;
    private Task? _readTask;
    private volatile bool _secureActive;
    private int _disposed;

    public SecureHelperHost(string pipeName, Action<byte[]> frameReceived, Action<bool> secureStateChanged)
    {
        _pipeName = pipeName;
        _frameReceived = frameReceived;
        _secureStateChanged = secureStateChanged;
    }

    public static string CreatePipeName()
    {
        return $"MLADesk.Secure.{Environment.ProcessId}.{Guid.NewGuid():N}";
    }

    public bool IsSecureActive => _secureActive;
    public bool IsConnected => _pipe?.IsConnected == true;

    public async Task<bool> StartAsync()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        try
        {
            _pipe = new NamedPipeServerStream(
                _pipeName,
                PipeDirection.InOut,
                1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous);

            _waitTask = _pipe.WaitForConnectionAsync(_cts.Token);
            bool requested = await ServiceClient.StartSecureHelperAsync(_pipeName).ConfigureAwait(false);
            if (!requested || Volatile.Read(ref _disposed) != 0)
            {
                TryCancel();
                return false;
            }

            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await _waitTask.WaitAsync(timeout.Token).ConfigureAwait(false);

            if (Volatile.Read(ref _disposed) != 0)
            {
                return false;
            }

            _readTask = Task.Run(() => ReadLoopAsync(_cts.Token));
            AppLog.Info("Secure desktop helper connected.");
            return true;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or TimeoutException or ObjectDisposedException)
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                AppLog.Warn($"Secure desktop helper unavailable: {ex.Message}");
            }

            TryCancel();
            return false;
        }
    }

    public async Task SendInputAsync(byte[] data)
    {
        if (data.Length == 0 || _pipe == null || !_pipe.IsConnected || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            byte[] message = SecureHelperProtocol.Pack(SecureHelperProtocol.Input, data);
            await SecureHelperProtocol.WriteAsync(_pipe, message, _writeLock, _cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        TryCancel();
        try
        {
            _pipe?.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }

        if (_waitTask != null)
        {
            try
            {
                await _waitTask.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
            {
            }
        }

        if (_readTask != null)
        {
            try
            {
                await _readTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        _writeLock.Dispose();
        _cts.Dispose();
    }

    private void TryCancel()
    {
        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task ReadLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested && _pipe != null)
            {
                (byte Type, byte[] Payload)? message = await SecureHelperProtocol.ReadAsync(_pipe, cancellationToken).ConfigureAwait(false);
                if (message == null)
                {
                    break;
                }

                if (message.Value.Type == SecureHelperProtocol.Frame)
                {
                    _frameReceived(message.Value.Payload);
                }
                else if (message.Value.Type == SecureHelperProtocol.Status)
                {
                    bool active = message.Value.Payload.Length > 0 && message.Value.Payload[0] != 0;
                    if (active != _secureActive)
                    {
                        _secureActive = active;
                        _secureStateChanged(active);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
        }
        finally
        {
            if (_secureActive)
            {
                _secureActive = false;
                _secureStateChanged(false);
            }
        }
    }
}
