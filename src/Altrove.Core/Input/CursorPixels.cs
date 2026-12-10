namespace Altrove.Core.Input;

/// <summary>
/// Turns a pointer drawn by Windows into the pixels of a <see cref="Protocol.CursorShape"/>. Windows draws any cursor
/// (colour with alpha, colour with a mask, black and white with inverted pixels, animated) onto a bitmap; drawn once on
/// black and once on white, each pixel tells what it is:
/// <list type="bullet">
/// <item>the same on both: opaque, that colour;</item>
/// <item>black on black and white on white: transparent;</item>
/// <item>white on black and black on white: it inverts the screen (the text cursor);</item>
/// <item>in between: colour with alpha, alpha = 1 − (white − black).</item>
/// </list>
/// So the receiver shows exactly the pointer Windows shows, whatever its kind.
/// </summary>
public static class CursorPixels
{
    /// <param name="onBlack">The cursor drawn on black, B, G, R, X per pixel (a Windows DIB).</param>
    /// <param name="onWhite">The same drawn on white.</param>
    /// <returns>R, G, B, A per pixel, straight alpha; inverting pixels as <see cref="Protocol.CursorShape.InvertPixel"/>.</returns>
    public static byte[] FromBlackAndWhite(ReadOnlySpan<byte> onBlack, ReadOnlySpan<byte> onWhite)
    {
        if (onBlack.Length != onWhite.Length || onBlack.Length % 4 != 0)
            throw new ArgumentException("The two drawings must have the same size.");
        var rgba = new byte[onBlack.Length];
        for (var i = 0; i < onBlack.Length; i += 4)
        {
            int b0 = onBlack[i], g0 = onBlack[i + 1], r0 = onBlack[i + 2];
            int b1 = onWhite[i], g1 = onWhite[i + 1], r1 = onWhite[i + 2];
            // Inverted: bright on black, dark on white. A tolerance for drivers that blend the edges.
            if (r0 + g0 + b0 > 3 * 160 && r1 + g1 + b1 < 3 * 96)
            {
                rgba[i] = rgba[i + 1] = rgba[i + 2] = 255;
                rgba[i + 3] = 0;
                continue;
            }
            // How much of the background shows through, per channel; the colour channels agree up to rounding.
            var through = Math.Clamp(((r1 - r0) + (g1 - g0) + (b1 - b0)) / 3, 0, 255);
            var alpha = 255 - through;
            if (alpha <= 0)
                continue; // transparent: 0, 0, 0, 0
            // On black the pixel is colour × alpha: undo the premultiplication.
            rgba[i] = (byte)Math.Min(255, (r0 * 255 + alpha / 2) / alpha);
            rgba[i + 1] = (byte)Math.Min(255, (g0 * 255 + alpha / 2) / alpha);
            rgba[i + 2] = (byte)Math.Min(255, (b0 * 255 + alpha / 2) / alpha);
            rgba[i + 3] = (byte)alpha;
        }
        return rgba;
    }

    /// <summary>
    /// A pointer whose inverting pixels the receiver draws itself: each becomes opaque black and the transparent pixels
    /// around it opaque white, as a text cursor looks on white and still shows on black. For the colour cursors with
    /// inverting pixels that Windows' capture leaves out of the picture (the text cursor of a Hyper-V enhanced
    /// session, created by the Remote Desktop client), which the receiver cannot invert over its video.
    /// </summary>
    /// <param name="rgba">The pointer's frames, one under the other, as <see cref="FromBlackAndWhite"/> gives them.</param>
    public static byte[] OutlineInverted(ReadOnlySpan<byte> rgba, int width, int height)
    {
        if (width <= 0 || height <= 0 || rgba.Length % (width * height * 4) != 0)
            throw new ArgumentException("The pixels do not match the size.");
        var result = rgba.ToArray();
        var rows = rgba.Length / (width * 4); // every frame, one under the other
        for (var y = 0; y < rows; y++)
        {
            var frameTop = y / height * height;
            for (var x = 0; x < width; x++)
            {
                var i = (y * width + x) * 4;
                if (!Protocol.CursorShape.IsInvert(rgba.Slice(i, 4)))
                    continue;
                result[i] = result[i + 1] = result[i + 2] = 0;
                result[i + 3] = 255;
                // The outline stays inside the frame: the frames of an animated pointer touch each other.
                for (var ny = Math.Max(frameTop, y - 1); ny <= Math.Min(frameTop + height - 1, y + 1); ny++)
                {
                    for (var nx = Math.Max(0, x - 1); nx <= Math.Min(width - 1, x + 1); nx++)
                    {
                        var n = (ny * width + nx) * 4;
                        if (rgba[n + 3] == 0 && !Protocol.CursorShape.IsInvert(rgba.Slice(n, 4)))
                        {
                            result[n] = result[n + 1] = result[n + 2] = 255;
                            result[n + 3] = 255;
                        }
                    }
                }
            }
        }
        return result;
    }

    /// <summary>
    /// Where the pointer's hotspot is on a screen of the PC, as a position on its picture from 0 to 1 (4 decimals,
    /// like touches); false when it is on another screen.
    /// </summary>
    public static (double X, double Y, bool Inside) OnScreen(int cursorX, int cursorY, int left, int top, int width, int height)
    {
        if (width <= 0 || height <= 0)
            return (0, 0, false);
        var inside = cursorX >= left && cursorX < left + width && cursorY >= top && cursorY < top + height;
        return (Math.Round((cursorX - left + 0.5) / width, 4), Math.Round((cursorY - top + 0.5) / height, 4), inside);
    }

    /// <summary>
    /// The size Windows draws a cursor at on a monitor: cursors are made for the system DPI and Windows scales them for
    /// each monitor's own (per-monitor DPI, from Windows 10 1607). Never below 1.
    /// </summary>
    public static int DrawnSize(int size, int monitorDpi, int systemDpi) =>
        systemDpi <= 0 || monitorDpi <= 0 ? size : Math.Max(1, (int)Math.Round(size * (double)monitorDpi / systemDpi));
}
