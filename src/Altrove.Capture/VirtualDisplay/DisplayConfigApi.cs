using System.Runtime.InteropServices;

namespace Altrove.Capture.VirtualDisplay;

/// <summary>
/// Windows' display configuration API (QueryDisplayConfig, SetDisplayConfig, DisplayConfigGet/SetDeviceInfo): the one
/// the Settings app uses. Unlike the classic display-settings API it sees each path from a source (a desktop area,
/// \\.\DISPLAYn) to a target (a monitor), so it also sees a monitor that duplicates another one.
/// </summary>
internal static class DisplayConfigApi
{
    public const uint OnlyActivePaths = 2; // QDC_ONLY_ACTIVE_PATHS
    public const uint PathActive = 1;      // DISPLAYCONFIG_PATH_ACTIVE
    public const uint ModeIndexInvalid = 0xFFFFFFFF;
    public const int ErrorInsufficientBuffer = 122;
    public const int GetSourceName = 1;    // DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME
    public const int GetTargetName = 2;    // DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME
    public const int GetDpiScale = -3;     // undocumented, used by the Settings app
    public const int SetDpiScale = -4;

    // SetDisplayConfig flags.
    public const uint SdcUseSuppliedDisplayConfig = 0x20, SdcApply = 0x80, SdcSaveToDatabase = 0x200, SdcAllowChanges = 0x400;

    /// <summary>The active paths and the modes they refer to; null if Windows would not say.</summary>
    public static (PathInfo[] Paths, ModeInfo[] Modes)? QueryActive()
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (GetDisplayConfigBufferSizes(OnlyActivePaths, out var pathCount, out var modeCount) != 0)
                return null;
            var paths = new PathInfo[pathCount];
            var modes = new ModeInfo[modeCount];
            var result = QueryDisplayConfig(OnlyActivePaths, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero);
            if (result == ErrorInsufficientBuffer)
                continue; // the layout changed between the two calls
            if (result != 0)
                return null;
            return (paths[..(int)pathCount], modes[..(int)modeCount]);
        }
        return null;
    }

    /// <summary>The GDI name of a path's source, e.g. \\.\DISPLAY1; null if Windows would not say.</summary>
    public static string? SourceName(in PathInfo path)
    {
        var name = new SourceDeviceName
        {
            Header = new DeviceInfoHeader { Type = GetSourceName, Size = (uint)Marshal.SizeOf<SourceDeviceName>(), AdapterId = path.SourceAdapterId, Id = path.SourceId },
        };
        return DisplayConfigGetDeviceInfo(ref name) == 0 ? name.ViewGdiDeviceName : null;
    }

    /// <summary>The device path of a path's monitor, e.g. \\?\DISPLAY#MTT1337#…; null if Windows would not say.</summary>
    public static string? TargetDevicePath(in PathInfo path)
    {
        var name = new TargetDeviceName
        {
            Header = new DeviceInfoHeader { Type = GetTargetName, Size = (uint)Marshal.SizeOf<TargetDeviceName>(), AdapterId = path.TargetAdapterId, Id = path.TargetId },
        };
        return DisplayConfigGetDeviceInfo(ref name) == 0 ? name.MonitorDevicePath : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    // DISPLAYCONFIG_PATH_INFO, 72 bytes: source (20), target (48), flags.
    [StructLayout(LayoutKind.Sequential)]
    public struct PathInfo
    {
        public Luid SourceAdapterId;
        public uint SourceId;
        public uint SourceModeInfoIdx;
        public uint SourceStatusFlags;
        public Luid TargetAdapterId;
        public uint TargetId;
        public uint TargetModeInfoIdx;
        public int OutputTechnology;
        public int Rotation;
        public int Scaling;
        public uint RefreshNumerator;
        public uint RefreshDenominator;
        public int ScanLineOrdering;
        public int TargetAvailable;
        public uint TargetStatusFlags;
        public uint Flags;
    }

    // DISPLAYCONFIG_MODE_INFO, 64 bytes; passed back to Windows untouched, so only its size matters here.
    [StructLayout(LayoutKind.Sequential, Size = 64)]
    public struct ModeInfo
    {
        public int InfoType;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DeviceInfoHeader
    {
        public int Type;
        public uint Size;
        public Luid AdapterId;
        public uint Id;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct SourceDeviceName
    {
        public DeviceInfoHeader Header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string ViewGdiDeviceName;
    }

    // DISPLAYCONFIG_TARGET_DEVICE_NAME, 420 bytes.
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct TargetDeviceName
    {
        public DeviceInfoHeader Header;
        public uint Flags;
        public int OutputTechnology;
        public ushort EdidManufactureId;
        public ushort EdidProductCodeId;
        public uint ConnectorInstance;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string MonitorFriendlyDeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string MonitorDevicePath;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DpiScaleGet
    {
        public DeviceInfoHeader Header;
        public int MinScaleRel;
        public int CurScaleRel;
        public int MaxScaleRel;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DpiScaleSet
    {
        public DeviceInfoHeader Header;
        public int ScaleRel;
    }

    [DllImport("user32.dll")]
    public static extern int GetDisplayConfigBufferSizes(uint flags, out uint pathCount, out uint modeCount);

    [DllImport("user32.dll")]
    public static extern int QueryDisplayConfig(uint flags, ref uint pathCount, [Out] PathInfo[] paths,
        ref uint modeCount, [Out] ModeInfo[] modes, IntPtr currentTopology);

    [DllImport("user32.dll")]
    public static extern int SetDisplayConfig(uint pathCount, [In] PathInfo[] paths, uint modeCount, [In] ModeInfo[] modes, uint flags);

    [DllImport("user32.dll")]
    public static extern int DisplayConfigGetDeviceInfo(ref SourceDeviceName request);

    [DllImport("user32.dll")]
    public static extern int DisplayConfigGetDeviceInfo(ref TargetDeviceName request);

    [DllImport("user32.dll")]
    public static extern int DisplayConfigGetDeviceInfo(ref DpiScaleGet request);

    [DllImport("user32.dll")]
    public static extern int DisplayConfigSetDeviceInfo(ref DpiScaleSet request);
}
