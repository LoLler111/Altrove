using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Altrove.Core.Streaming;
using Altrove.Core.Video;
using Vortice.Direct3D11;

namespace Altrove.Capture;

/// <summary>What broke while streaming and what took its place, for the log and the status line.</summary>
public sealed record VideoRecovery(string Before, string After, Exception Error);

/// <summary>A monitor, captured, scaled to the stream size and encoded to H.264.</summary>
/// <remarks>
/// When the encoder or the GPU conversion fails while streaming, the pipeline is rebuilt without the part that
/// broke (the next hardware encoder, then software; the CPU conversion), and the stream goes on: Intel Quick
/// Sync fails on the first frame on some laptops (E_UNEXPECTED) where the AMD and software paths work.
/// An encoder that takes frames but stops producing output for about two seconds counts as broken too.
/// <see cref="Failed"/> is raised only once nothing is left to try.
/// </remarks>
public sealed class ScreenVideoSource : IEncodedVideoSource
{
    // Parts that broke, for the rest of the run: every new source skips them too.
    private static readonly ConcurrentDictionary<string, byte> BrokenEncoders = new();
    private static readonly ConcurrentDictionary<string, byte> BrokenGpuConverters = new();
    private const int MaxRecoveries = 3;

    // Looked up again by its name before each capture: Windows gives screens new handles when the desktop changes.
    private MonitorInfo _monitor;
    private readonly bool _preferSoftware;
    private volatile bool _includeCursor;
    private readonly object _lock = new();
    private EncoderSettings? _settings;
    private GraphicsDevice? _device;
    private ScreenCapture? _capture;
    private INv12Converter? _converter;
    private H264Encoder? _encoder;
    private FrameScheduler? _scheduler;
    private Timer? _wakeTimer;
    // Copy of the newest captured frame the pacer held back (the capture texture is only valid in the callback).
    private ID3D11Texture2D? _held;
    private bool _heldValid;
    private volatile bool _disposed;
    private int _recovering;
    private int _recoveries;

    /// <param name="includeCursor">False when the receiver draws the pointer itself (<c>CursorTracker</c>): it is left out of the picture.</param>
    public ScreenVideoSource(MonitorInfo monitor, bool preferSoftware = false, bool includeCursor = true)
    {
        _monitor = monitor;
        _preferSoftware = preferSoftware;
        _includeCursor = includeCursor;
    }

    /// <summary>
    /// The pointer in the picture or not, while streaming: a receiver that draws it itself still gets in the picture the
    /// pointers it cannot draw (those that invert the screen).
    /// </summary>
    public void SetCursorInImage(bool include)
    {
        _includeCursor = include;
        try
        {
            _capture?.SetIncludeCursor(include);
        }
        catch (Exception ex) when (ex is COMException or ObjectDisposedException or InvalidOperationException)
        {
            // the capture is being rebuilt: it picks the flag up from _includeCursor
        }
    }

    public (int Width, int Height) SourceSize => _capture is { } c ? (c.Width, c.Height) : (_monitor.Width, _monitor.Height);

    public string EncoderName => _encoder is null ? ""
        : $"{_encoder.Name}{(_encoder.RateControl.Length > 0 ? " " + _encoder.RateControl : "")}{(_encoder.LatencyNote.Length > 0 ? ", " + _encoder.LatencyNote : "")}, conversione {_converter?.Name}, {_device?.AdapterName}";

    public event Action<EncodedFrame>? FrameEncoded;
    public event Action<Exception>? Failed;

    /// <summary>Raised on a background thread after a broken part was replaced and the stream went on.</summary>
    public event Action<VideoRecovery>? Recovered;

    public Task StartAsync(EncoderSettings settings, CancellationToken token)
    {
        // Device and capture setup block for a moment (driver calls): keep them off the UI thread.
        return Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            lock (_lock)
            {
                if (_disposed)
                    throw new ObjectDisposedException(nameof(ScreenVideoSource));
                _settings = settings;
                Build(settings);
            }
        }, token);
    }

    /// <summary>Device, conversion, encoder and capture, leaving out what already broke. Caller holds <see cref="_lock"/>.</summary>
    private void Build(EncoderSettings settings)
    {
        try
        {
            _monitor = Resolve(_monitor);
            var device = GraphicsDevice.CreateFor(_monitor);
            _device = device;
            var converter = Nv12Converters.Create(device, settings.Width, settings.Height, allowGpu: !BrokenGpuConverters.ContainsKey(device.AdapterName));
            _converter = converter;
            var encoder = H264Encoder.Create(device, settings, converter.ProducesTextures, _preferSoftware, BrokenEncoders.Keys.ToHashSet());
            _encoder = encoder;
            encoder.FrameEncoded += frame => FrameEncoded?.Invoke(frame);
            encoder.Failed += error => OnFailure(error, encoder, null);
            encoder.Start();

            // Windows delivers frames on the monitor's vsync (90, 120, 144 Hz…): it is asked for more than the
            // target and the pacer keeps the right share. A minimum interval of exactly 1/fps gave 40 fps on 120 Hz.
            // A frame turned down for coming early still goes out at its slot if the screen then stays still.
            var scheduler = new FrameScheduler(settings.Fps, Stopwatch.Frequency);
            _scheduler = scheduler;
            _wakeTimer = new Timer(OnWake, scheduler, Timeout.Infinite, Timeout.Infinite);
            _stallFrames = Math.Max(30, settings.Fps * 2);
            StartCapture(device, settings);
        }
        catch
        {
            TearDown();
            throw;
        }
    }

    /// <summary>The screen as Windows lists it now (handle, position, size), found by its name; as it was if it is gone.</summary>
    private static MonitorInfo Resolve(MonitorInfo monitor) =>
        Monitors.List().FirstOrDefault(m => m.DeviceName.Equals(monitor.DeviceName, StringComparison.OrdinalIgnoreCase)) ?? monitor;

    /// <summary>Caller holds <see cref="_lock"/>.</summary>
    private void StartCapture(GraphicsDevice device, EncoderSettings settings)
    {
        var capture = new ScreenCapture(device, _monitor, _includeCursor);
        _capture = capture;
        capture.SetMinimumInterval(FramePacer.CaptureInterval(settings.Fps));
        capture.FrameArrived += OnFrame;
        capture.Closed += () => _ = Task.Run(() => RestartCapture(capture, onlyIfMoved: false));
        capture.Start();
    }

    /// <summary>
    /// The desktop changed (another receiver's virtual monitor came or went, a resolution changed): if Windows gave
    /// the screen a new handle, the capture starts again on it. Encoder and connection stay; the receiver gets a keyframe.
    /// </summary>
    public void RefreshCapture()
    {
        var capture = _capture;
        if (capture is not null)
            _ = Task.Run(() => RestartCapture(capture, onlyIfMoved: true));
    }

    private void RestartCapture(ScreenCapture stale, bool onlyIfMoved)
    {
        try
        {
            lock (_lock)
            {
                // Torn down, rebuilt, or already restarted meanwhile.
                if (_disposed || !ReferenceEquals(_capture, stale) || _device is not { } device || _settings is not { } settings)
                    return;
                var monitor = Resolve(_monitor);
                if (onlyIfMoved && monitor.Handle == _monitor.Handle)
                    return;
                _monitor = monitor;
                _capture = null;
                stale.FrameArrived -= OnFrame;
                stale.Dispose();
                StartCapture(device, settings);
            }
            RequestKeyframe();
        }
        catch (Exception ex) when (ex is COMException or ArgumentException or InvalidOperationException or SharpGen.Runtime.SharpGenException)
        {
            if (!_disposed)
                Failed?.Invoke(new InvalidOperationException($"Non riesco più a catturare lo schermo {_monitor.DeviceName}: {ex.Message}", ex));
        }
    }

    /// <summary>Stops capture, then frees what the frame in flight uses. Caller holds <see cref="_lock"/>.</summary>
    private void TearDown()
    {
        var capture = _capture;
        _capture = null;
        // First no new frames (outside the frame lock: disposal waits for a callback in progress)…
        if (capture is not null)
        {
            capture.FrameArrived -= OnFrame;
            capture.Dispose();
        }
        _wakeTimer?.Dispose();
        _wakeTimer = null;
        // …then wait for the one in flight, then tear down what it uses.
        lock (_frameLock)
        {
            _scheduler = null;
            _held?.Dispose();
            _held = null;
            _heldValid = false;
            _encoder?.Dispose();
            _converter?.Dispose();
            _device?.Dispose();
            _encoder = null;
            _converter = null;
            _device = null;
        }
    }

    /// <summary>Frames Windows delivered, and how many of those went to the encoder.</summary>
    public (int Captured, int Submitted) Counters => (_captured, _submitted);

    private int _captured, _submitted;

    // Held while a frame is converted and handed to the encoder, so disposal never pulls the converter,
    // encoder or device out from under a frame in flight on the capture thread.
    private readonly object _frameLock = new();

    private void OnFrame(ID3D11Texture2D texture, TimeSpan systemTime)
    {
        Interlocked.Increment(ref _captured);
        lock (_frameLock)
        {
            if (_disposed || _scheduler is not { } scheduler || _device is not { } device)
                return;
            // The performance counter, as MediaClock: the frames' instants are the capture times the receiver measures from.
            var now = Stopwatch.GetTimestamp();
            if (scheduler.OnCaptured(now) == CapturedFrameAction.Encode)
                Encode(texture, now);
            else
            {
                Hold(device, texture);
                _heldAt = now;
            }
            ArmWake(scheduler, now);
        }
    }

    // When the held frame was captured: it goes out later, with its own instant.
    private long _heldAt;

    /// <summary>Converts a frame captured at <paramref name="capturedAt"/> and hands it to the encoder. Caller holds <see cref="_frameLock"/>.</summary>
    private void Encode(ID3D11Texture2D texture, long capturedAt)
    {
        if (_converter is not { } converter || _encoder is not { } encoder)
            return;
        Interlocked.Increment(ref _submitted);
        Nv12Frame frame;
        try
        {
            var desc = texture.Description;
            frame = converter.Convert(texture, (int)desc.Width, (int)desc.Height);
        }
        catch (Exception ex) when (ex is SharpGen.Runtime.SharpGenException or COMException or InvalidOperationException)
        {
            OnFailure(ex, null, converter);
            return;
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        encoder.Submit(frame, ToMediaTime(capturedAt));
        if (encoder.FramesWithoutOutput > _stallFrames)
            OnFailure(new TimeoutException($"{encoder.Name} non produce più video: {encoder.FramesWithoutOutput} fotogrammi senza uscita."), encoder, null);
    }

    /// <summary>Keeps a copy of a frame the pacer held back, on the GPU. Caller holds <see cref="_frameLock"/>.</summary>
    private void Hold(GraphicsDevice device, ID3D11Texture2D texture)
    {
        _heldValid = false;
        try
        {
            var desc = texture.Description;
            if (_held is null || _held.Description.Width != desc.Width || _held.Description.Height != desc.Height || _held.Description.Format != desc.Format)
            {
                _held?.Dispose();
                _held = null;
                _held = device.Device.CreateTexture2D(new Texture2DDescription
                {
                    Width = desc.Width,
                    Height = desc.Height,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = desc.Format,
                    SampleDescription = new Vortice.DXGI.SampleDescription(1, 0),
                    Usage = ResourceUsage.Default,
                });
            }
            device.Context.CopyResource(_held, texture);
            _heldValid = true;
        }
        catch (Exception ex) when (ex is SharpGen.Runtime.SharpGenException or COMException)
        {
            // Without the copy that frame is lost, as before; the next change sends a new one.
        }
    }

    /// <summary>The held frame's slot came, or one more copy of the newest picture is due (see <see cref="FrameScheduler"/>).</summary>
    private void OnWake(object? state)
    {
        lock (_frameLock)
        {
            // A timer of a pipeline already rebuilt, or torn down.
            if (_disposed || _scheduler is not { } scheduler || !ReferenceEquals(state, scheduler))
                return;
            var now = Stopwatch.GetTimestamp();
            switch (scheduler.OnWake(now))
            {
                case WakeAction.EncodeHeld when _heldValid && _held is { } held:
                    _heldValid = false;
                    Encode(held, _heldAt);
                    break;
                case WakeAction.Repeat:
                    _encoder?.Repeat(ToMediaTime(now));
                    break;
            }
            ArmWake(scheduler, now);
        }
    }

    private void ArmWake(FrameScheduler scheduler, long now)
    {
        if (_wakeTimer is not { } timer)
            return;
        try
        {
            if (scheduler.NextWake is { } wake)
                timer.Change(Math.Max(1, (long)Math.Ceiling((wake - now) * 1000.0 / Stopwatch.Frequency)), Timeout.Infinite);
            else
                timer.Change(Timeout.Infinite, Timeout.Infinite);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    // Media Foundation counts in 100 ns units; the packets then carry microseconds of MediaClock.
    private static long ToMediaTime(long stopwatchTicks) => MediaClock.ToMicros(stopwatchTicks) * 10;

    // About two seconds of a changing screen with nothing coming out: the encoder went silent.
    private int _stallFrames = int.MaxValue;

    /// <summary>
    /// A part failed: rebuild without it on another thread (the encoder's own thread is the one calling, and
    /// tearing the encoder down waits for it). Failures of parts already replaced are ignored.
    /// </summary>
    private void OnFailure(Exception error, H264Encoder? encoder, INv12Converter? converter)
    {
        if (_disposed
            || (encoder is not null && !ReferenceEquals(encoder, _encoder))
            || (converter is not null && !ReferenceEquals(converter, _converter)))
            return;
        if (Interlocked.CompareExchange(ref _recovering, 1, 0) != 0)
            return;
        if (Interlocked.Increment(ref _recoveries) > MaxRecoveries)
        {
            Failed?.Invoke(error); // _recovering stays set: nothing more to try
            return;
        }
        _ = Task.Run(() => Recover(error, encoder, converter));
    }

    private void Recover(Exception error, H264Encoder? encoder, INv12Converter? converter)
    {
        string before, after;
        try
        {
            lock (_lock)
            {
                if (_disposed)
                    return;
                before = EncoderName;
                if (encoder is { IsHardware: true })
                    BrokenEncoders.TryAdd(encoder.Name, 0);
                if (converter is { ProducesTextures: true } && _device is { } device)
                    BrokenGpuConverters.TryAdd(device.AdapterName, 0);
                TearDown();
                // From here a failure of the new parts starts another round.
                Interlocked.Exchange(ref _recovering, 0);
                Build(_settings!);
                after = EncoderName;
            }
        }
        catch (Exception ex)
        {
            Failed?.Invoke(new InvalidOperationException($"{error.Message} Nessuna alternativa ha funzionato: {ex.Message}", error));
            return;
        }
        Recovered?.Invoke(new VideoRecovery(before, after, error));
    }

    public void RequestKeyframe()
    {
        lock (_frameLock)
        {
            if (!_disposed)
                _encoder?.RequestKeyframe();
        }
    }

    public void SetBitrate(int kbps)
    {
        lock (_frameLock)
        {
            if (_disposed || _settings is null)
                return;
            // A rebuilt pipeline (recovery) starts at the rate in use, not the one the stream began with.
            _settings = _settings with { BitrateKbps = kbps };
            _encoder?.SetBitrate(kbps);
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_lock)
        {
            if (_disposed)
                return ValueTask.CompletedTask;
            _disposed = true;
            TearDown();
        }
        return ValueTask.CompletedTask;
    }
}
