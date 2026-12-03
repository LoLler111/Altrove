using System.Diagnostics;

namespace Altrove.Core.Streaming;

/// <summary>
/// The clock of the video packets' presentation instants on Windows: the performance counter, in microseconds. One
/// clock for the whole process (not one per source), so the time the sender puts in a pong (docs/PROTOCOLLO.md,
/// <c>pong.now</c>) lets the receiver turn any packet's instant into its own clock and measure the latency.
/// </summary>
public static class MediaClock
{
    public static long NowMicros => ToMicros(Stopwatch.GetTimestamp());

    /// <summary>A <see cref="Stopwatch.GetTimestamp"/> value in microseconds.</summary>
    public static long ToMicros(long ticks)
    {
        var frequency = Stopwatch.Frequency;
        // Whole seconds and the rest apart: ticks × 1 000 000 would overflow after a few weeks of uptime.
        return ticks / frequency * 1_000_000 + ticks % frequency * 1_000_000 / frequency;
    }
}
