namespace Altrove.Service;

/// <summary>
/// The service's log, next to its exe in Program Files (AltroveService.log, the one before in AltroveService.old.log):
/// a folder only administrators can write, so nobody can point the system's writes elsewhere.
/// </summary>
internal static class Log
{
    private const long MaxBytes = 256 * 1024;
    private static readonly object Lock = new();

    /// <summary>To the console instead (installing, or --console).</summary>
    public static bool ToConsole { get; set; }

    private static string FilePath => Path.Combine(Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory, "AltroveService.log");

    public static void Write(string text)
    {
        var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {text}";
        if (ToConsole)
        {
            Console.WriteLine(line);
            return;
        }
        try
        {
            lock (Lock)
            {
                var file = new FileInfo(FilePath);
                if (file.Exists && file.Length > MaxBytes)
                    File.Move(FilePath, Path.ChangeExtension(FilePath, ".old.log"), overwrite: true);
                File.AppendAllText(FilePath, line + Environment.NewLine);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
