using Altrove.Core.Video;
using static Altrove.Capture.VirtualDisplay.DisplayConfigApi;

namespace Altrove.Capture.VirtualDisplay;

/// <summary>
/// The extra monitor for "Estendi": the driver's virtual display, put on the desktop at the size of
/// the receiver while streaming and taken off afterwards, so no phantom monitor catches the mouse.
/// </summary>
public static class VirtualMonitor
{
    // The driver's adapter is the root device it was installed as; its monitors report this EDID
    // manufacturer/product ("Generic Monitor (VDD by MTT)").
    private const string AdapterIdMarker = "MttVDD";
    private const string MonitorIdMarker = "MTT1337";

    public static bool IsDriverInstalled => DriverInstaller.IsInstalled();

    /// <summary>A Remote Desktop session shows only its own remote monitors, never the driver's.</summary>
    public static bool IsRemoteSession => GetSystemMetrics(0x1000 /* SM_REMOTESESSION */) != 0;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    /// <summary>
    /// Every output of the driver, attached or not. By the adapter's hardware id: the monitor id alone can be
    /// listed under an output that is not the driver's (a GPU's screen taken for the virtual one, then the list of
    /// screens to duplicate came out empty and the virtual monitor was never taken off). Falls back to the monitor
    /// id where Windows does not give the adapter's id.
    /// </summary>
    public static IReadOnlyList<DisplaySettings.Device> FindDevices(IReadOnlyList<DisplaySettings.Device>? all = null)
    {
        all ??= DisplaySettings.List();
        var byAdapter = all.Where(d => d.AdapterId.Contains(AdapterIdMarker, StringComparison.OrdinalIgnoreCase)).ToList();
        return byAdapter.Count > 0
            ? byAdapter
            : all.Where(d => d.MonitorId.Contains(MonitorIdMarker, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    /// <summary>
    /// The display device the virtual monitor hangs off: the one on the desktop, else the one with the driver's
    /// monitor; null if the driver is not running.
    /// </summary>
    public static DisplaySettings.Device? FindDevice()
    {
        var devices = FindDevices();
        return devices.FirstOrDefault(d => d.AttachedToDesktop)
            ?? devices.FirstOrDefault(d => d.MonitorId.Contains(MonitorIdMarker, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>True for a display device name that belongs to the virtual monitor.</summary>
    public static bool IsVirtual(string deviceName) =>
        FindDevices().Any(d => d.Name.Equals(deviceName, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The desktop areas (\\.\DISPLAYn) that show the virtual monitor and nothing else; null if Windows would not
    /// say. An area the virtual monitor duplicates together with a real monitor is not among them.
    /// </summary>
    public static IReadOnlySet<string>? VirtualSources()
    {
        if (ActivePaths() is not { } paths)
            return null;
        return paths.Where(p => p.Source is not null)
            .GroupBy(p => p.Source!, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.All(p => p.Virtual))
            .Select(g => g.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>True while the virtual monitor is on the desktop, on its own or duplicating another screen.</summary>
    public static bool IsOnDesktop =>
        ActivePaths() is { } paths ? paths.Any(p => p.Virtual) : FindDevice() is { AttachedToDesktop: true };

    /// <summary>True when Windows shows the same desktop area on the virtual monitor and on a real one.</summary>
    public static bool IsDuplicating() =>
        ActivePaths() is { } paths && paths.Where(p => p.Virtual && p.Source is not null)
            .Any(v => paths.Any(p => !p.Virtual && string.Equals(p.Source, v.Source, StringComparison.OrdinalIgnoreCase)));

    /// <summary>Each active path: its source's name and whether its monitor is the driver's.</summary>
    private static List<(string? Source, bool Virtual)>? ActivePaths()
    {
        if (QueryActive() is not { } config)
            return null;
        return config.Paths.Select(p => (SourceName(p), IsVirtualTarget(p))).ToList();
    }

    private static bool IsVirtualTarget(in PathInfo path) =>
        TargetDevicePath(path)?.Contains(MonitorIdMarker, StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>
    /// Takes every path to the virtual monitor off the desktop, whether it extends the desktop or duplicates
    /// another screen, and keeps the rest as it is. Null if the display configuration API is not usable here.
    /// </summary>
    private static bool? RemoveVirtualPaths()
    {
        if (QueryActive() is not { } config)
            return null;
        var keep = config.Paths.Where(p => !IsVirtualTarget(p)).ToList();
        // Nothing to take off, or the virtual monitor is the only screen Windows has.
        if (keep.Count == config.Paths.Length || keep.Count == 0)
            return false;

        // The supplied configuration is the whole new layout: the paths left out are turned off. Only the modes
        // the remaining paths refer to go with them, renumbered.
        var modes = new List<ModeInfo>();
        var renumbered = new Dictionary<uint, uint>();
        uint Remap(uint index)
        {
            if (index == ModeIndexInvalid || index >= config.Modes.Length)
                return ModeIndexInvalid;
            if (!renumbered.TryGetValue(index, out var mapped))
            {
                mapped = (uint)modes.Count;
                modes.Add(config.Modes[index]);
                renumbered[index] = mapped;
            }
            return mapped;
        }
        var paths = keep.Select(p =>
        {
            p.SourceModeInfoIdx = Remap(p.SourceModeInfoIdx);
            p.TargetModeInfoIdx = Remap(p.TargetModeInfoIdx);
            return p;
        }).ToArray();
        var modeArray = modes.ToArray();
        var result = SetDisplayConfig((uint)paths.Length, paths, (uint)modeArray.Length, modeArray,
            SdcApply | SdcUseSuppliedDisplayConfig | SdcAllowChanges | SdcSaveToDatabase);
        if (result != 0)
            throw new InvalidOperationException($"Windows non ha tolto lo schermo virtuale (codice {result}).");
        return true;
    }

    /// <summary>
    /// The virtual monitor's mode for a receiver: its screen in landscape, shrunk to the user's limit and
    /// the decoder's, with even sides.
    /// </summary>
    public static DisplayMode PlanMode(int displayWidth, int displayHeight, int maxWidth, int maxHeight, int? userMaxHeight, int fps)
    {
        var (width, height) = (Math.Max(displayWidth, displayHeight), Math.Min(displayWidth, displayHeight));
        if (width <= 0 || height <= 0)
            (width, height) = (1920, 1080);
        var limitHeight = userMaxHeight is > 0 ? Math.Min(maxHeight, userMaxHeight.Value) : maxHeight;
        var (w, h) = StreamSizing.Fit(width, height, maxWidth, limitHeight);
        return new DisplayMode(w, h, fps);
    }

    /// <summary>
    /// Puts the virtual monitor on the desktop at <paramref name="mode"/>, to the right of the other
    /// monitors, and returns it as a capturable monitor. Installs nothing: the driver must be there.
    /// <paramref name="alsoOffer"/> are the modes the stream may switch to later (the receiver's other resolutions):
    /// listed now, a later switch to one of them is a plain change of mode, with no reload of the driver.
    /// </summary>
    public static async Task<MonitorInfo> AttachAsync(DisplayMode mode, CancellationToken token, IEnumerable<DisplayMode>? alsoOffer = null)
    {
        // The driver only offers the modes in its settings: make sure this one is among them.
        var modes = VddControl.StandardModes.Append(mode).Concat(alsoOffer ?? Enumerable.Empty<DisplayMode>()).ToList();
        var wanted = VddControl.BuildSettings(1, modes);
        var current = File.Exists(VddControl.SettingsFile) ? await File.ReadAllTextAsync(VddControl.SettingsFile, token) : "";
        if (current != wanted)
        {
            // A reload re-creates the monitor: on the desktop, Windows refused the new mode while the old monitor was
            // going away ("rifiutato la modalità" changing resolution during a stream). Off the desktop it goes as at the start.
            if (IsOnDesktop)
                Detach();
            VddControl.WriteSettings(1, modes);
            VddControl.Reload();
        }

        var device = await WaitForModeAsync(mode, token)
            ?? throw new InvalidOperationException(IsRemoteSession
                ? "In una sessione Desktop remoto Windows non mostra lo schermo virtuale: usa Altrove dal PC stesso."
                : "Lo schermo virtuale non è comparso: prova a reinstallarlo da Altrove.");

        // Estendi needs a screen of its own: a virtual monitor that Windows shows as a copy of another screen (Win+P
        // "Duplica", or a layout Windows remembered) is taken off first and put back as an extension below.
        if (IsDuplicating())
        {
            RemoveVirtualPaths();
            device = await WaitForModeAsync(mode, token) ?? device;
        }

        // Windows can still refuse the mode for a moment after the driver re-created its monitor: try again.
        for (var attempt = 1; ; attempt++)
        {
            // Right of everything else, top edge level with the primary monitor.
            var others = Monitors.List().Where(m => !m.DeviceName.Equals(device.Name, StringComparison.OrdinalIgnoreCase)).ToList();
            var x = others.Count > 0 ? others.Max(m => m.Left + m.Width) : 0;
            var y = others.FirstOrDefault(m => m.IsPrimary)?.Top ?? 0;
            try
            {
                DisplaySettings.Attach(device.Name, mode.Width, mode.Height, mode.RefreshRate, x, y);
                break;
            }
            catch (InvalidOperationException) when (attempt < 10)
            {
                await Task.Delay(300, token);
                device = await WaitForModeAsync(mode, token) ?? device;
            }
        }

        for (var i = 0; i < 50; i++)
        {
            var monitor = Monitors.List().FirstOrDefault(m => m.DeviceName.Equals(device.Name, StringComparison.OrdinalIgnoreCase));
            if (monitor is not null && monitor.Width == mode.Width && monitor.Height == mode.Height && !IsDuplicating())
                return monitor;
            await Task.Delay(100, token);
        }
        throw new InvalidOperationException(IsDuplicating()
            ? "Windows mostra lo schermo virtuale come copia di un altro schermo invece che come estensione: premi Win+P, scegli «Estendi» e riprova."
            : $"Windows non ha attivato lo schermo virtuale a {mode.Width}×{mode.Height}.");
    }

    /// <summary>
    /// Takes the virtual monitor off the desktop if it is on it, unless it is the only screen Windows has
    /// (no monitor plugged in or turned on). Safe to call any time. True if it took one off.
    /// </summary>
    public static bool Detach()
    {
        // The display configuration API also sees, and takes off, a virtual monitor that duplicates another screen.
        try
        {
            if (RemoveVirtualPaths() is { } removed)
                return removed;
        }
        catch (InvalidOperationException)
        {
            // Try the classic way below.
        }
        var all = DisplaySettings.List();
        var virtualOnes = FindDevices(all).Where(d => d.AttachedToDesktop).ToList();
        if (virtualOnes.Count == 0 || !all.Any(d => d.AttachedToDesktop && !virtualOnes.Contains(d)))
            return false;
        foreach (var device in virtualOnes)
            DisplaySettings.Detach(device.Name);
        return true;
    }

    /// <summary>
    /// The driver's output that offers <paramref name="mode"/>, the one on the desktop first. After a reload the driver
    /// re-creates its monitor and Windows needs a moment to see it with its new modes. If none offers the mode in time
    /// (Windows may list it otherwise), any output of the driver, and null only when there is none.
    /// </summary>
    private static async Task<DisplaySettings.Device?> WaitForModeAsync(DisplayMode mode, CancellationToken token)
    {
        // Up to 10 s for the monitor to show up, then up to 3 s more for the mode.
        var withoutMode = 0;
        for (var i = 0; i < 100 && withoutMode < 30; i++)
        {
            var ready = FindDevices()
                .Where(d => DisplaySettings.HasMode(d.Name, mode.Width, mode.Height, mode.RefreshRate))
                .OrderByDescending(d => d.AttachedToDesktop)
                .FirstOrDefault();
            if (ready is not null)
                return ready;
            if (FindDevice() is not null)
                withoutMode++;
            await Task.Delay(100, token);
        }
        return FindDevice();
    }
}
