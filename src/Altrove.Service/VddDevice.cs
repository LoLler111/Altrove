using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Altrove.Service;

/// <summary>
/// The virtual display driver's device (Root\MttVDD, installed by Altrove like devcon does): whether it is on, and turning
/// it on and off like Device Manager's «Disattiva dispositivo». Off, the driver is unloaded and its monitors do not
/// exist: Windows cannot put them back on the desktop by itself. Reading the state needs no rights; changing it needs
/// administrator's (the service runs as the system). Also compiled into Altrove.Capture, which only reads.
/// </summary>
internal static class VddDevice
{
    public const string HardwareId = @"Root\MttVDD";

    private static readonly Guid DisplayClass = new("4d36e968-e325-11ce-bfc1-08002be10318");

    public enum State
    {
        /// <summary>The driver is not installed.</summary>
        Missing,
        On,
        Off,
        /// <summary>Installed but not running for another reason (a problem code, or a restart pending).</summary>
        Other,
    }

    /// <summary>The device's state (the first one, if Windows somehow has more).</summary>
    public static State Query()
    {
        using var devices = Devices.Open();
        if (devices is null)
            return State.Missing;
        var first = devices.Matching().FirstOrDefault();
        return first.Size == 0 ? State.Missing : StateOf(first.DevInst, out _);
    }

    /// <summary>
    /// Turns every device of the driver on or off. Does nothing to one already so. Returns what each device is
    /// afterwards; throws <see cref="Win32Exception"/> if Windows refused (no rights, or the driver would not stop).
    /// </summary>
    public static IReadOnlyList<string> Set(bool on)
    {
        using var devices = Devices.Open() ?? throw new Win32Exception();
        var report = new List<string>();
        foreach (var device in devices.Matching().ToList())
        {
            var info = device;
            var before = StateOf(info.DevInst, out _);
            if (before == (on ? State.On : State.Off))
            {
                report.Add($"già {(on ? "acceso" : "spento")}");
                continue;
            }
            var change = new PropChangeParams
            {
                Header = new ClassInstallHeader { Size = Marshal.SizeOf<ClassInstallHeader>(), InstallFunction = DifPropertyChange },
                StateChange = on ? DicsEnable : DicsDisable,
                Scope = DicsFlagGlobal,
                HwProfile = 0,
            };
            if (!SetupDiSetClassInstallParamsW(devices.Handle, ref info, ref change, Marshal.SizeOf<PropChangeParams>()))
                throw new Win32Exception();
            if (!SetupDiCallClassInstaller(DifPropertyChange, devices.Handle, ref info))
                throw new Win32Exception();
            var after = StateOf(info.DevInst, out var problem);
            report.Add($"{Describe(before)} → {Describe(after)}{(after == State.Other ? $" (problema {problem})" : "")}");
        }
        if (report.Count == 0)
            throw new InvalidOperationException("Il driver dello schermo virtuale non è installato.");
        return report;
    }

    public static string Describe(State state) => state switch
    {
        State.Missing => "non installato",
        State.On => "acceso",
        State.Off => "spento",
        _ => "in un altro stato",
    };

    private static State StateOf(uint devInst, out uint problem)
    {
        if (CM_Get_DevNode_Status(out var status, out problem, devInst, 0) != 0)
            return State.Other;
        if (problem == CmProbDisabled)
            return State.Off;
        if ((status & DnHasProblem) == 0 && (status & DnStarted) != 0)
            return State.On;
        return State.Other;
    }

    /// <summary>The devices of the display class, present ones only (a disabled device is present).</summary>
    private sealed class Devices : IDisposable
    {
        public IntPtr Handle { get; }

        private Devices(IntPtr handle) => Handle = handle;

        public static Devices? Open()
        {
            var classGuid = DisplayClass;
            var list = SetupDiGetClassDevsW(ref classGuid, null, IntPtr.Zero, DigcfPresent);
            return list == InvalidHandle ? null : new Devices(list);
        }

        public IEnumerable<SpDevinfoData> Matching()
        {
            for (uint i = 0; ; i++)
            {
                var info = new SpDevinfoData { Size = Marshal.SizeOf<SpDevinfoData>() };
                if (!SetupDiEnumDeviceInfo(Handle, i, ref info))
                    yield break;
                if (HasHardwareId(info))
                    yield return info;
            }
        }

        private bool HasHardwareId(SpDevinfoData info)
        {
            var buffer = new byte[2048];
            if (!SetupDiGetDeviceRegistryPropertyW(Handle, ref info, SpdrpHardwareId, out _, buffer, buffer.Length, out var size))
                return false;
            var ids = System.Text.Encoding.Unicode.GetString(buffer, 0, Math.Max(0, Math.Min(size, buffer.Length)))
                .Split('\0', StringSplitOptions.RemoveEmptyEntries);
            return ids.Any(id => id.Equals(HardwareId, StringComparison.OrdinalIgnoreCase));
        }

        public void Dispose() => SetupDiDestroyDeviceInfoList(Handle);
    }

    // ---- SetupAPI and the configuration manager ----

    private static readonly IntPtr InvalidHandle = new(-1);
    private const uint DigcfPresent = 0x2;
    private const uint SpdrpHardwareId = 1;
    private const uint DifPropertyChange = 0x12;
    private const uint DicsEnable = 1;
    private const uint DicsDisable = 2;
    private const uint DicsFlagGlobal = 1;
    private const uint DnStarted = 0x8;
    private const uint DnHasProblem = 0x400;
    private const uint CmProbDisabled = 22;

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDevinfoData
    {
        public int Size;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ClassInstallHeader
    {
        public int Size;
        public uint InstallFunction;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropChangeParams
    {
        public ClassInstallHeader Header;
        public uint StateChange;
        public uint Scope;
        public uint HwProfile;
    }

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr SetupDiGetClassDevsW(ref Guid classGuid, string? enumerator, IntPtr parent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInfo(IntPtr list, uint index, ref SpDevinfoData info);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiGetDeviceRegistryPropertyW(IntPtr list, ref SpDevinfoData info, uint property, out uint type, byte[] buffer, int size, out int required);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiSetClassInstallParamsW(IntPtr list, ref SpDevinfoData info, ref PropChangeParams parameters, int size);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiCallClassInstaller(uint function, IntPtr list, ref SpDevinfoData info);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr list);

    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Get_DevNode_Status(out uint status, out uint problem, uint devInst, uint flags);
}
