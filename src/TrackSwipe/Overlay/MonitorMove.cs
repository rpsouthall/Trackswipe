using TrackSwipe.Interop;
using static TrackSwipe.Interop.NativeMethods;

namespace TrackSwipe.Overlay;

/// <summary>
/// Moves a window to another monitor, as dragging it there by its title bar would leave it: the same size where it
/// fits, at the same place relative to the monitor's work area, and still maximized or minimized if it was.
/// </summary>
internal static class MonitorMove
{
    private const int SW_SHOWNORMAL = 1, SW_SHOWMINIMIZED = 2, SW_SHOWMAXIMIZED = 3, SW_SHOWMINNOACTIVE = 7;
    private const int WPF_ASYNCWINDOWPLACEMENT = 0x4;

    /// <param name="from">The work area of the monitor the window is on.</param>
    /// <param name="to">The work area of the monitor it goes to.</param>
    /// <returns>False if Windows refused (the window has gone, or belongs to a program this one may not move).</returns>
    public static bool Move(IntPtr window, Rectangle from, Rectangle to)
    {
        var placement = new WINDOWPLACEMENT { Length = System.Runtime.InteropServices.Marshal.SizeOf<WINDOWPLACEMENT>() };
        if (!GetWindowPlacement(window, ref placement)) return false;
        // The placement's rectangle is in workspace coordinates: the screen's, less the primary monitor's taskbar.
        var origin = Screen.PrimaryScreen?.WorkingArea.Location ?? Point.Empty;
        var normal = placement.NormalPosition;
        var rect = Rectangle.FromLTRB(normal.Left + origin.X, normal.Top + origin.Y, normal.Right + origin.X, normal.Bottom + origin.Y);
        var moved = MonitorPlacement.Place(rect, from, to);
        placement.NormalPosition = new RECT { Left = moved.Left - origin.X, Top = moved.Top - origin.Y, Right = moved.Right - origin.X, Bottom = moved.Bottom - origin.Y };
        // Asked of the window's own thread without waiting for it: a program that is busy mustn't hold the overview up.
        placement.Flags |= WPF_ASYNCWINDOWPLACEMENT;
        var maximized = placement.ShowCommand == SW_SHOWMAXIMIZED;
        // As it is now, without bringing it forward: a minimized window stays minimized (and comes back on the new
        // monitor); a maximized one is put down at its new place first, since Windows maximizes a window on the
        // monitor it is on.
        placement.ShowCommand = placement.ShowCommand == SW_SHOWMINIMIZED ? SW_SHOWMINNOACTIVE : SW_SHOWNOACTIVATE;
        if (!SetWindowPlacement(window, ref placement)) return false;
        if (maximized) ShowWindowAsync(window, SW_SHOWMAXIMIZED);
        return true;
    }

    /// <summary>Whether the window's own place (where it is, or will come back to) is now mostly on the monitor at <paramref name="monitor"/>.</summary>
    public static bool Arrived(IntPtr window, Rectangle monitor)
    {
        var placement = new WINDOWPLACEMENT { Length = System.Runtime.InteropServices.Marshal.SizeOf<WINDOWPLACEMENT>() };
        if (!GetWindowPlacement(window, ref placement)) return true; // gone: nothing to wait for
        var origin = Screen.PrimaryScreen?.WorkingArea.Location ?? Point.Empty;
        var normal = placement.NormalPosition;
        var rect = Rectangle.FromLTRB(normal.Left + origin.X, normal.Top + origin.Y, normal.Right + origin.X, normal.Bottom + origin.Y);
        return Screen.FromRectangle(rect).Bounds == monitor;
    }
}
