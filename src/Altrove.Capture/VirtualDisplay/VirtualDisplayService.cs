using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.ServiceProcess;
using System.Text;
using Altrove.Core.VirtualDisplay;
using Altrove.Service;
using Microsoft.Win32;

namespace Altrove.Capture.VirtualDisplay;

/// <summary>
/// Altrove's side of its Windows service for the virtual display (<see cref="DisplayServiceProtocol"/>): the driver's
/// device is on only while a <see cref="Lease"/> is held, so its monitors cannot outlive Altrove (an exit, a crash,
/// Windows shutting down during a stream). The service lives in Program Files\Altrove whatever installed Altrove (Setup,
/// a Portable zip): Altrove carries its copy in service\AltroveService.exe and installs or updates it as administrator.
/// Without it (declined, or a build without the service), Altrove takes the monitors off the desktop as before.
/// </summary>
public static class VirtualDisplayService
{
    private const string ServiceKey = $@"SYSTEM\CurrentControlSet\Services\{DisplayServiceProtocol.ServiceName}";

    /// <summary>The service's exe this copy of Altrove carries (publish.ps1 puts it there).</summary>
    public static string BundledExe => Path.Combine(AppContext.BaseDirectory, "service", "AltroveService.exe");

    public static bool IsBundled => File.Exists(BundledExe);

    /// <summary>The revision of the service installed, null if there is none.</summary>
    public static int? InstalledRevision
    {
        get
        {
            try
            {
                using var parameters = Registry.LocalMachine.OpenSubKey(ServiceKey + @"\Parameters");
                return parameters?.GetValue("Revision") is int revision ? revision : null;
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
            {
                return null;
            }
        }
    }

    /// <summary>Installed (any revision: they all answer the same way). Then the device is on only with a lease.</summary>
    public static bool IsInstalled => InstalledRevision is not null;

    /// <summary>Installed and as new as the one this copy of Altrove carries.</summary>
    public static bool IsCurrent => InstalledRevision >= DisplayServiceProtocol.Revision;

    public static bool IsRunning
    {
        get
        {
            try
            {
                using var service = new ServiceController(DisplayServiceProtocol.ServiceName);
                return service.Status == ServiceControllerStatus.Running;
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                return false;
            }
        }
    }

    /// <summary>The driver's device is turned off (by the service): only the service can turn it on again.</summary>
    public static bool IsDeviceOff => VddDevice.Query() == VddDevice.State.Off;

    /// <summary>The driver's device, in words: «acceso», «spento», «non installato»…</summary>
    public static string DeviceState => VddDevice.Describe(VddDevice.Query());

    /// <summary>
    /// Installs or updates the service from <see cref="BundledExe"/> and starts it. Needs administrator rights (an
    /// elevated Altrove or altrove-cli). Throws <see cref="InvalidOperationException"/> with the reason.
    /// </summary>
    public static void Install()
    {
        if (!IsBundled)
            throw new InvalidOperationException($"Manca {BundledExe}.");
        var start = new ProcessStartInfo(BundledExe, "--install")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(TimeSpan.FromSeconds(90)))
            throw new InvalidOperationException("L'installazione del servizio non è finita in tempo.");
        if (process.ExitCode != 0)
            throw new InvalidOperationException((errors.Result + output.Result).Trim() is { Length: > 0 } why ? why : $"codice {process.ExitCode}");
    }

    /// <summary>
    /// Altrove is being uninstalled: asks Windows to remove the service as administrator (the user is asked), without
    /// waiting. Declined, the service stays, harmless: it keeps the virtual display off. The question is asked by a
    /// PowerShell of its own: the uninstaller gives this process little time, and Windows' question waits for the user.
    /// </summary>
    public static void StartUninstall()
    {
        if (InstalledExe() is not { } exe || !File.Exists(exe))
            return;
        try
        {
            var quoted = exe.Replace("'", "''");
            Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
                $"-NoProfile -NonInteractive -WindowStyle Hidden -Command \"Start-Process -FilePath '{quoted}' -ArgumentList '--uninstall' -Verb RunAs -WindowStyle Hidden\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            })?.Dispose();
        }
        catch (Win32Exception)
        {
            // No PowerShell: the service stays.
        }
    }

    /// <summary>Where the installed service's exe is, from its registration.</summary>
    public static string? InstalledExe()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(ServiceKey);
            return (key?.GetValue("ImagePath") as string)?.Trim().Trim('"');
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    /// <summary>
    /// Asks the service for the virtual display: when this returns, the driver's device is on, and it stays on until the
    /// lease is disposed (or this process ends). Throws <see cref="InvalidOperationException"/> with the reason.
    /// </summary>
    public static async Task<Lease> AcquireAsync(CancellationToken token)
    {
        var pipe = new NamedPipeClientStream(".", DisplayServiceProtocol.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            try
            {
                await pipe.ConnectAsync(5000, token);
            }
            catch (System.TimeoutException)
            {
                throw new InvalidOperationException($"Il servizio «{DisplayServiceProtocol.DisplayName}» non risponde: riavvia il PC, o premi di nuovo Trasmetti per reinstallarlo.");
            }
            catch (UnauthorizedAccessException)
            {
                throw new InvalidOperationException($"Il servizio «{DisplayServiceProtocol.DisplayName}» accetta solo chi usa il PC.");
            }
            // Turning the device on takes a few seconds.
            using var answer = CancellationTokenSource.CreateLinkedTokenSource(token);
            answer.CancelAfter(TimeSpan.FromSeconds(30));
            string? line;
            try
            {
                line = await ReadLineAsync(pipe, answer.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new InvalidOperationException("Il servizio dello schermo virtuale non ha risposto in tempo.");
            }
            catch (IOException ex)
            {
                throw new InvalidOperationException($"Il servizio dello schermo virtuale ha chiuso il collegamento: {ex.Message}");
            }
            var reply = DisplayServiceProtocol.ParseReply(line)
                ?? throw new InvalidOperationException("Il servizio dello schermo virtuale ha risposto in modo inatteso.");
            if (reply.Error is { } error)
                throw new InvalidOperationException($"Il servizio non ha acceso lo schermo virtuale: {error}");
            return new Lease(pipe, reply.Revision);
        }
        catch
        {
            await pipe.DisposeAsync();
            throw;
        }
    }

    private static async Task<string?> ReadLineAsync(Stream stream, CancellationToken token)
    {
        var bytes = new List<byte>();
        var one = new byte[1];
        while (bytes.Count < 1024)
        {
            if (await stream.ReadAsync(one, token) == 0)
                return bytes.Count == 0 ? null : Encoding.UTF8.GetString(bytes.ToArray());
            if (one[0] == '\n')
                return Encoding.UTF8.GetString(bytes.ToArray());
            bytes.Add(one[0]);
        }
        return null;
    }

    /// <summary>The virtual display stays on while this is held: dispose it once no stream needs it.</summary>
    public sealed class Lease : IDisposable
    {
        private readonly NamedPipeClientStream _pipe;
        private volatile bool _connected = true;
        private volatile bool _disposed;

        internal Lease(NamedPipeClientStream pipe, int revision)
        {
            _pipe = pipe;
            Revision = revision;
            _ = WatchAsync();
        }

        /// <summary>The revision of the service that answered.</summary>
        public int Revision { get; }

        /// <summary>False once the service went away (stopped, updated, restarted): it turned the device off, ask again.</summary>
        public bool IsAlive => _connected && !_disposed;

        private async Task WatchAsync()
        {
            var buffer = new byte[16];
            try
            {
                while (await _pipe.ReadAsync(buffer) > 0)
                {
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
            {
            }
            _connected = false;
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _pipe.Dispose();
        }
    }
}
