namespace Altrove.Core.Video;

/// <summary>
/// What the virtual display driver's settings must say for the streams in Estendi, and whether that needs a reload.
/// A reload re-creates every virtual monitor, so the virtual monitors of the other receivers streaming in Estendi
/// go away for a moment: it is done only when the settings lack a monitor or a mode, and then the settings keep what
/// they had too (more monitors or modes than needed do no harm: the monitors not in use stay off the desktop).
/// </summary>
public static class VirtualDisplayPlan
{
    /// <param name="current">The driver's settings now, if Altrove wrote them (null: another text, or no file).</param>
    /// <param name="count">Virtual monitors the streams need now.</param>
    /// <param name="modes">Modes they need (width, height, refresh rate).</param>
    public static (bool Reload, int Count, IReadOnlyList<(int Width, int Height, int Refresh)> Modes) Plan(
        (int Count, IReadOnlyCollection<(int Width, int Height, int Refresh)> Modes)? current,
        int count,
        IEnumerable<(int Width, int Height, int Refresh)> modes)
    {
        var needed = modes.Distinct().ToList();
        if (current is not { } now)
            return (true, Math.Max(1, count), Sorted(needed));
        var missing = count > now.Count || needed.Any(m => !now.Modes.Contains(m));
        if (!missing)
            return (false, now.Count, Sorted(now.Modes));
        return (true, Math.Max(now.Count, count), Sorted(now.Modes.Concat(needed)));
    }

    private static List<(int Width, int Height, int Refresh)> Sorted(IEnumerable<(int Width, int Height, int Refresh)> modes) =>
        modes.Distinct().OrderBy(m => m.Width).ThenBy(m => m.Height).ThenBy(m => m.Refresh).ToList();
}
