using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Altrove.Core.Input;
using Altrove.Core.Protocol;

namespace Altrove.Capture.Input;

/// <summary>
/// Follows the PC's mouse pointer for a receiver that draws it itself (<see cref="Features.Cursor"/>): where it is on
/// one monitor and what it looks like. The shape is the very cursor Windows is showing, drawn by Windows itself
/// (<c>DrawIconEx</c>) at the size it has on that monitor, once on black and once on white, so colour, transparency,
/// inverted pixels (the text cursor), custom and enlarged pointers come out exactly as on the PC
/// (<see cref="CursorPixels.FromBlackAndWhite"/>). Animated cursors (the busy wheel) bring all their frames.
/// Every tracker of the process is served by one thread, which reads the pointer once per round for all of them:
/// about 250 times a second while it moves, 60 once it has been still for a second. <see cref="Changed"/> is raised
/// only when something changed.
/// </summary>
public sealed class CursorTracker : IDisposable
{
    private const int MaxFrames = 64;
    private const int MaxSize = 256;
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(4);
    private static readonly TimeSpan IdlePollInterval = TimeSpan.FromMilliseconds(16);
    private static readonly TimeSpan IdleAfter = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MinSendInterval = TimeSpan.FromMilliseconds(8);
    private static readonly TimeSpan MonitorRefresh = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan ShapeRefresh = TimeSpan.FromSeconds(1);

    private readonly object _lock = new();
    private readonly Dictionary<(IntPtr Handle, int Size), int> _shapeOfHandle = [];
    private readonly Dictionary<(IntPtr Cursor, IntPtr Monitor), int> _sizeOfHandle = [];
    // Shared by every tracker of the process: the same pixels always get the same id, so a connection that already
    // has a shape (SenderSession.HasCursorShape) is right even when the stream starts again with a new tracker.
    private static readonly object ShapesLock = new();
    private static readonly Dictionary<string, int> ShapeOfPixels = [];
    private static readonly Dictionary<int, CursorShape> Shapes = [];
    private static readonly HashSet<int> Inverting = [];
    private static int _nextId = 1;
    // The one polling thread, shared by every started tracker; it ends when the last one is disposed.
    private static readonly object PollerLock = new();
    private static readonly object TickLock = new();
    private static readonly List<CursorTracker> Active = [];
    private static Thread? _poller;
    private bool _disposed;
    private DateTime _lastSend = DateTime.MinValue;
    private DateTime _lastMonitor = DateTime.UtcNow;
    private DateTime _lastShape = DateTime.UtcNow;
    private (CursorMessage Message, bool InImage)? _pending;
    private string _deviceName;
    private (int Left, int Top, int Width, int Height, IntPtr Handle) _monitor;
    private CursorMessage? _last;
    private bool _forceSend;

    public CursorTracker(MonitorInfo monitor)
    {
        _deviceName = monitor.DeviceName;
        _monitor = (monitor.Left, monitor.Top, monitor.Width, monitor.Height, monitor.Handle);
    }

    /// <summary>
    /// The pointer moved, changed shape or appeared/disappeared, on the tracker's thread. The shape it names is
    /// in <see cref="Shape"/>. With <c>InImage</c> the pointer inverts the screen (the text cursor): the receiver cannot
    /// do that over its video, so the pointer goes in the picture and the message says it is hidden
    /// (<see cref="CursorRoute"/>).
    /// </summary>
    public event Action<CursorMessage, bool>? Changed;

    /// <summary>Failures reading the cursor (e.g. on the secure desktop), for the log.</summary>
    public event Action<string>? Failed;

    public void Start()
    {
        lock (PollerLock)
        {
            if (_disposed || Active.Contains(this))
                return;
            Active.Add(this);
            if (_poller is null)
            {
                _poller = new Thread(RunShared) { IsBackground = true, Name = "Altrove cursor", Priority = ThreadPriority.AboveNormal };
                _poller.Start();
            }
        }
    }

    /// <summary>Follows another monitor from now on (Estendi's virtual monitor came back with a new size).</summary>
    public void SetMonitor(MonitorInfo monitor)
    {
        lock (_lock)
        {
            _deviceName = monitor.DeviceName;
            _monitor = (monitor.Left, monitor.Top, monitor.Width, monitor.Height, monitor.Handle);
            _forceSend = true;
        }
    }

    /// <summary>The next poll sends the pointer even if nothing changed (a new connection, a new stream).</summary>
    public void Refresh()
    {
        lock (_lock)
            _forceSend = true;
    }

    /// <summary>A shape this tracker has named in a <see cref="CursorMessage"/>.</summary>
    public CursorShape? Shape(int id)
    {
        lock (ShapesLock)
            return Shapes.GetValueOrDefault(id);
    }

    private static void RunShared()
    {
        timeBeginPeriod(1);
        try
        {
            var me = Thread.CurrentThread;
            var lastChange = DateTime.UtcNow;
            var previous = default(CursorInfo);
            while (true)
            {
                CursorTracker[] trackers;
                lock (PollerLock)
                {
                    if (_poller != me)
                        return;
                    trackers = [.. Active];
                }
                var now = DateTime.UtcNow;
                var info = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };
                var read = GetCursorInfo(ref info);
                if (read && (info.Cursor != previous.Cursor || info.Flags != previous.Flags
                    || info.Position.X != previous.Position.X || info.Position.Y != previous.Position.Y))
                {
                    lastChange = now;
                    previous = info;
                }
                lock (TickLock)
                {
                    foreach (var tracker in trackers)
                        tracker.Tick(read ? info : null, now);
                }
                // A pointer standing still needs no 250 looks a second; the first move brings the pace back.
                var pace = now - lastChange < IdleAfter ? PollInterval : IdlePollInterval;
                lock (PollerLock)
                {
                    if (_poller != me)
                        return;
                    Monitor.Wait(PollerLock, pace);
                }
            }
        }
        finally
        {
            timeEndPeriod(1);
        }
    }

    /// <summary>One round for this tracker, on the shared thread, with the pointer as read for everyone.</summary>
    private void Tick(CursorInfo? info, DateTime now)
    {
        try
        {
            if (now - _lastMonitor >= MonitorRefresh)
            {
                _lastMonitor = now;
                RefreshMonitor();
            }
            var forget = now - _lastShape >= ShapeRefresh;
            if (forget)
                _lastShape = now; // redraw now and then: the pointer size can change in Settings with the same handle
            if (info is { } read && Poll(read, forget) is { } message)
                _pending = message;
        }
        catch (Exception ex)
        {
            Failed?.Invoke(ex.Message);
        }
        if (_pending is not null && now - _lastSend >= MinSendInterval)
        {
            _lastSend = now;
            var (message, inImage) = _pending.Value;
            _pending = null;
            Changed?.Invoke(message, inImage);
        }
    }

    private (CursorMessage, bool)? Poll(CursorInfo info, bool redraw)
    {
        (int Left, int Top, int Width, int Height, IntPtr Handle) monitor;
        bool force;
        lock (_lock)
        {
            monitor = _monitor;
            force = _forceSend;
            _forceSend = false;
        }
        // Suppressed: Windows hides the pointer while a finger or a pen is on the screen.
        var visible = (info.Flags & CursorShowing) != 0 && (info.Flags & CursorSuppressed) == 0 && info.Cursor != IntPtr.Zero;
        var shape = _last?.Shape ?? 0;
        if (visible)
        {
            // GetIconInfo copies the cursor's bitmaps: once per cursor and monitor, not 250 times a second (with two
            // receivers that was 500 calls a second on Windows' window manager lock while windows were being dragged).
            if (redraw)
                _sizeOfHandle.Clear();
            if (!_sizeOfHandle.TryGetValue((info.Cursor, monitor.Handle), out var size))
                _sizeOfHandle[(info.Cursor, monitor.Handle)] = size = DrawnSizeOn(info.Cursor, monitor.Handle);
            if (redraw)
                _shapeOfHandle.Remove((info.Cursor, size));
            if (!_shapeOfHandle.TryGetValue((info.Cursor, size), out shape))
            {
                var drawn = Draw(info.Cursor, size);
                if (drawn is null)
                    return null;
                shape = Remember(drawn);
                _shapeOfHandle[(info.Cursor, size)] = shape;
            }
        }
        var (x, y, _) = CursorPixels.OnScreen(info.Position.X, info.Position.Y, monitor.Left, monitor.Top, monitor.Width, monitor.Height);
        var message = new CursorMessage(shape, x, y, visible && shape != 0);
        if (!force && message == _last)
            return null;
        _last = message;
        if (!message.Visible && shape == 0)
            return null;
        bool inverting;
        lock (ShapesLock)
            inverting = Inverting.Contains(shape);
        return CursorRoute.For(message, inverting);
    }

    /// <summary>The same pixels get the same id, so a cursor seen again with a new handle is not sent twice.</summary>
    private static int Remember(CursorShape drawn)
    {
        var key = Convert.ToHexString(SHA1.HashData(drawn.Rgba)) + $"/{drawn.Width}x{drawn.Height}@{drawn.HotX},{drawn.HotY}x{drawn.Frames}";
        lock (ShapesLock)
        {
            if (ShapeOfPixels.TryGetValue(key, out var id))
                return id;
            id = _nextId++;
            ShapeOfPixels[key] = id;
            Shapes[id] = drawn with { Id = id };
            if (drawn.HasInvert)
                Inverting.Add(id);
            return id;
        }
    }

    private void RefreshMonitor()
    {
        string device;
        lock (_lock)
            device = _deviceName;
        var found = FindMonitor(device);
        if (found is null)
            return;
        lock (_lock)
        {
            var next = found.Value;
            if (next != _monitor)
                _forceSend = true;
            _monitor = next;
        }
    }

    /// <summary>Where a monitor is now, by device name (a handle can change when the screens are rearranged).</summary>
    private static (int Left, int Top, int Width, int Height, IntPtr Handle)? FindMonitor(string device)
    {
        (int, int, int, int, IntPtr)? found = null;
        Native.Interop.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (handle, _, _, _) =>
        {
            var info = new Native.Interop.MonitorInfoEx { Size = Marshal.SizeOf<Native.Interop.MonitorInfoEx>() };
            if (Native.Interop.GetMonitorInfo(handle, ref info) && string.Equals(info.Device, device, StringComparison.OrdinalIgnoreCase))
            {
                var r = info.Monitor;
                found = (r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top, handle);
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    // ---- Drawing the cursor ----

    /// <summary>The cursor's own size and how big Windows draws it on that monitor (scaled to its DPI).</summary>
    private static int DrawnSizeOn(IntPtr cursor, IntPtr monitor)
    {
        var (width, _, _, _, _) = Measure(cursor);
        var systemDpi = (int)GetDpiForSystem();
        var monitorDpi = GetDpiForMonitor(monitor, 0, out var dpiX, out _) == 0 ? (int)dpiX : systemDpi;
        return Math.Clamp(CursorPixels.DrawnSize(width, monitorDpi, systemDpi), 1, MaxSize);
    }

    /// <summary>Width, height and hotspot of a cursor's bitmap, as it was loaded, and whether it is a colour cursor.</summary>
    private static (int Width, int Height, int HotX, int HotY, bool Color) Measure(IntPtr cursor)
    {
        if (!GetIconInfo(cursor, out var icon))
            return (32, 32, 0, 0, false);
        try
        {
            var bitmap = default(BitmapHeader);
            if (icon.Color != IntPtr.Zero && GetObject(icon.Color, Marshal.SizeOf<BitmapHeader>(), ref bitmap) != 0)
                return (bitmap.Width, bitmap.Height, icon.HotX, icon.HotY, true);
            // Black and white cursors keep the AND and XOR masks one above the other in one bitmap.
            if (icon.Mask != IntPtr.Zero && GetObject(icon.Mask, Marshal.SizeOf<BitmapHeader>(), ref bitmap) != 0)
                return (bitmap.Width, bitmap.Height / 2, icon.HotX, icon.HotY, false);
            return (32, 32, icon.HotX, icon.HotY, icon.Color != IntPtr.Zero);
        }
        finally
        {
            if (icon.Color != IntPtr.Zero)
                DeleteObject(icon.Color);
            if (icon.Mask != IntPtr.Zero)
                DeleteObject(icon.Mask);
        }
    }

    /// <summary>
    /// The cursor as Windows draws it, <paramref name="size"/> pixels wide, every frame of an animated one;
    /// null if Windows would not draw it. Only Windows' own black and white cursors (the text cursor) keep their inverting
    /// pixels (and go in the picture, <see cref="CursorRoute"/>): Windows' capture draws those right, but leaves out colour
    /// cursors with inverting pixels, like the text cursor the Remote Desktop client makes for a Hyper-V enhanced session
    /// (it vanished over text fields), and black and white ones loaded by an application, like the split cursor (a bar
    /// with arrows) of the panes of Office, Visual Studio or Chrome. Those are drawn by the receiver, black with a white
    /// outline (<see cref="CursorPixels.OutlineInverted"/>).
    /// </summary>
    public static CursorShape? Draw(IntPtr cursor, int size)
    {
        var (width, height, hotX, hotY, color) = Measure(cursor);
        if (width <= 0 || height <= 0)
            return null;
        var drawnWidth = Math.Clamp(size, 1, MaxSize);
        var drawnHeight = Math.Clamp((int)Math.Round(height * (double)drawnWidth / width), 1, MaxSize);
        var drawnHotX = Math.Clamp((int)Math.Round(hotX * (double)drawnWidth / width), 0, drawnWidth - 1);
        var drawnHotY = Math.Clamp((int)Math.Round(hotY * (double)drawnHeight / height), 0, drawnHeight - 1);

        var frames = 1;
        var frameMs = 0;
        if (TryGetFrameInfo(cursor, out var rate, out var steps) && steps > 1)
        {
            frames = (int)Math.Min(steps, MaxFrames);
            frameMs = (int)Math.Clamp(rate * 1000 / 60, 16, 5000); // jiffies, 1/60 s
        }

        var frameBytes = drawnWidth * drawnHeight * 4;
        var rgba = new byte[frameBytes * frames];
        for (var frame = 0; frame < frames; frame++)
        {
            var onBlack = Render(cursor, drawnWidth, drawnHeight, frame, 0x00);
            var onWhite = Render(cursor, drawnWidth, drawnHeight, frame, 0xFF);
            if (onBlack is null || onWhite is null)
                return null;
            CursorPixels.FromBlackAndWhite(onBlack, onWhite).CopyTo(rgba, frame * frameBytes);
        }
        var shape = new CursorShape(0, drawnWidth, drawnHeight, drawnHotX, drawnHotY, frames, frameMs, rgba);
        return shape.HasInvert && (color || !IsSystemCursor(cursor))
            ? shape with { Rgba = CursorPixels.OutlineInverted(rgba, drawnWidth, drawnHeight) }
            : shape;
    }

    private static readonly Lazy<HashSet<IntPtr>> SystemCursors = new(() =>
    {
        var handles = new HashSet<IntPtr>();
        foreach (var id in SystemCursorIds)
        {
            var handle = LoadCursor(IntPtr.Zero, id);
            if (handle != IntPtr.Zero)
                handles.Add(handle);
        }
        return handles;
    });

    /// <summary>
    /// One of Windows' own cursors (shared handles, the same for every process, also with another pointer scheme),
    /// not one an application loaded or made.
    /// </summary>
    private static bool IsSystemCursor(IntPtr cursor) => SystemCursors.Value.Contains(cursor);

    private static bool TryGetFrameInfo(IntPtr cursor, out uint rate, out uint steps)
    {
        rate = steps = 0;
        try
        {
            return GetCursorFrameInfo(cursor, 0, 0, out rate, out steps) != IntPtr.Zero;
        }
        catch (EntryPointNotFoundException)
        {
            return false; // undocumented: without it an animated cursor is drawn with its first frame
        }
    }

    /// <summary>One frame of the cursor drawn by Windows on a plain background, B, G, R, X per pixel, top row first.</summary>
    private static unsafe byte[]? Render(IntPtr cursor, int width, int height, int frame, byte background)
    {
        var dc = CreateCompatibleDC(IntPtr.Zero);
        if (dc == IntPtr.Zero)
            return null;
        try
        {
            var header = new BitmapInfoHeader
            {
                Size = Marshal.SizeOf<BitmapInfoHeader>(),
                Width = width,
                Height = -height, // top-down
                Planes = 1,
                BitCount = 32,
            };
            var dib = CreateDIBSection(dc, ref header, 0, out var bits, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero)
                return null;
            try
            {
                var old = SelectObject(dc, dib);
                var pixels = new Span<byte>((void*)bits, width * height * 4);
                pixels.Fill(background);
                var drawn = DrawIconEx(dc, 0, 0, cursor, width, height, (uint)frame, IntPtr.Zero, DiNormal);
                GdiFlush();
                SelectObject(dc, old);
                return drawn ? pixels.ToArray() : null;
            }
            finally
            {
                DeleteObject(dib);
            }
        }
        finally
        {
            DeleteDC(dc);
        }
    }

    private static readonly object TextCursorsLock = new();
    private static readonly Dictionary<IntPtr, bool> TextCursors = [];

    /// <summary>
    /// Whether the pointer is the text cursor now, and where its hotspot is (hidden or suppressed by a touch counts too:
    /// Windows keeps the shape). The text cursor is Windows' own or any cursor with pixels that invert the screen, like
    /// the one the Remote Desktop client makes for the text cursor of a Hyper-V virtual machine. Null if it cannot be read.
    /// </summary>
    public static (bool Text, int X, int Y)? TextCursorNow()
    {
        var info = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };
        if (!GetCursorInfo(ref info))
            return null;
        if (info.Cursor == IntPtr.Zero)
            return (false, info.Position.X, info.Position.Y);
        bool text;
        lock (TextCursorsLock)
        {
            if (!TextCursors.TryGetValue(info.Cursor, out text))
            {
                text = info.Cursor == LoadCursor(IntPtr.Zero, IdcIBeam) || Inverts(info.Cursor);
                if (TextCursors.Count > 256)
                    TextCursors.Clear(); // handles of cursors that were destroyed
                TextCursors[info.Cursor] = text;
            }
        }
        return (text, info.Position.X, info.Position.Y);
    }

    /// <summary>Some pixel of the cursor, drawn at its own size, inverts the screen.</summary>
    private static bool Inverts(IntPtr cursor)
    {
        var (width, height, _, _, _) = Measure(cursor);
        width = Math.Clamp(width, 1, MaxSize);
        height = Math.Clamp(height, 1, MaxSize);
        var onBlack = Render(cursor, width, height, 0, 0x00);
        var onWhite = Render(cursor, width, height, 0, 0xFF);
        if (onBlack is null || onWhite is null)
            return false;
        var rgba = CursorPixels.FromBlackAndWhite(onBlack, onWhite);
        for (var i = 0; i < rgba.Length; i += 4)
            if (CursorShape.IsInvert(rgba.AsSpan(i, 4)))
                return true;
        return false;
    }

    /// <summary>The cursor Windows is showing now, drawn at the size it has on <paramref name="monitor"/> (for <c>altrove-cli cursor</c>).</summary>
    public static (CursorShape? Shape, int X, int Y, bool Visible) Current(MonitorInfo monitor)
    {
        var info = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };
        if (!GetCursorInfo(ref info) || info.Cursor == IntPtr.Zero)
            return (null, 0, 0, false);
        var shape = Draw(info.Cursor, DrawnSizeOn(info.Cursor, monitor.Handle));
        return (shape, info.Position.X, info.Position.Y, (info.Flags & CursorShowing) != 0);
    }

    public void Dispose()
    {
        lock (PollerLock)
        {
            if (_disposed)
                return;
            _disposed = true;
            Active.Remove(this);
            if (Active.Count == 0)
                _poller = null; // the thread sees it and ends
            Monitor.PulseAll(PollerLock);
        }
        // A round already under way may still be raising Changed for this tracker: let it finish, as the old
        // per-tracker thread was joined (bounded, in case a handler waits on whoever is disposing).
        if (Monitor.TryEnter(TickLock, TimeSpan.FromSeconds(1)))
            Monitor.Exit(TickLock);
    }

    // ---- Win32 ----

    private const int CursorShowing = 0x1;
    private const int CursorSuppressed = 0x2;
    private const uint DiNormal = 0x3;
    private const int IdcIBeam = 32513;
    // IDC_ARROW, IBEAM, WAIT, CROSS, UPARROW, SIZENWSE, SIZENESW, SIZEWE, SIZENS, SIZEALL, NO, HAND, APPSTARTING, HELP, PIN, PERSON.
    private static readonly int[] SystemCursorIds =
        [32512, 32513, 32514, 32515, 32516, 32642, 32643, 32644, 32645, 32646, 32648, 32649, 32650, 32651, 32671, 32672];

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X, Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorInfo
    {
        public int Size;
        public int Flags;
        public IntPtr Cursor;
        public Point Position;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo
    {
        public bool IsIcon;
        public int HotX;
        public int HotY;
        public IntPtr Mask;
        public IntPtr Color;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapHeader
    {
        public int Type;
        public int Width;
        public int Height;
        public int WidthBytes;
        public ushort Planes;
        public ushort BitsPixel;
        public IntPtr Bits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public int Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public uint ClrUsed;
        public uint ClrImportant;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetCursorInfo(ref CursorInfo info);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursor(IntPtr instance, int name);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetIconInfo(IntPtr icon, out IconInfo info);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DrawIconEx(IntPtr dc, int x, int y, IntPtr icon, int width, int height, uint step, IntPtr brush, uint flags);

    /// <summary>Undocumented, used by screen recorders for animated cursors: the frame count and the rate in 1/60 s.</summary>
    [DllImport("user32.dll", EntryPoint = "GetCursorFrameInfo")]
    private static extern IntPtr GetCursorFrameInfo(IntPtr cursor, uint reserved, uint step, out uint rate, out uint steps);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint dpiX, out uint dpiY);

    [DllImport("gdi32.dll")]
    private static extern int GetObject(IntPtr handle, int size, ref BitmapHeader bitmap);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr handle);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfoHeader header, uint usage, out IntPtr bits, IntPtr section, uint offset);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr dc, IntPtr handle);

    [DllImport("gdi32.dll")]
    private static extern bool GdiFlush();

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint period);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint period);
}
