using Altrove.Core.Protocol;

namespace Altrove.Core.Video;

/// <summary>A screen on the Windows desktop, in physical pixels.</summary>
public readonly record struct ScreenRect(int Left, int Top, int Width, int Height, bool IsPrimary = false)
{
    public int Right => Left + Width;
    public int Bottom => Top + Height;
}

/// <summary>
/// Where Estendi's virtual monitor goes on the desktop (<see cref="MonitorPositions"/>): next to the primary screen,
/// against the nearest screen on that side so it touches one and overlaps none. Right and left keep its top edge level
/// with the primary screen's; above and below centre it on the primary screen.
/// </summary>
public static class MonitorPlacement
{
    public static (int X, int Y) Place(IReadOnlyList<ScreenRect> others, int width, int height, string position)
    {
        if (others.Count == 0)
            return (0, 0);
        var primary = others.FirstOrDefault(s => s.IsPrimary);
        if (!primary.IsPrimary)
            primary = others[0];
        switch (position)
        {
            case MonitorPositions.Left:
            {
                var y = primary.Top;
                var row = others.Where(s => s.Top < y + height && s.Bottom > y).ToList();
                return ((row.Count > 0 ? row : others).Min(s => s.Left) - width, y);
            }
            case MonitorPositions.Above:
            {
                var x = primary.Left + (primary.Width - width) / 2;
                var column = others.Where(s => s.Left < x + width && s.Right > x).ToList();
                return (x, (column.Count > 0 ? column : others).Min(s => s.Top) - height);
            }
            case MonitorPositions.Below:
            {
                var x = primary.Left + (primary.Width - width) / 2;
                var column = others.Where(s => s.Left < x + width && s.Right > x).ToList();
                return (x, (column.Count > 0 ? column : others).Max(s => s.Bottom));
            }
            default:
            {
                var y = primary.Top;
                var row = others.Where(s => s.Top < y + height && s.Bottom > y).ToList();
                return ((row.Count > 0 ? row : others).Max(s => s.Right), y);
            }
        }
    }

    /// <summary>"a destra", "a sinistra"…, for the status line.</summary>
    public static string Describe(string? position) => position switch
    {
        MonitorPositions.Left => "a sinistra",
        MonitorPositions.Above => "sopra",
        MonitorPositions.Below => "sotto",
        _ => "a destra",
    };
}
