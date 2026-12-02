using Altrove.Core.Protocol;
using Altrove.Core.Video;

namespace Altrove.Core.Tests;

public class ResolutionPlannerTests
{
    [Fact]
    public void Mirror_lists_the_pc_screen_scaled_down_and_recommends_what_fits_the_tablet()
    {
        // 2560×1440 PC screen, Tab A 1920×1200 with a decoder up to 3840×2160.
        var choices = ResolutionPlanner.Mirror(2560, 1440, 3840, 2160, 1200, 1920);
        Assert.Equal((2560, 1440), (choices[0].Width, choices[0].Height)); // never bigger than the source
        var recommended = Assert.Single(choices, c => c.Recommended);
        Assert.Equal((1920, 1080), (recommended.Width, recommended.Height));
        Assert.Contains(choices, c => (c.Width, c.Height) == (1280, 720));
        Assert.Equal(choices.Count, choices.Select(c => c.MaxHeight).Distinct().Count());
        Assert.All(choices, c => Assert.True(c.Height >= 480));
    }

    [Fact]
    public void Ultrawide_mirror_respects_the_decoder_width()
    {
        var choices = ResolutionPlanner.Mirror(3440, 1440, 1920, 1080, 1920, 1200);
        Assert.Equal((1920, 802), (choices[0].Width, choices[0].Height));
        Assert.True(choices[0].Recommended);
    }

    [Fact]
    public void Extend_offers_bigger_than_the_tablet_with_its_shape()
    {
        var choices = ResolutionPlanner.Extend(1200, 1920, 3840, 2160);
        Assert.Contains(choices, c => (c.Width, c.Height) == (2560, 1600));
        Assert.Contains(choices, c => (c.Width, c.Height) == (3456, 2160));
        var recommended = Assert.Single(choices, c => c.Recommended);
        Assert.Equal((1920, 1200), (recommended.Width, recommended.Height));
        Assert.All(choices, c => Assert.Equal(1.6, (double)c.Width / c.Height, 2));
    }

    [Fact]
    public void Every_choice_comes_back_from_its_max_height()
    {
        foreach (var c in ResolutionPlanner.Mirror(3440, 1440, 1920, 1080, 1920, 1200))
            Assert.Equal((c.Width, c.Height), ResolutionPlanner.MirrorSize(3440, 1440, 1920, 1080, 1920, 1200, c.MaxHeight));
        foreach (var c in ResolutionPlanner.Mirror(2560, 1440, 3840, 2160, 1920, 1200))
            Assert.Equal((c.Width, c.Height), ResolutionPlanner.MirrorSize(2560, 1440, 3840, 2160, 1920, 1200, c.MaxHeight));
        foreach (var c in ResolutionPlanner.Extend(2400, 1080, 1920, 1080))
            Assert.Equal((c.Width, c.Height), ResolutionPlanner.ExtendSize(2400, 1080, 1920, 1080, c.MaxHeight));
        foreach (var c in ResolutionPlanner.Extend(1920, 1200, 3840, 2160))
            Assert.Equal((c.Width, c.Height), ResolutionPlanner.ExtendSize(1920, 1200, 3840, 2160, c.MaxHeight));
    }

    [Fact]
    public void Mirror_also_offers_every_step_in_the_receivers_shape()
    {
        // 2560×1440 PC screen, Tab A 1920×1200 with a decoder up to 3840×2160.
        var choices = ResolutionPlanner.Mirror(2560, 1440, 3840, 2160, 1200, 1920, withReceiverShape: true);
        var screen = choices.Where(c => c.Shape == ResolutionShapes.Screen).ToList();
        var stretched = choices.Where(c => c.Shape == ResolutionShapes.Receiver).ToList();
        Assert.Equal(ResolutionPlanner.Mirror(2560, 1440, 3840, 2160, 1200, 1920).Select(c => (c.Width, c.Height)), screen.Select(c => (c.Width, c.Height)));
        Assert.All(stretched, c => Assert.Equal(1.6, (double)c.Width / c.Height, 2));
        Assert.All(stretched, c => Assert.True(c.Width <= 2560 && c.Height <= 1440)); // never bigger than the PC screen
        Assert.Contains(stretched, c => (c.Width, c.Height) == (1920, 1200));
        Assert.Contains(stretched, c => (c.Width, c.Height) == (1728, 1080));
        Assert.DoesNotContain(stretched, c => c.Recommended);
        // Step by step: the PC screen's shape, then the receiver's at the same height.
        var at1080 = choices.Where(c => c.Height == 1080).Select(c => (c.Width, c.Shape)).ToList();
        Assert.Equal([(1920, ResolutionShapes.Screen), (1728, ResolutionShapes.Receiver)], at1080);
        Assert.Equal(choices.Count, choices.Select(c => (c.MaxHeight, c.Shape)).Distinct().Count());
    }

    [Fact]
    public void Extend_also_offers_every_step_in_16_9()
    {
        var choices = ResolutionPlanner.Extend(1200, 1920, 3840, 2160, withStandardShape: true);
        var standard = choices.Where(c => c.Shape == ResolutionShapes.Standard).ToList();
        Assert.Contains(standard, c => (c.Width, c.Height) == (3840, 2160));
        Assert.Contains(standard, c => (c.Width, c.Height) == (1920, 1080));
        Assert.All(standard, c => Assert.Equal(16.0 / 9, (double)c.Width / c.Height, 1));
        Assert.Contains(choices, c => (c.Width, c.Height, c.Shape) == (1920, 1200, ResolutionShapes.Receiver));
        Assert.Single(choices, c => c.Recommended);
    }

    [Fact]
    public void No_second_shape_when_it_is_the_same()
    {
        // 16:9 PC screen on a 16:9 receiver, a 16:9 receiver in Estendi.
        Assert.All(ResolutionPlanner.Mirror(1920, 1080, 3840, 2160, 2560, 1440, withReceiverShape: true), c => Assert.Equal(ResolutionShapes.Screen, c.Shape));
        Assert.All(ResolutionPlanner.Extend(1366, 768, 3840, 2160, withStandardShape: true), c => Assert.Equal(ResolutionShapes.Receiver, c.Shape));
        Assert.Equal((1920, 1080), ResolutionPlanner.MirrorSize(1920, 1080, 3840, 2160, 2560, 1440, 1080, ResolutionShapes.Receiver));
    }

    [Fact]
    public void Every_choice_of_both_shapes_comes_back_from_its_max_height_and_shape()
    {
        foreach (var c in ResolutionPlanner.Mirror(3440, 1440, 1920, 1080, 1920, 1200, true))
            Assert.Equal((c.Width, c.Height), ResolutionPlanner.MirrorSize(3440, 1440, 1920, 1080, 1920, 1200, c.MaxHeight, c.Shape));
        foreach (var c in ResolutionPlanner.Mirror(2560, 1440, 3840, 2160, 1920, 1200, true))
            Assert.Equal((c.Width, c.Height), ResolutionPlanner.MirrorSize(2560, 1440, 3840, 2160, 1920, 1200, c.MaxHeight, c.Shape));
        foreach (var c in ResolutionPlanner.Extend(2400, 1080, 1920, 1080, true))
            Assert.Equal((c.Width, c.Height), ResolutionPlanner.ExtendSize(2400, 1080, 1920, 1080, c.MaxHeight, c.Shape));
        foreach (var c in ResolutionPlanner.Extend(1920, 1200, 3840, 2160, true))
            Assert.Equal((c.Width, c.Height), ResolutionPlanner.ExtendSize(1920, 1200, 3840, 2160, c.MaxHeight, c.Shape));
    }

    [Fact]
    public void Zero_in_the_other_shape_fits_the_receivers_screen()
    {
        Assert.Equal((1920, 1200), ResolutionPlanner.MirrorSize(2560, 1440, 3840, 2160, 1920, 1200, 0, ResolutionShapes.Receiver));
        Assert.Equal((1728, 1080), ResolutionPlanner.MirrorSize(1920, 1080, 3840, 2160, 2560, 1600, 0, ResolutionShapes.Receiver)); // not above the PC screen
        Assert.Equal((1920, 1080), ResolutionPlanner.ExtendSize(1920, 1200, 3840, 2160, 0, ResolutionShapes.Standard));
        Assert.Equal(ResolutionShapes.Screen, ResolutionPlanner.ShapeFor(StreamModes.Mirror, ResolutionShapes.Standard));
        Assert.Equal(ResolutionShapes.Receiver, ResolutionPlanner.ShapeFor(StreamModes.Extend, null));
    }

    [Fact]
    public void Zero_means_recommended()
    {
        Assert.Equal((1920, 1080), ResolutionPlanner.MirrorSize(2560, 1440, 3840, 2160, 1920, 1200, 0));
        Assert.Equal((1920, 1200), ResolutionPlanner.ExtendSize(1920, 1200, 3840, 2160, 0));
        Assert.Equal((1920, 864), ResolutionPlanner.ExtendSize(2400, 1080, 1920, 1080, 0)); // phone wider than the decoder
    }
}
