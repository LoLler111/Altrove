using Altrove.Core.Video;

namespace Altrove.Core.Tests;

public class FramePacerTests
{
    private const long TicksPerSecond = 10_000_000;

    /// <summary>Frames sent out of 10 s of a screen refreshing at <paramref name="hz"/>, with up to ±1 ms of jitter.</summary>
    private static int Accepted(int fps, double hz, double jitterMs = 1, int everyNth = 1)
    {
        var pacer = new FramePacer(fps, TicksPerSecond);
        var random = new Random(42);
        var accepted = 0;
        var frames = (int)(10 * hz);
        for (var i = 0; i < frames; i += everyNth)
        {
            var ms = i * 1000.0 / hz + (random.NextDouble() * 2 - 1) * jitterMs;
            if (pacer.ShouldAccept((long)(ms * TicksPerSecond / 1000)))
                accepted++;
        }
        return accepted;
    }

    [Theory]
    [InlineData(60)]
    [InlineData(90)]
    [InlineData(120)]
    [InlineData(144)]
    [InlineData(165)]
    [InlineData(240)]
    public void Sixty_fps_from_any_screen_at_least_that_fast(double hz)
    {
        Assert.InRange(Accepted(60, hz), 597, 601);
    }

    [Theory]
    [InlineData(60)]
    [InlineData(90)]
    [InlineData(120)]
    [InlineData(144)]
    public void Thirty_fps_too(double hz)
    {
        Assert.InRange(Accepted(30, hz), 298, 301);
    }

    [Theory]
    [InlineData(30)]
    [InlineData(48)]
    [InlineData(50)]
    public void A_slower_screen_keeps_every_frame(double hz)
    {
        Assert.Equal((int)(10 * hz), Accepted(60, hz));
    }

    [Fact]
    public void Every_second_vsync_of_a_120_hz_screen_is_kept_even_when_it_comes_a_little_early()
    {
        // What Windows delivers with a minimum interval of 1/60 s on 120 Hz: it used to come out at about 40 fps.
        Assert.InRange(Accepted(60, 120, jitterMs: 2, everyNth: 2), 599, 600);
    }

    [Fact]
    public void After_a_still_screen_there_is_no_burst()
    {
        var pacer = new FramePacer(60, TicksPerSecond);
        Assert.True(pacer.ShouldAccept(0));
        // A second without changes, then two vsyncs of a 120 Hz screen: only one of them goes out.
        Assert.True(pacer.ShouldAccept(TicksPerSecond));
        Assert.False(pacer.ShouldAccept(TicksPerSecond + TicksPerSecond / 120));
        Assert.True(pacer.ShouldAccept(TicksPerSecond + TicksPerSecond / 60));
    }

    [Fact]
    public void The_capture_interval_stays_under_one_vsync_of_the_target()
    {
        Assert.True(FramePacer.CaptureInterval(60) < TimeSpan.FromSeconds(1 / 120.0));
        Assert.True(FramePacer.CaptureInterval(30) < TimeSpan.FromSeconds(1 / 60.0));
    }
}
