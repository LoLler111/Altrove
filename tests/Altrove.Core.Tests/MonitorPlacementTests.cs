using Altrove.Core.Protocol;
using Altrove.Core.Video;

namespace Altrove.Core.Tests;

public class MonitorPlacementTests
{
    private static readonly ScreenRect Primary = new(0, 0, 2560, 1440, IsPrimary: true);

    [Theory]
    [InlineData(MonitorPositions.Right, 2560, 0)]
    [InlineData(MonitorPositions.Left, -1920, 0)]
    [InlineData(MonitorPositions.Above, 320, -1200)]
    [InlineData(MonitorPositions.Below, 320, 1440)]
    [InlineData("future", 2560, 0)] // unknown: right, as before 0.8
    public void Next_to_a_single_screen(string position, int x, int y)
    {
        Assert.Equal((x, y), MonitorPlacement.Place([Primary], 1920, 1200, position));
    }

    [Fact]
    public void Right_goes_past_a_second_screen_on_that_side()
    {
        ScreenRect[] screens = [Primary, new(2560, 0, 1920, 1080)];
        Assert.Equal((4480, 0), MonitorPlacement.Place(screens, 1920, 1200, MonitorPositions.Right));
        // A screen far below the row does not count.
        ScreenRect[] stacked = [Primary, new(2560, 5000, 1920, 1080)];
        Assert.Equal((2560, 0), MonitorPlacement.Place(stacked, 1920, 1200, MonitorPositions.Right));
    }

    [Fact]
    public void Above_clears_a_screen_already_there()
    {
        // Another tablet's virtual monitor is already above the primary.
        ScreenRect[] screens = [Primary, new(320, -1200, 1920, 1200)];
        Assert.Equal((320, -2400), MonitorPlacement.Place(screens, 1920, 1200, MonitorPositions.Above));
        // A screen above, but far to the side, is not in the way.
        ScreenRect[] aside = [Primary, new(5000, -1200, 1920, 1200)];
        Assert.Equal((320, -1200), MonitorPlacement.Place(aside, 1920, 1200, MonitorPositions.Above));
    }

    [Fact]
    public void Without_other_screens_it_starts_at_the_origin()
    {
        Assert.Equal((0, 0), MonitorPlacement.Place([], 1920, 1200, MonitorPositions.Left));
    }
}
