namespace Altrove.Core.Video;

/// <summary>What to do with a frame Windows just captured.</summary>
public enum CapturedFrameAction
{
    /// <summary>Encode it now.</summary>
    Encode,

    /// <summary>Too early for the grid: keep a copy, it goes out at <see cref="FrameScheduler.NextWake"/> unless a newer one comes first.</summary>
    Hold,
}

/// <summary>What to do when the time given by <see cref="FrameScheduler.NextWake"/> comes.</summary>
public enum WakeAction
{
    /// <summary>Nothing (a newer frame changed the plan, or the wake came early).</summary>
    None,

    /// <summary>Encode the frame that was held back.</summary>
    EncodeHeld,

    /// <summary>Encode the last frame sent once more.</summary>
    Repeat,
}

/// <summary>
/// The pacer, plus what happens once the screen stops changing. Windows captures a frame only when something
/// changes, so a frame the pacer turned down because it came early could be the last one: the receiver then
/// showed an old picture until the next change (a context menu appeared only when the mouse moved). Such a frame
/// is held and goes out just after its slot if nothing newer comes. After the last change the newest picture is
/// also encoded <see cref="Repeats"/> more times, about one period apart: some decoders keep a frame until the
/// next one arrives, and on a still screen there would be no next one.
/// Wakes come half a period after the moment a frame would be due: while the screen is changing, Windows delivers
/// one at that moment and the wake finds nothing to do, so a stale frame never takes the place of a fresh one.
/// </summary>
public sealed class FrameScheduler
{
    /// <summary>Extra copies of the newest picture once the screen goes still.</summary>
    public const int Repeats = 2;

    private readonly FramePacer _pacer;
    private readonly long _period;
    private readonly long _tolerance;
    private readonly long _grace;
    private bool _held;
    private int _repeatsLeft;

    /// <param name="fps">Target frame rate.</param>
    /// <param name="ticksPerSecond">Unit of the times given to the methods (e.g. Stopwatch.Frequency).</param>
    public FrameScheduler(int fps, long ticksPerSecond)
    {
        _pacer = new FramePacer(fps, ticksPerSecond);
        _period = Math.Max(1, ticksPerSecond / fps);
        _tolerance = _period / 4;
        _grace = _period / 2;
    }

    /// <summary>When <see cref="OnWake"/> should be called next, or null when nothing is waiting.</summary>
    public long? NextWake { get; private set; }

    /// <summary>True while a captured frame is waiting for its slot.</summary>
    public bool IsHolding => _held;

    /// <summary>A frame was captured at <paramref name="now"/>.</summary>
    public CapturedFrameAction OnCaptured(long now)
    {
        if (_pacer.ShouldAccept(now))
        {
            Sent(now);
            return CapturedFrameAction.Encode;
        }
        // Any frame held before is older than this one: this one replaces it.
        _held = true;
        NextWake = _pacer.NextDue + _grace;
        return CapturedFrameAction.Hold;
    }

    /// <summary>The time from <see cref="NextWake"/> came (timers can fire a little early or late).</summary>
    public WakeAction OnWake(long now)
    {
        if (NextWake is not { } due || now < due - _tolerance)
            return WakeAction.None;
        if (_held)
        {
            if (!_pacer.ShouldAccept(now))
            {
                NextWake = _pacer.NextDue + _grace;
                return WakeAction.None;
            }
            Sent(now);
            return WakeAction.EncodeHeld;
        }
        if (_repeatsLeft <= 0)
        {
            NextWake = null;
            return WakeAction.None;
        }
        // A repeat takes no slot on the grid: a change right after it goes out at once.
        _repeatsLeft--;
        NextWake = _repeatsLeft > 0 ? now + _period : null;
        return WakeAction.Repeat;
    }

    private void Sent(long now)
    {
        _held = false;
        _repeatsLeft = Repeats;
        NextWake = now + _period + _grace;
    }
}
