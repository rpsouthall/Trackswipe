using System.Drawing;

namespace TrackSwipe.Overlay;

/// <summary>Where a window goes when it is moved from one monitor to another.</summary>
internal static class MonitorPlacement
{
    /// <summary>
    /// Where a rectangle on one work area goes on another: its size kept where it fits (never larger than the work
    /// area it lands on), its centre at the same share of the way across and down, and all of it on that work area.
    /// </summary>
    public static Rectangle Place(Rectangle rect, Rectangle from, Rectangle to)
    {
        int width = Math.Min(rect.Width, to.Width), height = Math.Min(rect.Height, to.Height);
        double shareX = from.Width > 0 ? Math.Clamp((rect.Left + rect.Width / 2.0 - from.Left) / from.Width, 0, 1) : 0.5;
        double shareY = from.Height > 0 ? Math.Clamp((rect.Top + rect.Height / 2.0 - from.Top) / from.Height, 0, 1) : 0.5;
        var left = (int)Math.Round(to.Left + shareX * to.Width - width / 2.0);
        var top = (int)Math.Round(to.Top + shareY * to.Height - height / 2.0);
        left = Math.Clamp(left, to.Left, to.Right - width);
        top = Math.Clamp(top, to.Top, to.Bottom - height);
        return new Rectangle(left, top, width, height);
    }
}
