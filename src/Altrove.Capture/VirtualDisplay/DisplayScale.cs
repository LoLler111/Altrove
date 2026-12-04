using System.Runtime.InteropServices;
using static Altrove.Capture.VirtualDisplay.DisplayConfigApi;

namespace Altrove.Capture.VirtualDisplay;

/// <summary>
/// Windows' per-monitor scale (Settings → Display → Scale), read and set like the Settings app does: through
/// DisplayConfigGet/SetDeviceInfo with the undocumented DPI scale requests (-3 and -4). The values are steps
/// relative to the scale Windows recommends for that monitor. No administrator rights needed.
/// </summary>
public static class DisplayScale
{
    /// <summary>The steps Windows uses, in percent; a monitor offers a range of them.</summary>
    private static readonly int[] Steps = [100, 125, 150, 175, 200, 225, 250, 300, 350, 400, 450, 500];

    /// <summary>Current scale and the ones Windows allows for <paramref name="deviceName"/> (e.g. \\.\DISPLAY11); null if not found.</summary>
    public static (int Current, IReadOnlyList<int> Available)? Get(string deviceName)
    {
        if (Find(deviceName) is not { } source)
            return null;
        var request = new DpiScaleGet
        {
            Header = new DeviceInfoHeader { Type = GetDpiScale, Size = (uint)Marshal.SizeOf<DpiScaleGet>(), AdapterId = source.AdapterId, Id = source.Id },
        };
        if (DisplayConfigGetDeviceInfo(ref request) != 0)
            return null;
        var recommended = -request.MinScaleRel;
        var current = Math.Clamp(recommended + request.CurScaleRel, 0, Steps.Length - 1);
        var last = Math.Clamp(recommended + request.MaxScaleRel, 0, Steps.Length - 1);
        return (Steps[current], Steps[..(last + 1)]);
    }

    /// <summary>Sets the scale in percent (one of <see cref="Get"/>'s values). False if Windows refused or the monitor is gone.</summary>
    public static bool Set(string deviceName, int percent)
    {
        if (Find(deviceName) is not { } source)
            return false;
        var target = Array.IndexOf(Steps, percent);
        if (target < 0)
            return false;
        var get = new DpiScaleGet
        {
            Header = new DeviceInfoHeader { Type = GetDpiScale, Size = (uint)Marshal.SizeOf<DpiScaleGet>(), AdapterId = source.AdapterId, Id = source.Id },
        };
        if (DisplayConfigGetDeviceInfo(ref get) != 0)
            return false;
        var recommended = -get.MinScaleRel;
        var set = new DpiScaleSet
        {
            Header = new DeviceInfoHeader { Type = SetDpiScale, Size = (uint)Marshal.SizeOf<DpiScaleSet>(), AdapterId = source.AdapterId, Id = source.Id },
            ScaleRel = target - recommended,
        };
        return DisplayConfigSetDeviceInfo(ref set) == 0;
    }

    /// <summary>The active display path whose source is <paramref name="deviceName"/>.</summary>
    private static (Luid AdapterId, uint Id)? Find(string deviceName)
    {
        if (QueryActive() is not { } config)
            return null;
        foreach (var path in config.Paths)
        {
            if (string.Equals(SourceName(path), deviceName, StringComparison.OrdinalIgnoreCase))
                return (path.SourceAdapterId, path.SourceId);
        }
        return null;
    }
}
