namespace Altrove.Core.VirtualDisplay;

/// <summary>
/// Altrove's Windows service for the virtual display driver (src/Altrove.Service): it runs as the system, so it may turn
/// the driver's device on and off, which a user's program may not. A program that needs the virtual monitors connects
/// to its named pipe and keeps the connection open: the device is on while at least one connection is, and goes off a
/// moment after the last one closes, however it closes (Altrove exits, crashes, is ended from Task Manager, Windows
/// logs off). At its start, with Windows, the service turns the device off.
/// On connecting, the service turns the device on and answers one line: <see cref="Ready"/> or <see cref="Failed"/>.
/// The client sends nothing.
/// </summary>
public static class DisplayServiceProtocol
{
    public const string ServiceName = "AltroveDisplay";
    public const string DisplayName = "Altrove – schermo virtuale";
    public const string Description = "Accende lo schermo virtuale di Altrove solo mentre Altrove trasmette in Estendi.";
    public const string PipeName = "Altrove.VirtualDisplay";

    /// <summary>
    /// The service's revision: bump it whenever AltroveService.exe changes, and an older one installed makes Altrove ask to
    /// update it (the administrator's permission, once). Not the app's version: an update of Altrove alone must not ask.
    /// Every revision answers the same way, so an older service still works until it is updated.
    /// </summary>
    public const int Revision = 1;

    /// <summary>After the last connection closes, the device stays on this long: a stream starting again at once keeps it.</summary>
    public static readonly TimeSpan OffDelay = TimeSpan.FromSeconds(2);

    private const string Prefix = "altrove-display";

    public static string Ready(int revision) => $"{Prefix} {revision} ok";

    public static string Failed(int revision, string why) => $"{Prefix} {revision} error {why.ReplaceLineEndings(" ").Trim()}";

    /// <summary>The service's answer: its revision and, if the device did not come on, why. Null for any other text.</summary>
    public static (int Revision, string? Error)? ParseReply(string? line)
    {
        var parts = line?.Trim().Split(' ', 4, StringSplitOptions.RemoveEmptyEntries);
        if (parts is not { Length: >= 3 } || parts[0] != Prefix || !int.TryParse(parts[1], out var revision) || revision < 1)
            return null;
        return parts[2] switch
        {
            "ok" when parts.Length == 3 => (revision, null),
            "error" => (revision, parts.Length == 4 ? parts[3] : "errore sconosciuto"),
            _ => null,
        };
    }
}

/// <summary>
/// The service's count of connections, for when to turn the device on and off. Not thread-safe: the service holds a lock.
/// </summary>
public sealed class DisplayLeases
{
    private int _count;
    private int _generation;

    public int Count => _count;

    /// <summary>A connection came: the device must be on (a pending turn-off is called off).</summary>
    public void Acquire()
    {
        _count++;
        _generation++;
    }

    /// <summary>
    /// A connection closed. Null while others remain; otherwise a token: after <see cref="DisplayServiceProtocol.OffDelay"/>
    /// the device goes off if <see cref="StillIdle"/> says so.
    /// </summary>
    public int? Release()
    {
        if (_count == 0)
            return null;
        _count--;
        _generation++;
        return _count == 0 ? _generation : null;
    }

    /// <summary>Nothing connected since the release that gave <paramref name="token"/>.</summary>
    public bool StillIdle(int token) => _count == 0 && _generation == token;
}
