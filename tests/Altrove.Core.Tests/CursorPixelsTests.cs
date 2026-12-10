using Altrove.Core.Input;
using Altrove.Core.Protocol;

namespace Altrove.Core.Tests;

public class CursorPixelsTests
{
    // One pixel as Windows' DIB has it: B, G, R, X.
    private static byte[] Bgr(params (int R, int G, int B)[] pixels) =>
        pixels.SelectMany(p => new[] { (byte)p.B, (byte)p.G, (byte)p.R, (byte)0 }).ToArray();

    [Fact]
    public void Every_kind_of_pixel_comes_out_as_windows_draws_it()
    {
        var onBlack = Bgr((200, 10, 30), (0, 0, 0), (255, 255, 255), (64, 0, 0), (0, 0, 0));
        var onWhite = Bgr((200, 10, 30), (255, 255, 255), (0, 0, 0), (191, 127, 127), (0, 0, 0));
        var rgba = CursorPixels.FromBlackAndWhite(onBlack, onWhite);
        Assert.Equal(new byte[] { 200, 10, 30, 255 }, rgba[0..4]);   // opaque colour
        Assert.Equal(new byte[] { 0, 0, 0, 0 }, rgba[4..8]);         // transparent
        Assert.True(CursorShape.IsInvert(rgba.AsSpan(8, 4)));        // inverts the screen (the text cursor)
        Assert.Equal(128, rgba[15]);                                 // half-transparent red shadow…
        Assert.Equal(128, rgba[12]);                                 // …whose colour is not premultiplied
        Assert.Equal(new byte[] { 0, 0, 0, 255 }, rgba[16..20]);     // opaque black
    }

    [Fact]
    public void Drawings_of_different_sizes_are_refused()
    {
        Assert.Throws<ArgumentException>(() => CursorPixels.FromBlackAndWhite(new byte[8], new byte[4]));
    }

    [Theory]
    [InlineData(100, 50, 0, 0, 200, 100, 0.5025, 0.505, true)]
    [InlineData(1920, 10, 0, 0, 1920, 1080, 1.0003, 0.0097, false)] // one pixel right of it: on the next screen
    [InlineData(-100, 10, -1280, 0, 1280, 1024, 0.9223, 0.0103, true)] // a screen left of the primary
    public void The_hotspot_lands_on_its_screen(int x, int y, int left, int top, int width, int height, double ex, double ey, bool inside)
    {
        Assert.Equal((ex, ey, inside), CursorPixels.OnScreen(x, y, left, top, width, height));
    }

    [Theory]
    [InlineData(32, 96, 96, 32)]
    [InlineData(32, 144, 96, 48)]   // a 150% monitor next to a 100% primary
    [InlineData(48, 96, 144, 32)]   // and the other way round
    [InlineData(32, 0, 96, 32)]     // DPI unknown: as it is
    public void Windows_scales_the_pointer_for_each_monitor(int size, int monitorDpi, int systemDpi, int expected)
    {
        Assert.Equal(expected, CursorPixels.DrawnSize(size, monitorDpi, systemDpi));
    }

    [Fact]
    public void A_shape_survives_its_binary_packet()
    {
        var pixels = Enumerable.Range(0, 3 * 2 * 2 * 4).Select(i => (byte)i).ToArray();
        var shape = new CursorShape(42, 3, 2, 1, 1, 2, 60, pixels);
        var packet = shape.Encode();
        Assert.Equal(VideoPacket.KindCursor, packet[0]);
        Assert.Equal(shape with { Rgba = [] }, CursorShape.Decode(packet)! with { Rgba = [] });
        Assert.Equal(pixels, CursorShape.Decode(packet)!.Rgba);
        Assert.Null(CursorShape.Decode(packet.AsSpan(0, 12)));
        Assert.Null(CursorShape.Decode(VideoPacket.Encode([0, 0, 0, 1, 0x65], 1, VideoPacketFlags.Keyframe)));
    }

    [Fact]
    public void A_pointer_that_inverts_the_screen_goes_in_the_picture()
    {
        var arrow = new CursorShape(1, 2, 1, 0, 0, 1, 0, [0, 0, 0, 255, 255, 255, 255, 255]);
        var beam = new CursorShape(2, 2, 1, 0, 0, 1, 0, [0, 0, 0, 0, 255, 255, 255, 0]);
        Assert.False(arrow.HasInvert);
        Assert.True(beam.HasInvert);

        var position = new CursorMessage(2, 0.25, 0.5, true);
        Assert.Equal((position with { Visible = false }, true), CursorRoute.For(position, shapeInverts: true));
        Assert.Equal((position, false), CursorRoute.For(position, shapeInverts: false));
        // Hidden by Windows: nobody draws it.
        Assert.Equal((position with { Visible = false }, false), CursorRoute.For(position with { Visible = false }, shapeInverts: true));
    }

    [Fact]
    public void Inverting_pixels_drawn_by_the_receiver_are_black_with_a_white_outline()
    {
        // Two frames of 3×3, one under the other: an inverting pixel in the middle of the first, a red one in the second.
        var invert = CursorShape.InvertPixel.ToArray();
        byte[] clear = [0, 0, 0, 0], red = [255, 0, 0, 255], black = [0, 0, 0, 255], white = [255, 255, 255, 255];
        byte[] Pixels(params byte[][] p) => p.SelectMany(x => x).ToArray();
        var rgba = Pixels(
            clear, clear, clear,
            clear, invert, clear,
            clear, clear, red,
            clear, clear, clear,
            clear, clear, clear,
            clear, clear, red);
        var outlined = CursorPixels.OutlineInverted(rgba, 3, 3);
        Assert.Equal(Pixels(
            white, white, white,
            white, black, white,
            white, white, red,      // the outline does not cover what the pointer draws…
            clear, clear, clear,    // …nor spill into the next frame
            clear, clear, clear,
            clear, clear, red), outlined);
        Assert.False(new CursorShape(1, 3, 3, 1, 1, 2, 100, outlined).HasInvert);
        Assert.Throws<ArgumentException>(() => CursorPixels.OutlineInverted(new byte[20], 3, 3));
    }
}
