using System.Runtime.InteropServices;
using Altrove.Capture.Native;
using Vortice.Direct3D11;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace Altrove.Capture;

/// <summary>
/// One frame from <see cref="ScreenCapture.FrameArrived"/>. Its texture is Windows' own buffer: valid while the frame
/// is not disposed. The handler may <see cref="Keep"/> it (and dispose it later) instead of copying the picture; the
/// capture then renders into the pool's other buffers.
/// </summary>
public sealed class CapturedFrame : IDisposable
{
    private Direct3D11CaptureFrame? _frame;

    internal CapturedFrame(Direct3D11CaptureFrame frame, ID3D11Texture2D texture)
    {
        _frame = frame;
        Texture = texture;
        SystemTime = frame.SystemRelativeTime;
    }

    public ID3D11Texture2D Texture { get; }
    public TimeSpan SystemTime { get; }
    internal bool IsKept { get; private set; }

    /// <summary>The handler takes the frame: the capture does not dispose it after the event.</summary>
    public void Keep() => IsKept = true;

    public void Dispose()
    {
        var frame = _frame;
        _frame = null;
        if (frame is null)
            return;
        Texture.Dispose();
        frame.Dispose();
    }
}

/// <summary>
/// Captures one monitor with Windows.Graphics.Capture, mouse pointer included unless the receiver draws it itself.
/// Each frame is handed out
/// as a BGRA texture that is only valid during the callback.
/// </summary>
public sealed class ScreenCapture : IDisposable
{
    private readonly GraphicsDevice _device;
    private readonly GraphicsCaptureItem _item;
    private readonly Direct3D11CaptureFramePool _pool;
    private GraphicsCaptureSession _session;
    private TimeSpan? _minimumInterval;
    private bool _started;
    private volatile bool _includesCursor;
    private readonly object _lock = new();
    private SizeInt32 _size;
    private bool _disposed;

    public ScreenCapture(GraphicsDevice device, MonitorInfo monitor, bool includeCursor = true)
    {
        if (!GraphicsCaptureSession.IsSupported())
            throw new PlatformNotSupportedException("Questa versione di Windows non permette di catturare lo schermo.");
        _device = device;
        var itemPointer = Interop.CreateCaptureItemForMonitor(monitor.Handle);
        try
        {
            _item = GraphicsCaptureItem.FromAbi(itemPointer);
        }
        finally
        {
            Marshal.Release(itemPointer);
        }
        _item.Closed += OnItemClosed;
        _size = _item.Size;
        _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(device.WinRtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, PoolBuffers, _size);
        _pool.FrameArrived += OnFrameArrived;
        _session = CreateSession(includeCursor);
        _includesCursor = includeCursor;
    }

    private GraphicsCaptureSession CreateSession(bool includeCursor)
    {
        var session = _pool.CreateCaptureSession(_item);
        session.IsCursorCaptureEnabled = includeCursor;
        TryDisableBorder(session);
        if (_minimumInterval is { } interval)
            SetMinimumInterval(session, interval);
        return session;
    }

    /// <summary>
    /// Puts the pointer in the picture or takes it out. The capture starts again, so the next frame shows the change
    /// even on a still screen (otherwise a pointer drawn in the last frame would stay there).
    /// </summary>
    public void SetIncludeCursor(bool includeCursor)
    {
        // Asked at every move of the pointer (125 times a second), nearly always for what it already is: without the
        // lock, which is held while a frame is converted.
        if (_includesCursor == includeCursor)
            return;
        lock (_lock)
        {
            if (_disposed || _includesCursor == includeCursor)
                return;
            var old = _session;
            _session = CreateSession(includeCursor);
            if (_started)
                _session.StartCapture();
            _includesCursor = includeCursor;
            old.Dispose();
        }
    }

    // One buffer for the frame the pacer holds back (kept instead of copied), one in the callback, one for Windows to
    // render the next into.
    private const int PoolBuffers = 3;

    public int Width => _size.Width;
    public int Height => _size.Height;

    /// <summary>
    /// Raised on a capture thread with the new image. The frame is disposed after the event unless the handler called
    /// <see cref="CapturedFrame.Keep"/>.
    /// </summary>
    public event Action<CapturedFrame>? FrameArrived;

    /// <summary>
    /// Raised when Windows stops the capture by itself: the monitor went away, or the desktop layout changed and its
    /// handle is no longer valid (another receiver's virtual monitor came or went). No frames come any more.
    /// </summary>
    public event Action? Closed;

    private void OnItemClosed(GraphicsCaptureItem sender, object args)
    {
        lock (_lock)
        {
            if (_disposed)
                return;
        }
        Closed?.Invoke();
    }

    /// <summary>Raised when the monitor's resolution changes; frames keep coming at the new size.</summary>
    public event Action<int, int>? SizeChanged;

    /// <summary>Lowest time between two frames, from Windows 11 24H2; earlier versions deliver up to the refresh rate.</summary>
    public void SetMinimumInterval(TimeSpan interval)
    {
        _minimumInterval = interval;
        SetMinimumInterval(_session, interval);
    }

    private static void SetMinimumInterval(GraphicsCaptureSession session, TimeSpan interval)
    {
        try
        {
            session.MinUpdateInterval = interval;
        }
        catch (Exception ex) when (ex is NotImplementedException or InvalidCastException or COMException or EntryPointNotFoundException)
        {
        }
    }

    public void Start()
    {
        lock (_lock)
        {
            _started = true;
            _session.StartCapture();
        }
    }

    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        var frame = sender.TryGetNextFrame();
        if (frame is null)
            return;
        CapturedFrame? captured = null;
        try
        {
            lock (_lock)
            {
                if (_disposed)
                    return;
                var contentSize = frame.ContentSize;
                if (contentSize.Width != _size.Width || contentSize.Height != _size.Height)
                {
                    _size = contentSize;
                    sender.Recreate(_device.WinRtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, PoolBuffers, contentSize);
                    SizeChanged?.Invoke(contentSize.Width, contentSize.Height);
                    return; // this frame still has the old size
                }

                var surface = MarshalInterface<IDirect3DSurface>.FromManaged(frame.Surface);
                try
                {
                    captured = new CapturedFrame(frame, new ID3D11Texture2D(Interop.GetTextureFromSurface(surface)));
                }
                finally
                {
                    Marshal.Release(surface);
                }
                FrameArrived?.Invoke(captured);
            }
        }
        finally
        {
            if (captured is null)
                frame.Dispose();
            else if (!captured.IsKept)
                captured.Dispose();
        }
    }

    private static void TryDisableBorder(GraphicsCaptureSession session)
    {
        // Windows 11 draws a yellow frame around captured screens unless the app asks for borderless capture.
        try
        {
            var access = GraphicsCaptureAccess.RequestAccessAsync(GraphicsCaptureAccessKind.Borderless).AsTask().GetAwaiter().GetResult();
            if (access == Windows.Security.Authorization.AppCapabilityAccess.AppCapabilityAccessStatus.Allowed)
                session.IsBorderRequired = false;
        }
        catch (Exception ex) when (ex is NotImplementedException or InvalidCastException or COMException or EntryPointNotFoundException or TypeLoadException or UnauthorizedAccessException)
        {
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;
        }
        _item.Closed -= OnItemClosed;
        _pool.FrameArrived -= OnFrameArrived;
        _session.Dispose();
        _pool.Dispose();
    }
}
