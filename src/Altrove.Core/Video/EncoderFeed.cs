namespace Altrove.Core.Video;

/// <summary>What the encoder's thread does next (<see cref="EncoderFeed{T}.Next"/>).</summary>
public enum EncoderStep
{
    /// <summary>Take one encoded frame out.</summary>
    TakeOutput,

    /// <summary>Put the frame given with this step in.</summary>
    GiveInput,

    /// <summary>The encoder is being torn down.</summary>
    Stop,
}

/// <summary>
/// The order in which an encoder is fed and emptied. Hardware encoders are asynchronous: they say when they want a
/// frame and when one is ready, and most want the next one before the first is out. Waiting for that next frame of the
/// screen with an encoded one ready kept it back by a whole frame (16 ms at 60 fps, and on a screen gone still until
/// something changed). Here what is ready always goes out first, whatever was asked before it.
/// Between two frames of the screen only the newest waits: one the encoder did not take in time is replaced.
/// </summary>
/// <remarks>One thread calls <see cref="Next"/>; the others may be called from any.</remarks>
public sealed class EncoderFeed<T> where T : struct
{
    private readonly object _lock = new();
    private int _wanted, _ready;
    private T? _pending;
    private T? _last;
    private bool _stopped;

    /// <summary>The encoder takes one more frame.</summary>
    public void InputWanted()
    {
        lock (_lock)
        {
            _wanted++;
            Monitor.Pulse(_lock);
        }
    }

    /// <summary>The encoder has one more frame ready.</summary>
    public void OutputReady()
    {
        lock (_lock)
        {
            _ready++;
            Monitor.Pulse(_lock);
        }
    }

    /// <summary>A new frame; one still waiting is older and is dropped.</summary>
    public void Offer(T frame)
    {
        lock (_lock)
        {
            _pending = frame;
            Monitor.Pulse(_lock);
        }
    }

    /// <summary>
    /// The last frame given to the encoder goes in once more, as <paramref name="again"/> makes it, unless a newer one is
    /// already waiting (then that one does) or none was given yet.
    /// </summary>
    public void Repeat(Func<T, T> again)
    {
        lock (_lock)
        {
            if (_pending is not null || _last is not { } last)
                return;
            _pending = again(last);
            Monitor.Pulse(_lock);
        }
    }

    /// <summary><see cref="Next"/> answers <see cref="EncoderStep.Stop"/> from now on.</summary>
    public void Stop()
    {
        lock (_lock)
        {
            _stopped = true;
            Monitor.PulseAll(_lock);
        }
    }

    /// <summary>Waits for something to do; <paramref name="frame"/> is set with <see cref="EncoderStep.GiveInput"/>.</summary>
    public EncoderStep Next(out T frame)
    {
        lock (_lock)
        {
            while (true)
            {
                frame = default;
                if (_stopped)
                    return EncoderStep.Stop;
                if (_ready > 0)
                {
                    _ready--;
                    return EncoderStep.TakeOutput;
                }
                if (_wanted > 0 && _pending is { } next)
                {
                    _wanted--;
                    _pending = null;
                    _last = next;
                    frame = next;
                    return EncoderStep.GiveInput;
                }
                Monitor.Wait(_lock);
            }
        }
    }
}
