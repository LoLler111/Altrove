using Altrove.Core.Protocol;

namespace Altrove.Core.Video;

/// <summary>
/// The resolutions a receiver can choose from (docs/PROTOCOLLO.md, <c>choices.resolutions</c>), and the size each
/// one gives. Every step comes in two shapes (<see cref="ResolutionShapes"/>): Duplica the PC screen's and the
/// receiver's (the screen stretched to fill it), Estendi the receiver's and the standard 16:9. A choice is keyed by
/// its resulting height and its shape, so asking for <c>maxHeight</c> = that height with that shape gives exactly
/// that size again. Receiver sizes and decoder limits are in landscape.
/// </summary>
public static class ResolutionPlanner
{
    private static readonly int[] StandardHeights = [2160, 1800, 1600, 1440, 1200, 1080, 1050, 900, 800, 768, 720, 600, 540];
    private const int SmallestHeight = 480;
    private const double StandardAspect = 16.0 / 9;

    /// <summary>The shape a mode uses for <paramref name="shape"/>: one it offers, else its first one.</summary>
    public static string ShapeFor(string? mode, string? shape) => mode == StreamModes.Extend
        ? shape == ResolutionShapes.Standard ? ResolutionShapes.Standard : ResolutionShapes.Receiver
        : shape == ResolutionShapes.Receiver ? ResolutionShapes.Receiver : ResolutionShapes.Screen;

    // ---- Duplica: the PC screen scaled down, never up; in the receiver's shape it is stretched ----

    /// <summary>
    /// Stream size for <paramref name="maxHeight"/> in <paramref name="shape"/>; 0 means the recommended one of that
    /// shape. A size not in the PC screen's shape means the screen is stretched to it.
    /// </summary>
    public static (int Width, int Height) MirrorSize(int sourceWidth, int sourceHeight, int maxWidth, int maxHeight,
        int displayWidth, int displayHeight, int chosenHeight, string? shape = null)
    {
        if (ShapeFor(StreamModes.Mirror, shape) == ResolutionShapes.Receiver && MirrorReceiverAspect(sourceWidth, sourceHeight, displayWidth, displayHeight) is { } aspect)
        {
            if (chosenHeight <= 0)
                return MirrorReceiverRecommended(sourceWidth, sourceHeight, maxWidth, maxHeight, displayWidth, displayHeight, aspect);
            if (Mirror(sourceWidth, sourceHeight, maxWidth, maxHeight, displayWidth, displayHeight, true)
                    .FirstOrDefault(c => c.MaxHeight == chosenHeight && c.Shape == ResolutionShapes.Receiver) is { } listedStretched)
                return (listedStretched.Width, listedStretched.Height);
            return Shaped(aspect, Math.Min(maxWidth, sourceWidth), Math.Min(maxHeight, sourceHeight), chosenHeight);
        }

        if (chosenHeight <= 0)
            return MirrorRecommended(sourceWidth, sourceHeight, maxWidth, maxHeight, displayWidth, displayHeight);
        // A choice from the list gives exactly its size (one limited by width would not come back from its height alone).
        if (Mirror(sourceWidth, sourceHeight, maxWidth, maxHeight, displayWidth, displayHeight)
                .FirstOrDefault(c => c.MaxHeight == chosenHeight && c.Shape == ResolutionShapes.Screen) is { } listed)
            return (listed.Width, listed.Height);
        return StreamSizing.Fit(sourceWidth, sourceHeight, maxWidth, Math.Min(chosenHeight, maxHeight));
    }

    /// <summary>
    /// The PC screen scaled down; with <paramref name="withReceiverShape"/> every step also in the receiver's shape
    /// (left out when the two shapes are the same).
    /// </summary>
    public static IReadOnlyList<ResolutionChoice> Mirror(int sourceWidth, int sourceHeight, int maxWidth, int maxHeight,
        int displayWidth, int displayHeight, bool withReceiverShape = false)
    {
        var recommended = MirrorRecommended(sourceWidth, sourceHeight, maxWidth, maxHeight, displayWidth, displayHeight);
        var heights = StandardHeights.Append(sourceHeight).Append(recommended.Height);
        var choices = Choices(heights.Select(h => StreamSizing.Fit(sourceWidth, sourceHeight, maxWidth, Math.Min(h, maxHeight))),
            recommended, ResolutionShapes.Screen);
        if (!withReceiverShape || MirrorReceiverAspect(sourceWidth, sourceHeight, displayWidth, displayHeight) is not { } aspect)
            return choices;

        var filled = MirrorReceiverRecommended(sourceWidth, sourceHeight, maxWidth, maxHeight, displayWidth, displayHeight, aspect);
        var (capWidth, capHeight) = (Math.Min(maxWidth, sourceWidth), Math.Min(maxHeight, sourceHeight));
        var stretched = Choices(StandardHeights.Append(sourceHeight).Append(filled.Height).Select(h => Shaped(aspect, capWidth, capHeight, h)),
            filled, ResolutionShapes.Receiver, markRecommended: false);
        return Merge(choices, stretched);
    }

    private static (int Width, int Height) MirrorRecommended(int sourceWidth, int sourceHeight, int maxWidth, int maxHeight,
        int displayWidth, int displayHeight)
    {
        var (longSide, shortSide) = Landscape(displayWidth, displayHeight);
        return StreamSizing.Fit(sourceWidth, sourceHeight, Math.Min(maxWidth, longSide), Math.Min(maxHeight, shortSide));
    }

    // The receiver's screen, at most the PC screen and the decoder.
    private static (int Width, int Height) MirrorReceiverRecommended(int sourceWidth, int sourceHeight, int maxWidth, int maxHeight,
        int displayWidth, int displayHeight, double aspect)
    {
        var (longSide, shortSide) = Landscape(displayWidth, displayHeight);
        return Shaped(aspect, Math.Min(Math.Min(maxWidth, sourceWidth), longSide), Math.Min(Math.Min(maxHeight, sourceHeight), shortSide), shortSide);
    }

    // The receiver's shape, when it is not the PC screen's (then stretching it would change nothing).
    private static double? MirrorReceiverAspect(int sourceWidth, int sourceHeight, int displayWidth, int displayHeight)
    {
        var (longSide, shortSide) = Landscape(displayWidth, displayHeight);
        if (longSide <= 0 || shortSide <= 0 || sourceWidth <= 0 || sourceHeight <= 0)
            return null;
        var aspect = (double)longSide / shortSide;
        return SameShape(aspect, (double)sourceWidth / sourceHeight) ? null : aspect;
    }

    // ---- Estendi: a virtual monitor shaped like the receiver, bigger than it too, or a standard 16:9 one ----

    /// <summary>
    /// Virtual monitor size for <paramref name="chosenHeight"/> in <paramref name="shape"/>; 0 means the receiver's own
    /// screen (in 16:9: the biggest that fits in it).
    /// </summary>
    public static (int Width, int Height) ExtendSize(int displayWidth, int displayHeight, int maxWidth, int maxHeight, int chosenHeight,
        string? shape = null)
    {
        var (longSide, shortSide) = ReceiverOrDefault(displayWidth, displayHeight);
        var aspect = (double)longSide / shortSide;
        if (ShapeFor(StreamModes.Extend, shape) == ResolutionShapes.Standard && !SameShape(aspect, StandardAspect))
        {
            if (chosenHeight <= 0)
                return ExtendStandardRecommended(displayWidth, displayHeight, maxWidth, maxHeight);
            return Shaped(StandardAspect, maxWidth, maxHeight, chosenHeight);
        }
        return Shaped(aspect, maxWidth, maxHeight, chosenHeight <= 0 ? shortSide : chosenHeight);
    }

    /// <summary>The receiver's shape; with <paramref name="withStandardShape"/> every step also in 16:9 (left out when the receiver is 16:9).</summary>
    public static IReadOnlyList<ResolutionChoice> Extend(int displayWidth, int displayHeight, int maxWidth, int maxHeight,
        bool withStandardShape = false)
    {
        var recommended = ExtendSize(displayWidth, displayHeight, maxWidth, maxHeight, 0);
        var heights = StandardHeights.Append(recommended.Height);
        var choices = Choices(heights.Select(h => ExtendSize(displayWidth, displayHeight, maxWidth, maxHeight, h)),
            recommended, ResolutionShapes.Receiver);
        var (longSide, shortSide) = ReceiverOrDefault(displayWidth, displayHeight);
        if (!withStandardShape || SameShape((double)longSide / shortSide, StandardAspect))
            return choices;

        var fitting = ExtendStandardRecommended(displayWidth, displayHeight, maxWidth, maxHeight);
        var standard = Choices(StandardHeights.Append(fitting.Height).Select(h => Shaped(StandardAspect, maxWidth, maxHeight, h)),
            fitting, ResolutionShapes.Standard, markRecommended: false);
        return Merge(choices, standard);
    }

    // The biggest 16:9 that fits in the receiver's screen.
    private static (int Width, int Height) ExtendStandardRecommended(int displayWidth, int displayHeight, int maxWidth, int maxHeight)
    {
        var (longSide, shortSide) = ReceiverOrDefault(displayWidth, displayHeight);
        return Shaped(StandardAspect, Math.Min(maxWidth, longSide), Math.Min(maxHeight, shortSide), shortSide);
    }

    private static (int Long, int Short) ReceiverOrDefault(int width, int height)
    {
        var (longSide, shortSide) = Landscape(width, height);
        return longSide <= 0 || shortSide <= 0 ? (1920, 1080) : (longSide, shortSide);
    }

    // ---- shared ----

    /// <summary><paramref name="height"/> (at most the caps) in the shape <paramref name="aspect"/>, even sides.</summary>
    private static (int Width, int Height) Shaped(double aspect, int capWidth, int capHeight, int height)
    {
        height = Math.Min(height, capHeight);
        var width = (int)Math.Round(height * aspect);
        if (width > capWidth)
        {
            width = capWidth;
            height = (int)Math.Round(width / aspect);
        }
        return (width & ~1, height & ~1);
    }

    // Shapes this close look the same: rounding to even sides, 1366×768 against 16:9.
    private static bool SameShape(double a, double b) => Math.Abs(a - b) < 0.02;

    private static IReadOnlyList<ResolutionChoice> Choices(IEnumerable<(int Width, int Height)> sizes, (int Width, int Height) recommended,
        string shape, bool markRecommended = true) =>
        sizes
            .Where(s => s.Height >= SmallestHeight || s == recommended)
            .Distinct()
            // One per height, the key the receiver asks with: the recommended one, else the widest.
            .GroupBy(s => s.Height)
            .Select(g => g.Contains(recommended) ? recommended : g.MaxBy(s => s.Width))
            .OrderByDescending(s => s.Width * s.Height)
            .Select(s => new ResolutionChoice(s.Height, s.Width, s.Height, markRecommended && s == recommended, shape))
            .ToList();

    // Step by step, from the tallest: the mode's own shape first, then the other one at the same height.
    private static IReadOnlyList<ResolutionChoice> Merge(IReadOnlyList<ResolutionChoice> first, IReadOnlyList<ResolutionChoice> second) =>
        first.Select((c, i) => (Choice: c, Order: 0, Index: i))
            .Concat(second.Select((c, i) => (Choice: c, Order: 1, Index: i)))
            .OrderByDescending(x => x.Choice.Height)
            .ThenBy(x => x.Order)
            .ThenBy(x => x.Index)
            .Select(x => x.Choice)
            // The same size in both shapes (a step limited by the decoder's width): only the first.
            .DistinctBy(c => (c.Width, c.Height))
            .ToList();

    private static (int Long, int Short) Landscape(int width, int height) => (Math.Max(width, height), Math.Min(width, height));
}
