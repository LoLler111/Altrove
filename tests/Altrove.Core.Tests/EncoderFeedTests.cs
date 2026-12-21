using Altrove.Core.Video;

namespace Altrove.Core.Tests;

public class EncoderFeedTests
{
    private static (EncoderStep Step, int Frame) Next(EncoderFeed<int> feed)
    {
        // Next waits when there is nothing to do: a test that gets that wrong must fail, not hang.
        var next = Task.Run(() => (feed.Next(out var frame), frame));
        Assert.True(next.Wait(TimeSpan.FromSeconds(5)), "Next is still waiting");
        return next.Result;
    }

    [Fact]
    public void A_ready_frame_goes_out_without_waiting_for_the_next_one_of_the_screen()
    {
        // What most hardware encoders do: they want the second frame before the first is out, and the screen may
        // have no second frame for a while.
        var feed = new EncoderFeed<int>();
        feed.InputWanted();
        feed.Offer(1);
        Assert.Equal((EncoderStep.GiveInput, 1), Next(feed));
        feed.InputWanted();
        feed.OutputReady();
        Assert.Equal(EncoderStep.TakeOutput, Next(feed).Step);
        feed.Offer(2);
        Assert.Equal((EncoderStep.GiveInput, 2), Next(feed));
    }

    [Fact]
    public void Output_comes_before_input()
    {
        var feed = new EncoderFeed<int>();
        feed.InputWanted();
        feed.Offer(1);
        feed.OutputReady();
        feed.OutputReady();
        Assert.Equal(EncoderStep.TakeOutput, Next(feed).Step);
        Assert.Equal(EncoderStep.TakeOutput, Next(feed).Step);
        Assert.Equal((EncoderStep.GiveInput, 1), Next(feed));
    }

    [Fact]
    public async Task Frames_wait_for_the_encoder_and_only_the_newest_goes_in()
    {
        var feed = new EncoderFeed<int>();
        feed.Offer(1);
        feed.Offer(2);
        var next = Task.Run(() => (feed.Next(out var frame), frame));
        await Task.Delay(50);
        Assert.False(next.IsCompleted);
        feed.InputWanted();
        Assert.Equal((EncoderStep.GiveInput, 2), await next.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void Requests_for_input_are_not_lost_when_frames_come_later()
    {
        var feed = new EncoderFeed<int>();
        feed.InputWanted();
        feed.InputWanted();
        feed.Offer(1);
        Assert.Equal((EncoderStep.GiveInput, 1), Next(feed));
        feed.Offer(2);
        Assert.Equal((EncoderStep.GiveInput, 2), Next(feed));
    }

    [Fact]
    public void A_repeat_is_the_last_frame_given_and_never_replaces_a_newer_one()
    {
        var feed = new EncoderFeed<int>();
        for (var i = 0; i < 3; i++)
            feed.InputWanted();
        feed.Repeat(last => last + 100); // nothing given yet: nothing to repeat
        feed.Offer(1);
        Assert.Equal((EncoderStep.GiveInput, 1), Next(feed));
        feed.Repeat(last => last + 100);
        Assert.Equal((EncoderStep.GiveInput, 101), Next(feed));
        feed.Offer(2);
        feed.Repeat(last => last + 100);
        Assert.Equal((EncoderStep.GiveInput, 2), Next(feed));
    }

    [Fact]
    public async Task Stop_wakes_the_encoder_thread_and_wins_over_everything()
    {
        var feed = new EncoderFeed<int>();
        var next = Task.Run(() => feed.Next(out _));
        await Task.Delay(50);
        feed.Stop();
        Assert.Equal(EncoderStep.Stop, await next.WaitAsync(TimeSpan.FromSeconds(5)));
        feed.OutputReady();
        Assert.Equal(EncoderStep.Stop, Next(feed).Step);
    }
}
