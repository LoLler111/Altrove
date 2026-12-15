using System.Diagnostics;
using System.Security.Principal;
using System.ServiceProcess;
using Altrove.Core.VirtualDisplay;
using Microsoft.Win32;

namespace Altrove.Service;

/// <summary>
/// Installing and removing the service, as administrator. The exe is copied to Program Files\Altrove: never run by the
/// system from where Altrove is (its own folder, or a Portable zip's), which the user can write.
/// </summary>
internal static class Setup
{
    public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Altrove");
    public static string Target => Path.Combine(Folder, "AltroveService.exe");

    private const string ServiceKey = $@"SYSTEM\CurrentControlSet\Services\{DisplayServiceProtocol.ServiceName}";

    /// <summary>Copies this exe to Program Files, registers it (or updates it) and starts it. 0 if all went well.</summary>
    public static int Install()
    {
        Log.ToConsole = true;
        if (!IsAdministrator)
        {
            Console.Error.WriteLine("Serve il permesso di amministratore.");
            return 5;
        }
        try
        {
            var exists = Exists();
            if (exists)
                Stop();
            Directory.CreateDirectory(Folder);
            var self = Path.GetFullPath(Environment.ProcessPath!);
            if (!self.Equals(Path.GetFullPath(Target), StringComparison.OrdinalIgnoreCase))
                CopyOver(self, Target);
            // Quoted: a path with spaces left bare could run C:\Program.exe as the system.
            var binary = $"\"{Target}\"";
            if (exists)
                Sc("config", DisplayServiceProtocol.ServiceName, "binPath=", binary, "start=", "auto");
            else
                Sc("create", DisplayServiceProtocol.ServiceName, "binPath=", binary, "start=", "auto", "DisplayName=", DisplayServiceProtocol.DisplayName);
            Sc("description", DisplayServiceProtocol.ServiceName, DisplayServiceProtocol.Description);
            // Ended by an error: Windows starts it again (5 s, 5 s, then 1 min), forgetting after a day.
            Sc("failure", DisplayServiceProtocol.ServiceName, "reset=", "86400", "actions=", "restart/5000/restart/5000/restart/60000");
            // Last: Altrove reads it to know the service is there and up to date.
            using (var parameters = Registry.LocalMachine.CreateSubKey(ServiceKey + @"\Parameters"))
                parameters.SetValue("Revision", DisplayServiceProtocol.Revision, RegistryValueKind.DWord);
            using (var service = new ServiceController(DisplayServiceProtocol.ServiceName))
            {
                service.Start();
                service.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(20));
            }
            Log.Write($"Servizio installato in {Target} e avviato (revisione {DisplayServiceProtocol.Revision}).");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Servizio non installato: {ex.Message}");
            return 1;
        }
    }

    /// <summary>
    /// Stops and removes the service and its files. The virtual display's device stays as it is, off unless a stream
    /// was running: without Altrove's service, nobody would take its monitor off the desktop again.
    /// </summary>
    public static int Uninstall()
    {
        Log.ToConsole = true;
        if (!IsAdministrator)
        {
            Console.Error.WriteLine("Serve il permesso di amministratore.");
            return 5;
        }
        try
        {
            if (Exists())
            {
                Stop();
                Sc("delete", DisplayServiceProtocol.ServiceName);
            }
            RemoveFiles();
            Log.Write("Servizio tolto.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Servizio non tolto: {ex.Message}");
            return 1;
        }
    }

    private static bool IsAdministrator => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    private static bool Exists()
    {
        using var key = Registry.LocalMachine.OpenSubKey(ServiceKey);
        return key is not null;
    }

    private static void Stop()
    {
        using var service = new ServiceController(DisplayServiceProtocol.ServiceName);
        try
        {
            if (service.Status is ServiceControllerStatus.Stopped)
                return;
            service.Stop();
            service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(20));
        }
        catch (InvalidOperationException)
        {
            // Registered but not running, or being removed: nothing to stop.
        }
    }

    // The old exe may stay locked for a moment after its service stopped.
    private static void CopyOver(string source, string target)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Copy(source, target, overwrite: true);
                return;
            }
            catch (IOException) when (attempt < 40)
            {
                Thread.Sleep(250);
            }
        }
    }

    private static void RemoveFiles()
    {
        string[] files = [Target, Path.Combine(Folder, "AltroveService.log"), Path.Combine(Folder, "AltroveService.old.log")];
        var self = Path.GetFullPath(Environment.ProcessPath!);
        if (self.Equals(Path.GetFullPath(Target), StringComparison.OrdinalIgnoreCase))
        {
            // This very exe: deleted by a command that waits for it to end.
            var delete = string.Join(" ", files.Select(f => $"\"{f}\""));
            Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                $"/c ping -n 3 127.0.0.1 >nul & del /f /q {delete} & rmdir \"{Folder}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
            });
            return;
        }
        foreach (var file in files)
            File.Delete(file);
        if (Directory.Exists(Folder) && !Directory.EnumerateFileSystemEntries(Folder).Any())
            Directory.Delete(Folder);
    }

    private static void Sc(params string[] arguments)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe"))
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"sc {arguments[0]}: codice {process.ExitCode}. {output.Trim()}");
    }
}
