namespace Altrove.Core.Video;

/// <summary>
/// Chooses which captured frames go to the encoder so that, on average, the target rate goes out whatever the
/// monitor's refresh rate. Frames are due on a steady grid (one every 1/fps), and a frame up to a quarter of a
/// period early still counts for its slot: Windows delivers frames on the monitor's vsync, which rarely lines up
/// with the target. A fixed minimum gap between frames did not work: on a 90 Hz screen it let through every
/// second frame (45 fps), and with a gap of exactly 1/60 s on a 120 Hz screen the slightest jitter skipped a
/// vsync and gave 40 fps.
/// </summary>
public sealed class FramePacer
{
    private readonly long _period;
    private readonly long _tolerance;
    private long _nextDue;
    private bool _started;

    /// <param name="fps">Target frame rate.</param>
    /// <param name="ticksPerSecond">Unit of the times given to <see cref="ShouldAccept"/> (e.g. Stopwatch.Frequency).</param>
    public FramePacer(int fps, long ticksPerSecond)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(fps);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ticksPerSecond);
        _period = Math.Max(1, ticksPerSecond / fps);
        _tolerance = _period / 4;
    }

    /// <summary>
    /// The shortest gap Windows should leave between captured frames: well under one period, so that a vsync is
    /// never skipped because it came a hair early. The pacer then picks the frames to keep.
    /// </summary>
    public static TimeSpan CaptureInterval(int fps) => TimeSpan.FromSeconds(0.45 / fps);

    /// <summary>The time the next frame is due on the grid (it is accepted from a quarter of a period before).</summary>
    public long NextDue => _nextDue;

    /// <summary>True when the frame captured at <paramref name="now"/> should be encoded.</summary>
    public bool ShouldAccept(long now)
    {
        if (_started && now < _nextDue - _tolerance)
            return false;
        // After a still screen (or a hitch) start a new grid from this frame instead of letting a burst catch up.
        _nextDue = !_started || now - _nextDue > _period ? now + _period : _nextDue + _period;
        _started = true;
        return true;
    }
}
