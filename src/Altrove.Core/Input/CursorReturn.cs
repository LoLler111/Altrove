namespace Altrove.Core.Input;

/// <summary>
/// Windows has a single cursor and moves it to wherever a touch lands. This decides when to put it back: a
/// touch that starts with the cursor on another monitor sends it back there once the last finger is up (the
/// caller waits a little first, so a double tap stays a double click). It stays put if meanwhile the mouse took
/// it off the touched monitor, or the trackpad moved it on purpose (<see cref="Forget"/>).
/// </summary>
public sealed class CursorReturn
{
    private (int X, int Y)? _home;
    private bool _down;

    /// <summary>A position is waiting to be restored once the delay after the last finger is over.</summary>
    public bool Pending => _home is not null && !_down;

    /// <summary>The first finger is going down, with the cursor at <paramref name="x"/>, <paramref name="y"/>.</summary>
    public void FirstFingerDown(int x, int y, bool onTouchedMonitor)
    {
        // On the touched monitor the cursor is either where the user wanted it, or where the previous tap left
        // it (a double tap): then the place saved by that tap still holds.
        if (!onTouchedMonitor)
            _home = (x, y);
        _down = true;
    }

    public void LastFingerUp() => _down = false;

    /// <summary>The cursor was moved on purpose (trackpad): it stays where it is.</summary>
    public void Forget() => _home = null;

    /// <summary>After the delay: where to move the cursor, or null to leave it alone.</summary>
    public (int X, int Y)? Due(bool cursorOnTouchedMonitor)
    {
        if (_down || _home is not { } home)
            return null;
        _home = null;
        return cursorOnTouchedMonitor ? home : null;
    }
}
