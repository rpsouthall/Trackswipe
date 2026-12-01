namespace TrackSwipe.Overlay;

/// <summary>
/// One thumbnail surface per monitor, recreated whenever the monitor layout changes. The slide and
/// Mission Control each own a set, so each can keep its thumbnails registered between gestures (and be
/// prepared, hidden, as fingers land) without disturbing the other.
/// <para>
/// A set can be aimed at one monitor (<see cref="Aim"/>): a gesture then plays on the monitor the pointer is on, and
/// the others are left as they are. Windows' desktops are still shared by every monitor, so the others change with
/// the desktop all the same, without an animation of their own.
/// </para>
/// </summary>
internal sealed class SurfaceSet : IDisposable
{
    private readonly List<ThumbnailSurface> _surfaces = new();
    private readonly Swatches _swatches;
    private (Rectangle Bounds, Rectangle WorkArea)[] _layout = Array.Empty<(Rectangle, Rectangle)>();
    private Point? _aim;
    private ThumbnailSurface[]? _aimed;

    /// <param name="baseItem">What fills each surface beneath its thumbnails.</param>
    public SurfaceSet(Swatches swatches) => _swatches = swatches;

    /// <summary>
    /// From now on, only the monitor <paramref name="point"/> (screen px) is on, until aimed again. Called while
    /// nothing is on screen.
    /// </summary>
    public void Aim(Point point)
    {
        if (_aim == point) return;
        _aim = point;
        if (_aimed is [var current] && current.Monitor.Contains(point)) return; // still the same monitor
        _aimed = null;
    }

    /// <summary>
    /// The surfaces, created or recreated to match the current monitors: every monitor's, or once aimed, only the
    /// aimed monitor's (which then counts as the main one, where the desktop bar and minimized windows go).
    /// </summary>
    public IReadOnlyList<ThumbnailSurface> Prepare()
    {
        var screens = Screen.AllScreens;
        var layout = screens.Select(screen => (screen.Bounds, screen.WorkingArea)).ToArray();
        if (_surfaces.Count == 0 || !layout.SequenceEqual(_layout))
        {
            foreach (var surface in _surfaces) surface.Dispose();
            _surfaces.Clear();
            _surfaces.AddRange(screens.Select(screen => new ThumbnailSurface(screen, _swatches.Base, _swatches)));
            _layout = layout;
            _aimed = null;
        }
        if (_aim is not { } aim || _surfaces.Count == 0) return _surfaces;
        if (_aimed is null)
        {
            var chosen = _surfaces.FirstOrDefault(surface => surface.Monitor.Contains(aim))
                ?? _surfaces.MinBy(surface => Distance(surface.Monitor, aim))!;
            // Whoever placed thumbnails on the monitor left behind removes them when it next prepares (it is given
            // only the aimed surface, and lets go of the rest).
            foreach (var surface in _surfaces) surface.IsPrimary = surface == chosen;
            _aimed = new[] { chosen };
        }
        return _aimed;
    }

    private static long Distance(Rectangle monitor, Point point)
    {
        long dx = Math.Max(Math.Max(monitor.Left - point.X, 0), point.X - monitor.Right);
        long dy = Math.Max(Math.Max(monitor.Top - point.Y, 0), point.Y - monitor.Bottom);
        return dx * dx + dy * dy;
    }

    public IEnumerable<IntPtr> Handles => _surfaces.Select(surface => surface.Handle);

    public void Hide()
    {
        foreach (var surface in _surfaces) surface.Hide();
    }

    public void Dispose()
    {
        foreach (var surface in _surfaces) surface.Dispose();
        _surfaces.Clear();
    }
}
