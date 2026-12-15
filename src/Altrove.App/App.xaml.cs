using System.IO;
using System.Windows;
using Altrove.Capture.VirtualDisplay;

namespace Altrove.App;

public partial class App : Application
{
    /// <summary>Argument of the elevated copy of Altrove that installs the virtual display driver.</summary>
    public const string InstallVirtualDisplayArgument = "--install-virtual-display";

    /// <summary>Argument of the elevated copy of Altrove that installs or updates the virtual display's service alone.</summary>
    public const string InstallDisplayServiceArgument = "--install-display-service";

    /// <summary>Argument of the elevated copy of Altrove that installs usbip-win2's drivers for the tablet's microphone.</summary>
    public const string InstallMicArgument = "--install-mic";

    /// <summary>Exit code of that copy when Windows must restart before the microphone works (as Windows Installer's).</summary>
    public const int ExitRestartNeeded = 3010;

    /// <summary>Where errors nobody caught end up, for bug reports: %LOCALAPPDATA%\Altrove\altrove.log.</summary>
    public static string LogPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Altrove", "altrove.log");

    // Past this the log becomes altrove.old.log (the one before is dropped): at most about 2 MB on disk, ever.
    private const long MaxLogBytes = 1024 * 1024;
    private static readonly object LogLock = new();

    public static void Log(string text)
    {
        try
        {
            lock (LogLock)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
                RotateLog();
                File.AppendAllText(LogPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {text}{Environment.NewLine}");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Past <see cref="MaxLogBytes"/> the log becomes altrove.old.log. One much bigger (written before there was a
    /// limit, or by a loop of errors) keeps only its last megabyte there, so the 2 MB hold from the first rotation.
    /// A failure here (the file in use by another copy) never costs the line being written.
    /// </summary>
    private static void RotateLog()
    {
        try
        {
            var file = new FileInfo(LogPath);
            if (!file.Exists || file.Length <= MaxLogBytes)
                return;
            var old = Path.ChangeExtension(LogPath, ".old.log");
            if (file.Length <= 2 * MaxLogBytes)
            {
                File.Move(LogPath, old, overwrite: true);
                return;
            }
            using (var source = new FileStream(LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var target = new FileStream(old, FileMode.Create, FileAccess.Write))
            {
                source.Seek(-MaxLogBytes, SeekOrigin.End);
                // From the first whole line on.
                int b;
                while ((b = source.ReadByte()) >= 0 && b != '\n')
                {
                }
                var note = System.Text.Encoding.UTF8.GetBytes($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] (log precedente tagliato: solo l'ultima parte){Environment.NewLine}");
                target.Write(note);
                source.CopyTo(target);
            }
            File.Delete(LogPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // An oversized log from an older version shrinks at once, not at the first line written.
        lock (LogLock)
            RotateLog();
        AppDomain.CurrentDomain.UnhandledException += (_, args) => Log($"Errore non gestito: {args.ExceptionObject}");
        TaskScheduler.UnobservedTaskException += (_, args) => Log($"Errore in un'attività: {args.Exception}");
        DispatcherUnhandledException += (_, args) => Log($"Errore nell'interfaccia: {args.Exception}");
        if (e.Args.Contains(InstallVirtualDisplayArgument))
        {
            Shutdown(InstallVirtualDisplay());
            return;
        }
        if (e.Args.Contains(InstallDisplayServiceArgument))
        {
            Shutdown(InstallDisplayService(quiet: false));
            return;
        }
        if (e.Args.Contains(InstallMicArgument))
        {
            Shutdown(InstallMic());
            return;
        }
        new MainWindow().Show();
    }

    /// <summary>
    /// Runs as administrator: installs the driver, then the service that turns it on only while Altrove streams in Estendi.
    /// A service that fails leaves the driver usable (Altrove then takes its monitor off the desktop, as before).
    /// </summary>
    private static int InstallVirtualDisplay()
    {
        try
        {
            var inf = Path.Combine(AppContext.BaseDirectory, "VirtualDisplayDriver", "MttVDD.inf");
            DriverInstaller.Install(inf, VddControl.BuildSettings(1, VddControl.StandardModes));
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Installazione dello schermo virtuale non riuscita:\n{ex.Message}", "Altrove", MessageBoxButton.OK, MessageBoxImage.Error);
            return 1;
        }
        if (VirtualDisplayService.IsBundled)
            InstallDisplayService(quiet: true);
        return 0;
    }

    /// <summary>Runs as administrator: installs or updates the virtual display's service (Program Files\Altrove) and starts it.</summary>
    private static int InstallDisplayService(bool quiet)
    {
        try
        {
            VirtualDisplayService.Install();
            return 0;
        }
        catch (Exception ex)
        {
            Log($"Servizio dello schermo virtuale non installato: {ex.Message}");
            if (!quiet)
                MessageBox.Show($"Installazione del servizio dello schermo virtuale non riuscita:\n{ex.Message}", "Altrove", MessageBoxButton.OK, MessageBoxImage.Error);
            return 1;
        }
    }

    /// <summary>Runs as administrator: installs the drivers of the bundled usbip-win2.</summary>
    private static int InstallMic()
    {
        try
        {
            return Altrove.Capture.Microphone.UsbIpSetup.Install() ? ExitRestartNeeded : 0;
        }
        catch (Exception ex)
        {
            Log($"Installazione di usbip-win2 non riuscita: {ex}");
            MessageBox.Show($"Installazione del microfono non riuscita:\n{ex.Message}", "Altrove", MessageBoxButton.OK, MessageBoxImage.Error);
            return 1;
        }
    }
}
