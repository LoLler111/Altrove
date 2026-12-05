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
