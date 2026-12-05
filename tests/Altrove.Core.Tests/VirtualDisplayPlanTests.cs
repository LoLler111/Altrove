using Altrove.Core.Video;

namespace Altrove.Core.Tests;

public class VirtualDisplayPlanTests
{
    private static readonly (int, int, int)[] Tablet = [(1920, 1200, 60), (1920, 1200, 30)];

    [Fact]
    public void Settings_written_by_someone_else_are_rewritten()
    {
        var plan = VirtualDisplayPlan.Plan(null, 1, Tablet);
        Assert.True(plan.Reload);
        Assert.Equal(1, plan.Count);
        Assert.Equal([(1920, 1200, 30), (1920, 1200, 60)], plan.Modes);
    }

    [Fact]
    public void Modes_already_listed_need_no_reload()
    {
        var plan = VirtualDisplayPlan.Plan((2, [(1920, 1200, 60), (1920, 1200, 30), (2560, 1600, 60)]), 1, Tablet);
        Assert.False(plan.Reload);
        Assert.Equal(2, plan.Count);
    }

    [Fact]
    public void A_second_receiver_adds_a_monitor_and_keeps_the_first_ones_modes()
    {
        var plan = VirtualDisplayPlan.Plan((1, Tablet), 2, [(2400, 1080, 60)]);
        Assert.True(plan.Reload);
        Assert.Equal(2, plan.Count);
        Assert.Equal([(1920, 1200, 30), (1920, 1200, 60), (2400, 1080, 60)], plan.Modes);
    }
}
