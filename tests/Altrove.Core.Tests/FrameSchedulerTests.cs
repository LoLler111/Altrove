using Altrove.Core.Video;

namespace Altrove.Core.Tests;

public class FrameSchedulerTests
{
    private const long TicksPerSecond = 120_000; // 1/60 s = 2000 ticks, 1/120 s = 1000 ticks
    private const long Period = TicksPerSecond / 60;

    [Fact]
    public void A_frame_turned_down_on_a_screen_that_then_stops_goes_out_at_its_slot()
    {
        // A menu drawn in two steps on a 120 Hz screen: the second step comes half a period after the first.
        var scheduler = new FrameScheduler(60, TicksPerSecond);
        Assert.Equal(CapturedFrameAction.Encode, scheduler.OnCaptured(0));
        Assert.Equal(CapturedFrameAction.Hold, scheduler.OnCaptured(1000));
        // Half a period after its slot, so that a frame Windows delivers at the slot comes first.
        Assert.Equal(Period + Period / 2, scheduler.NextWake);
        // Nothing more comes from Windows: the held frame is sent.
        Assert.Equal(WakeAction.EncodeHeld, scheduler.OnWake(Period + Period / 2));
        Assert.False(scheduler.IsHolding);
    }

    [Fact]
    public void A_newer_frame_at_the_slot_replaces_the_held_one()
    {
        var scheduler = new FrameScheduler(60, TicksPerSecond);
        scheduler.OnCaptured(0);
        Assert.Equal(CapturedFrameAction.Hold, scheduler.OnCaptured(1000));
        Assert.Equal(CapturedFrameAction.Encode, scheduler.OnCaptured(2000));
        Assert.False(scheduler.IsHolding);
        // The wake planned for the held frame finds nothing to send.
        Assert.NotEqual(WakeAction.EncodeHeld, scheduler.OnWake(Period + Period / 2));
    }

    [Fact]
    public void After_the_last_change_the_newest_picture_is_repeated_a_few_times_then_nothing()
    {
        var scheduler = new FrameScheduler(60, TicksPerSecond);
        scheduler.OnCaptured(0);
        var now = 0L;
        for (var i = 0; i < FrameScheduler.Repeats; i++)
        {
            now = scheduler.NextWake!.Value;
            Assert.Equal(WakeAction.Repeat, scheduler.OnWake(now));
        }
        Assert.Null(scheduler.NextWake);
        Assert.Equal(WakeAction.None, scheduler.OnWake(now + Period));
    }

    [Fact]
    public void Repeats_come_after_a_held_frame_too()
    {
        var scheduler = new FrameScheduler(60, TicksPerSecond);
        scheduler.OnCaptured(0);
        scheduler.OnCaptured(1000);
        Assert.Equal(WakeAction.EncodeHeld, scheduler.OnWake(scheduler.NextWake!.Value));
        Assert.Equal(WakeAction.Repeat, scheduler.OnWake(scheduler.NextWake!.Value));
    }

    [Fact]
    public void A_wake_that_comes_too_early_does_nothing_and_keeps_the_plan()
    {
        var scheduler = new FrameScheduler(60, TicksPerSecond);
        scheduler.OnCaptured(0);
        scheduler.OnCaptured(1000);
        var due = scheduler.NextWake!.Value;
        Assert.Equal(WakeAction.None, scheduler.OnWake(1200));
        Assert.True(scheduler.IsHolding);
        Assert.Equal(due, scheduler.NextWake);
        // A timer a little early (within a quarter period) still counts.
        Assert.Equal(WakeAction.EncodeHeld, scheduler.OnWake(due - 300));
    }

    /// <summary>Encoded frames, held ones sent late, and repeats, from a screen changing at <paramref name="hz"/> for 10 s.</summary>
    private static (int Fresh, int Late, int Repeated) Run(double hz, double jitterTicks = 100)
    {
        var scheduler = new FrameScheduler(60, TicksPerSecond);
        var random = new Random(7);
        int fresh = 0, late = 0, repeated = 0;
        for (var i = 0; i < 10 * hz; i++)
        {
            var now = (long)(i * TicksPerSecond / hz + (random.NextDouble() * 2 - 1) * jitterTicks);
            // The wakes the timer would give before this frame arrives.
            while (scheduler.NextWake is { } wake && wake < now)
            {
                switch (scheduler.OnWake(wake))
                {
                    case WakeAction.EncodeHeld: late++; break;
                    case WakeAction.Repeat: repeated++; break;
                }
            }
            if (scheduler.OnCaptured(now) == CapturedFrameAction.Encode)
                fresh++;
        }
        return (fresh, late, repeated);
    }

    [Theory]
    [InlineData(60)]
    [InlineData(120)]
    [InlineData(144)]
    public void A_screen_that_keeps_changing_goes_out_fresh_at_the_target_rate(double hz)
    {
        // Nothing held is sent late and nothing is repeated: every slot gets the newest frame.
        var (fresh, late, repeated) = Run(hz);
        Assert.InRange(fresh, 597, 601);
        Assert.Equal(0, late);
        Assert.Equal(0, repeated);
    }
}
