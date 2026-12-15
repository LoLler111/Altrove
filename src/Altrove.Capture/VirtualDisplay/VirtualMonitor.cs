using Altrove.Core.Video;
using static Altrove.Capture.VirtualDisplay.DisplayConfigApi;

namespace Altrove.Capture.VirtualDisplay;

/// <summary>
/// The extra monitors for "Estendi": the driver's virtual displays, one per receiver, put on the desktop at the size of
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
    /// Takes the paths to virtual monitors off the desktop (all of them, or those whose desktop area
    /// <paramref name="remove"/> picks), whether they extend the desktop or duplicate another screen, and keeps the rest
    /// as it is. Null if the display configuration API is not usable here.
    /// </summary>
    private static bool? RemoveVirtualPaths(Func<string?, bool>? remove = null)
    {
        if (QueryActive() is not { } config)
            return null;
        var keep = config.Paths.Where(p => !IsVirtualTarget(p) || (remove is not null && !remove(SourceName(p)))).ToList();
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
    /// The refresh rate of the virtual monitors: the primary screen's (60 if Windows does not say, or outside 60–240 Hz),
    /// whatever the stream's frame rate. A virtual monitor at the stream's 30 or 60 Hz next to a 144 Hz screen made
    /// windows dragged onto it stutter on the PC too (Windows composes screens of mixed rates badly); the stream keeps
    /// its own rate anyway, the frame pacer drops the extra frames.
    /// </summary>
    public static int MatchingRefreshRate()
    {
        var primary = Monitors.List().FirstOrDefault(m => m.IsPrimary && !m.IsVirtual);
        var rate = primary is null ? 0 : DisplaySettings.Current(primary.DeviceName)?.Refresh ?? 0;
        return rate is >= 60 and <= 240 ? rate : 60;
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
    /// monitors, and returns it as a capturable monitor (one receiver at a time: altrove-cli). Installs nothing: the
    /// driver must be there. <paramref name="alsoOffer"/> are the modes the stream may switch to later.
    /// </summary>
    public static async Task<MonitorInfo> AttachAsync(DisplayMode mode, CancellationToken token, IEnumerable<DisplayMode>? alsoOffer = null)
    {
        Prepare(1, VddControl.StandardModes.Append(mode).Concat(alsoOffer ?? []));
        return await AttachAsync(mode, Altrove.Core.Protocol.MonitorPositions.Right, new HashSet<string>(), null, token);
    }

    /// <summary>True if <see cref="Prepare"/> would reload the driver (the virtual monitors in use go away for a moment).</summary>
    public static bool NeedsReload(int count, IEnumerable<DisplayMode> modes) => Plan(count, modes).Reload;

    private static (bool Reload, int Count, IReadOnlyList<(int Width, int Height, int Refresh)> Modes) Plan(int count, IEnumerable<DisplayMode> modes) =>
        VirtualDisplayPlan.Plan(VddControl.ReadSettings(), count,
            VddControl.StandardModes.Concat(modes).Select(m => (m.Width, m.Height, m.RefreshRate)));

    /// <summary>
    /// Makes the driver offer <paramref name="count"/> virtual monitors with these modes (on top of the standard ones).
    /// The driver offers only the modes in its settings: a missing one needs a reload, which re-creates every virtual
    /// monitor and takes them off the desktop first (Windows refused the new mode while the old monitor was going away).
    /// True if it reloaded: the caller attaches again the virtual monitors other streams were using.
    /// </summary>
    public static bool Prepare(int count, IEnumerable<DisplayMode> modes)
    {
        var plan = Plan(count, modes);
        if (!plan.Reload)
            return false;
        if (IsOnDesktop)
            Detach();
        VddControl.WriteSettings(plan.Count, plan.Modes.Select(m => new DisplayMode(m.Width, m.Height, m.Refresh)));
        VddControl.Reload();
        return true;
    }

    /// <summary>
    /// Before the service turns the driver's device on (<see cref="VirtualDisplayService"/>): settings with exactly
    /// <paramref name="count"/> monitors and the modes needed, which the driver reads as it starts, so no reload follows.
    /// Exactly that many: the driver brings them all up and Windows may put them on the desktop. Only while the device is
    /// off; on, <see cref="Prepare"/>.
    /// </summary>
    public static void PrepareOff(int count, IEnumerable<DisplayMode> modes)
    {
        count = Math.Max(1, count);
        var plan = Plan(count, modes);
        if (!plan.Reload && VddControl.ReadSettings()?.Count == count)
            return;
        VddControl.WriteSettings(count, plan.Modes.Select(m => new DisplayMode(m.Width, m.Height, m.Refresh)));
    }

    /// <summary>
    /// Back to the driver's minimum, one monitor, once no stream needs them: the others made for more receivers go
    /// away for good instead of staying detached (the driver cannot go below one; the one left stays off the desktop).
    /// Only when Altrove wrote the settings. Reloads the driver: call it while nothing streams. True if it reloaded.
    /// </summary>
    public static bool ShrinkToOne()
    {
        if (VddControl.ReadSettings() is not { Count: > 1 } settings)
            return false;
        if (IsOnDesktop)
            Detach();
        VddControl.WriteSettings(1, settings.Modes.Select(m => new DisplayMode(m.Width, m.Height, m.Refresh)));
        VddControl.Reload();
        return true;
    }

    /// <summary>
    /// Puts a virtual monitor on the desktop at <paramref name="mode"/>, next to the primary screen on the side
    /// <paramref name="position"/> names (<see cref="MonitorPlacement"/>), and returns it as a capturable monitor.
    /// <paramref name="taken"/> are the virtual monitors other receivers stream to; <paramref name="prefer"/> the one
    /// this receiver had, kept when it can. <see cref="Prepare"/> first.
    /// </summary>
    public static async Task<MonitorInfo> AttachAsync(DisplayMode mode, string position, IReadOnlySet<string> taken, string? prefer, CancellationToken token)
    {
        var device = await WaitForModeAsync(mode, taken, prefer, token)
            ?? throw new InvalidOperationException(IsRemoteSession
                ? "In una sessione Desktop remoto Windows non mostra lo schermo virtuale: usa Altrove dal PC stesso."
                : taken.Count > 0
                    ? "Non c'è un altro schermo virtuale libero: ferma un ricevitore in Estendi e riprova."
                    : "Lo schermo virtuale non è comparso: prova a reinstallarlo da Altrove.");

        // Estendi needs a screen of its own: a virtual monitor that Windows shows as a copy of another screen (Win+P
        // "Duplica", or a layout Windows remembered) is taken off first and put back as an extension below.
        if (IsDuplicating())
        {
            RemoveVirtualPaths(source => source is null || !taken.Contains(source));
            device = await WaitForModeAsync(mode, taken, device.Name, token) ?? device;
        }

        // Windows can still refuse the mode for a moment after the driver re-created its monitor: try again.
        for (var attempt = 1; ; attempt++)
        {
            var others = Monitors.List()
                .Where(m => !m.DeviceName.Equals(device.Name, StringComparison.OrdinalIgnoreCase))
                .Select(m => new ScreenRect(m.Left, m.Top, m.Width, m.Height, m.IsPrimary))
                .ToList();
            var (x, y) = MonitorPlacement.Place(others, mode.Width, mode.Height, position);
            try
            {
                DisplaySettings.Attach(device.Name, mode.Width, mode.Height, mode.RefreshRate, x, y);
                break;
            }
            catch (InvalidOperationException) when (attempt < 10)
            {
                await Task.Delay(300, token);
                device = await WaitForModeAsync(mode, taken, device.Name, token) ?? device;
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
    /// Takes one virtual monitor off the desktop (a receiver in Estendi stopped while others go on). Never the only
    /// screen Windows has. True if it took it off.
    /// </summary>
    public static bool Detach(string deviceName)
    {
        try
        {
            if (RemoveVirtualPaths(source => string.Equals(source, deviceName, StringComparison.OrdinalIgnoreCase)) is { } removed)
                return removed;
        }
        catch (InvalidOperationException)
        {
            // Try the classic way below.
        }
        var all = DisplaySettings.List();
        var device = FindDevices(all).FirstOrDefault(d => d.AttachedToDesktop && d.Name.Equals(deviceName, StringComparison.OrdinalIgnoreCase));
        if (device is null || !all.Any(d => d.AttachedToDesktop && d != device))
            return false;
        DisplaySettings.Detach(device.Name);
        return true;
    }

    /// <summary>Takes off the desktop every virtual monitor but those in <paramref name="inUse"/> (streams in Estendi).</summary>
    public static bool DetachExcept(IReadOnlySet<string> inUse)
    {
        if (inUse.Count == 0)
            return Detach();
        try
        {
            return RemoveVirtualPaths(source => source is null || !inUse.Contains(source)) ?? false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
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
    /// A driver's output that offers <paramref name="mode"/> and no other receiver streams to: <paramref name="prefer"/>
    /// first, then one on the desktop. After a reload the driver re-creates its monitors and Windows needs a moment to see
    /// them with their new modes. If none offers the mode in time (Windows may list it otherwise), any free output of the
    /// driver, and null only when there is none.
    /// </summary>
    private static async Task<DisplaySettings.Device?> WaitForModeAsync(DisplayMode mode, IReadOnlySet<string> taken, string? prefer, CancellationToken token)
    {
        IEnumerable<DisplaySettings.Device> Free() => FindDevices().Where(d => !taken.Contains(d.Name));
        // Up to 10 s for the monitor to show up, then up to 3 s more for the mode.
        var withoutMode = 0;
        for (var i = 0; i < 100 && withoutMode < 30; i++)
        {
            var ready = Free()
                .Where(d => DisplaySettings.HasMode(d.Name, mode.Width, mode.Height, mode.RefreshRate))
                .OrderByDescending(d => d.Name.Equals(prefer, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(d => d.AttachedToDesktop)
                .FirstOrDefault();
            if (ready is not null)
                return ready;
            if (Free().Any(d => d.MonitorId.Contains(MonitorIdMarker, StringComparison.OrdinalIgnoreCase)))
                withoutMode++;
            await Task.Delay(100, token);
        }
        var free = Free().ToList();
        return free.FirstOrDefault(d => d.Name.Equals(prefer, StringComparison.OrdinalIgnoreCase))
            ?? free.FirstOrDefault(d => d.AttachedToDesktop)
            ?? free.FirstOrDefault(d => d.MonitorId.Contains(MonitorIdMarker, StringComparison.OrdinalIgnoreCase));
    }
}
