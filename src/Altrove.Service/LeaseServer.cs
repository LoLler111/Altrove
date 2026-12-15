using System.ComponentModel;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Altrove.Core.VirtualDisplay;

namespace Altrove.Service;

/// <summary>
/// The pipe of <see cref="DisplayServiceProtocol"/>: the virtual display driver's device is on while at least one program
/// is connected, and goes off <see cref="DisplayServiceProtocol.OffDelay"/> after the last one leaves, however it leaves.
/// </summary>
internal sealed class LeaseServer
{
    private readonly DisplayLeases _leases = new();
    private readonly object _lock = new();
    // One change of the device at a time, in the order asked.
    private readonly SemaphoreSlim _device = new(1, 1);

    public async Task RunAsync(CancellationToken stop)
    {
        // With Windows starting (or the service just updated) no program can be connected yet: whatever Windows
        // remembered, the virtual monitors go away until Altrove asks for them.
        await SetDeviceAsync(on: false, "avvio del servizio", stillWanted: () => true);
        while (!stop.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            try
            {
                pipe = CreatePipe();
            }
            catch (IOException ex)
            {
                Log.Write($"Pipe non creata: {ex.Message}");
                await Task.Delay(TimeSpan.FromSeconds(1), stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                continue;
            }
            try
            {
                await pipe.WaitForConnectionAsync(stop);
            }
            catch (OperationCanceledException)
            {
                await pipe.DisposeAsync();
                break;
            }
            catch (IOException ex)
            {
                Log.Write($"Collegamento non riuscito: {ex.Message}");
                await pipe.DisposeAsync();
                continue;
            }
            _ = ServeAsync(pipe, stop);
        }
    }

    /// <summary>
    /// Only the system, administrators and the people at the PC (also in Remote Desktop): never from the network. Users get
    /// read and write, not the right to make instances of the pipe, so no program can stand in for the service.
    /// </summary>
    private static NamedPipeServerStream CreatePipe()
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(DisplayServiceProtocol.PipeName, PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken stop)
    {
        await using (pipe)
        {
            int count;
            lock (_lock)
            {
                _leases.Acquire();
                count = _leases.Count;
            }
            Log.Write($"Un programma chiede lo schermo virtuale ({count} collegati).");
            string reply;
            try
            {
                await SetDeviceAsync(on: true, "richiesta di Altrove", stillWanted: () => true);
                reply = DisplayServiceProtocol.Ready(DisplayServiceProtocol.Revision);
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                reply = DisplayServiceProtocol.Failed(DisplayServiceProtocol.Revision, ex.Message);
            }
            try
            {
                await pipe.WriteAsync(Encoding.UTF8.GetBytes(reply + "\n"), stop);
                await pipe.FlushAsync(stop);
                // The program sends nothing: the read ends when it closes the pipe, or its process ends.
                var buffer = new byte[64];
                while (await pipe.ReadAsync(buffer, stop) > 0)
                {
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
            {
            }
        }

        int? token;
        int left;
        lock (_lock)
        {
            token = _leases.Release();
            left = _leases.Count;
        }
        Log.Write($"Un programma ha lasciato lo schermo virtuale ({left} collegati).");
        if (token is not { } idle || stop.IsCancellationRequested)
            return;
        // A stream that starts again at once (a change of settings, a reconnection) keeps the device as it is.
        await Task.Delay(DisplayServiceProtocol.OffDelay, stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (stop.IsCancellationRequested)
            return;
        try
        {
            await SetDeviceAsync(on: false, "nessun programma lo usa più", () =>
            {
                lock (_lock)
                    return _leases.StillIdle(idle);
            });
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            // Already logged; the next program to leave tries again.
        }
    }

    /// <param name="stillWanted">Checked once it is this change's turn: a program may have come meanwhile.</param>
    private async Task SetDeviceAsync(bool on, string why, Func<bool> stillWanted)
    {
        await _device.WaitAsync();
        try
        {
            if (!stillWanted())
                return;
            var report = await Task.Run(() => VddDevice.Set(on));
            Log.Write($"Schermo virtuale {(on ? "acceso" : "spento")} ({why}): {string.Join("; ", report)}.");
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            Log.Write($"Schermo virtuale non {(on ? "acceso" : "spento")} ({why}): {ex.Message}");
            if (on)
                throw;
        }
        finally
        {
            _device.Release();
        }
    }
}
