using Altrove.Core.Input;

namespace Altrove.Core.Tests;

public class CursorReturnTests
{
    [Fact]
    public void A_tap_sends_the_cursor_back_to_the_other_monitor()
    {
        var cursor = new CursorReturn();
        cursor.FirstFingerDown(300, 200, onTouchedMonitor: false);
        Assert.False(cursor.Pending);
        cursor.LastFingerUp();
        Assert.True(cursor.Pending);
        Assert.Equal((300, 200), cursor.Due(cursorOnTouchedMonitor: true));
        Assert.False(cursor.Pending);
        Assert.Null(cursor.Due(cursorOnTouchedMonitor: true));
    }

    [Fact]
    public void A_cursor_already_on_the_touched_monitor_stays_there()
    {
        var cursor = new CursorReturn();
        cursor.FirstFingerDown(2500, 400, onTouchedMonitor: true);
        cursor.LastFingerUp();
        Assert.False(cursor.Pending);
        Assert.Null(cursor.Due(cursorOnTouchedMonitor: true));
    }

    [Fact]
    public void A_double_tap_keeps_the_place_saved_by_the_first_tap()
    {
        var cursor = new CursorReturn();
        cursor.FirstFingerDown(300, 200, onTouchedMonitor: false);
        cursor.LastFingerUp();
        cursor.FirstFingerDown(2500, 400, onTouchedMonitor: true); // where the first tap left it
        Assert.Null(cursor.Due(cursorOnTouchedMonitor: true)); // still down: not yet
        cursor.LastFingerUp();
        Assert.Equal((300, 200), cursor.Due(cursorOnTouchedMonitor: true));
    }

    [Fact]
    public void The_mouse_moved_between_two_taps_gives_the_new_place()
    {
        var cursor = new CursorReturn();
        cursor.FirstFingerDown(300, 200, onTouchedMonitor: false);
        cursor.LastFingerUp();
        cursor.FirstFingerDown(800, 600, onTouchedMonitor: false);
        cursor.LastFingerUp();
        Assert.Equal((800, 600), cursor.Due(cursorOnTouchedMonitor: true));
    }

    [Fact]
    public void A_cursor_taken_off_the_touched_monitor_by_the_mouse_is_left_alone()
    {
        var cursor = new CursorReturn();
        cursor.FirstFingerDown(300, 200, onTouchedMonitor: false);
        cursor.LastFingerUp();
        Assert.Null(cursor.Due(cursorOnTouchedMonitor: false));
        Assert.False(cursor.Pending);
    }

    [Fact]
    public void The_trackpad_keeps_the_cursor_where_it_put_it()
    {
        var cursor = new CursorReturn();
        cursor.FirstFingerDown(300, 200, onTouchedMonitor: false);
        cursor.LastFingerUp();
        cursor.Forget();
        Assert.False(cursor.Pending);
        Assert.Null(cursor.Due(cursorOnTouchedMonitor: true));
    }
}
