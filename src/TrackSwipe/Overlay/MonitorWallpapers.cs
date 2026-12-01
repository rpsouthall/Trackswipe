using System.Runtime.InteropServices;
using TrackSwipe.Desktops;
using Vortice.Direct2D1;
using Vortice.Mathematics;
using Vortice.WIC;
using Color = System.Drawing.Color;
using Size = System.Drawing.Size;

namespace TrackSwipe.Overlay;

/// <summary>
/// Each monitor's wallpaper, drawn here from its image file, for when there is more than one monitor.
/// <para>
/// Windows keeps the desktop's wallpaper out of reach of thumbnails then: its window (Progman) has no picture of its
/// own, and the thumbnail Windows gives of it is a single picture at the primary monitor's size, whichever monitor
/// it is shown on, and not always the primary's own wallpaper (it has been the largest monitor's, cut off at the
/// primary's size, so the laptop's wallpaper changed size as a slide or an overview landed). So each monitor's
/// wallpaper is drawn once into a picture of that monitor's size, the way Windows fits it (fill, fit, stretch,
/// centre, tile or span), and mirrored like any other. Drawn as TrackSwipe starts, and again only when a wallpaper
/// or the monitors change.
/// </para>
/// </summary>
internal sealed class MonitorWallpapers : IDisposable
{
    private sealed class Entry
    {
        public Rectangle Monitor;
        public string Stamp = "";
        public SceneItem Item;
        public GpuSwatch? Swatch;
        public WallpaperInfo Info;
        public Rectangle VirtualScreen;
        public double CheckedAt; // when Windows was last asked what this monitor's wallpaper is
    }

    private static long _identity = -0x4000_0000; // apart from GpuSwatch's own made-up windows, which count down from -1
    private readonly List<Entry> _entries = new();

    /// <summary>
    /// The wallpaper of <paramref name="screen"/> as something to mirror: an item covering the monitor. The same item
    /// for as long as the monitor and its wallpaper stay as they are, so what was prepared with it is reused.
    /// </summary>
    public SceneItem ItemFor(Screen screen, Rectangle virtualScreen)
    {
        var entry = _entries.FirstOrDefault(candidate => candidate.Monitor == screen.Bounds);
        // Windows is asked what the wallpaper is at most every few seconds: scenes are captured as fingers land, and
        // the answer comes from Explorer, a call across processes.
        var now = Clock.Now;
        if (entry is not null && entry.VirtualScreen == virtualScreen && now - entry.CheckedAt < 5) return entry.Item;
        var info = WallpaperInfo.For(screen.Bounds);
        var stamp = $"{info.Path}|{info.Position}|{info.Background.ToArgb()}|{info.Modified}|{virtualScreen}";
        if (entry is not null && entry.Stamp == stamp)
        {
            entry.CheckedAt = now;
            return entry.Item;
        }
        if (entry is not null)
        {
            entry.Swatch?.Dispose(); // thumbnails made from it keep the picture until they go
            _entries.Remove(entry);
        }
        var bounds = screen.Bounds;
        entry = new Entry
        {
            Monitor = bounds, Stamp = stamp, Info = info, VirtualScreen = virtualScreen, CheckedAt = now,
            Item = new SceneItem(new IntPtr(Interlocked.Decrement(ref _identity)), bounds, bounds, SceneKind.Wallpaper, -1, false),
        };
        _entries.Add(entry);
        // Monitors that have gone: their pictures with them.
        var present = Screen.AllScreens.Select(s => s.Bounds).ToHashSet();
        foreach (var gone in _entries.Where(candidate => !present.Contains(candidate.Monitor)).ToList())
        {
            gone.Swatch?.Dispose();
            _entries.Remove(gone);
        }
        return entry.Item;
    }

    /// <summary>Draws the pictures that haven't been drawn yet, so that a gesture's first frame doesn't wait for one.</summary>
    public void Warm()
    {
        foreach (var entry in _entries.ToList())
            if (entry.Swatch is null) TryGet(entry.Item, out _);
    }

    /// <summary>The picture behind one of this class's items, drawn now if it hasn't been yet.</summary>
    public bool TryGet(SceneItem item, out GpuSwatch swatch)
    {
        swatch = null!;
        var entry = _entries.FirstOrDefault(candidate => candidate.Item.Window == item.Window);
        if (entry is null) return false;
        if (entry.Swatch is null)
        {
            var started = Clock.Now;
            entry.Swatch = Draw(entry);
            Log.Write($"Wallpaper for the monitor at {entry.Monitor.X},{entry.Monitor.Y} ({entry.Monitor.Width}x{entry.Monitor.Height}) drawn in {(Clock.Now - started) * 1000:0} ms " +
                $"from '{entry.Info.Path}' ({entry.Info.PositionName}).");
        }
        swatch = entry.Swatch;
        return true;
    }

    private static GpuSwatch Draw(Entry entry) => new(entry.Monitor.Size, context =>
    {
        var info = entry.Info;
        var background = info.Background;
        // Only inside the picture: the image is usually bigger than the monitor and drawn from beyond its edges, and the
        // surface may share its texture with others.
        context.PushAxisAlignedClip(new Rect(0, 0, entry.Monitor.Width, entry.Monitor.Height), AntialiasMode.Aliased);
        try
        {
            context.Clear(new Color4(background.R / 255f, background.G / 255f, background.B / 255f, 1));
            DrawImage(context, entry);
        }
        finally { context.PopAxisAlignedClip(); }
    });

    private static void DrawImage(ID2D1DeviceContext context, Entry entry)
    {
        var info = entry.Info;
        if (string.IsNullOrEmpty(info.Path) || !File.Exists(info.Path)) return; // a plain colour
        try
        {
            using var factory = new IWICImagingFactory();
            using var decoder = factory.CreateDecoderFromFileName(info.Path, FileAccess.Read, DecodeOptions.CacheOnLoad);
            using var frame = decoder.GetFrame(0);
            var image = frame.Size;
            if (image.Width <= 0 || image.Height <= 0) return;
            double monitorWidth = entry.Monitor.Width, monitorHeight = entry.Monitor.Height;
            // How big the image is drawn, and where its top-left corner goes on this monitor.
            double scaleX, scaleY, x, y;
            switch (info.Position)
            {
                case WallpaperPosition.Stretch:
                    (scaleX, scaleY) = (monitorWidth / image.Width, monitorHeight / image.Height);
                    (x, y) = (0, 0);
                    break;
                case WallpaperPosition.Fit:
                    scaleX = scaleY = Math.Min(monitorWidth / image.Width, monitorHeight / image.Height);
                    (x, y) = ((monitorWidth - image.Width * scaleX) / 2, (monitorHeight - image.Height * scaleY) / 2);
                    break;
                case WallpaperPosition.Span:
                    // One picture across every monitor: filled over the whole desktop, this monitor showing its part.
                    scaleX = scaleY = Math.Max(entry.VirtualScreen.Width / (double)image.Width, entry.VirtualScreen.Height / (double)image.Height);
                    (x, y) = ((entry.VirtualScreen.Width - image.Width * scaleX) / 2 - (entry.Monitor.X - entry.VirtualScreen.X),
                        (entry.VirtualScreen.Height - image.Height * scaleY) / 2 - (entry.Monitor.Y - entry.VirtualScreen.Y));
                    break;
                case WallpaperPosition.Center or WallpaperPosition.Tile:
                    scaleX = scaleY = 1;
                    (x, y) = ((monitorWidth - image.Width) / 2, (monitorHeight - image.Height) / 2);
                    break;
                default: // Fill
                    scaleX = scaleY = Math.Max(monitorWidth / image.Width, monitorHeight / image.Height);
                    (x, y) = ((monitorWidth - image.Width * scaleX) / 2, (monitorHeight - image.Height * scaleY) / 2);
                    break;
            }
            int width = Math.Max(1, (int)Math.Round(image.Width * scaleX)), height = Math.Max(1, (int)Math.Round(image.Height * scaleY));
            // Resized here at high quality, as Windows does, rather than by the GPU as it's drawn.
            using var scaler = factory.CreateBitmapScaler();
            scaler.Initialize(frame, (uint)width, (uint)height, Vortice.WIC.BitmapInterpolationMode.Fant);
            using var converter = factory.CreateFormatConverter();
            converter.Initialize(scaler, Vortice.WIC.PixelFormat.Format32bppPBGRA, BitmapDitherType.None, null, 0, BitmapPaletteType.MedianCut);
            using var bitmap = context.CreateBitmapFromWicBitmap(converter);
            if (info.Position == WallpaperPosition.Tile)
            {
                // Tiles start at the desktop's top-left corner, wherever that is from this monitor.
                var startX = -(((entry.Monitor.X - entry.VirtualScreen.X) % width + width) % width);
                var startY = -(((entry.Monitor.Y - entry.VirtualScreen.Y) % height + height) % height);
                for (var top = startY; top < monitorHeight; top += height)
                    for (var left = startX; left < monitorWidth; left += width)
                        context.DrawBitmap(bitmap, new Rect(left, top, width, height), 1, Vortice.Direct2D1.BitmapInterpolationMode.NearestNeighbor, null);
            }
            else context.DrawBitmap(bitmap, new Rect((float)Math.Round(x), (float)Math.Round(y), width, height), 1, Vortice.Direct2D1.BitmapInterpolationMode.NearestNeighbor, null);
        }
        catch (Exception ex) when (ex is SharpGen.Runtime.SharpGenException or IOException or UnauthorizedAccessException or COMException)
        {
            Log.Write($"Wallpaper '{info.Path}' couldn't be drawn: {ex.Message}");
        }
    }

    public void Dispose()
    {
        foreach (var entry in _entries) entry.Swatch?.Dispose();
        _entries.Clear();
    }
}

/// <summary>How Windows fits a wallpaper to a monitor (IDesktopWallpaper's DESKTOP_WALLPAPER_POSITION).</summary>
internal enum WallpaperPosition { Center = 0, Tile = 1, Stretch = 2, Fit = 3, Fill = 4, Span = 5 }

/// <summary>A monitor's wallpaper as Windows has it set: the image, how it's fitted, and the colour behind it.</summary>
internal readonly unsafe record struct WallpaperInfo(string? Path, WallpaperPosition Position, Color Background, long Modified)
{
    private static readonly Guid ClsidDesktopWallpaper = new("C2CF3110-460E-4FC1-B9D0-8A1C0C9CC4BD");
    private static readonly Guid IidDesktopWallpaper = new("B92B56A9-8B55-4E14-9A89-0199BBB6F93B");
    // IDesktopWallpaper, after IUnknown's three.
    private const int GetWallpaperSlot = 4, GetMonitorDevicePathAtSlot = 5, GetMonitorDevicePathCountSlot = 6, GetMonitorRectSlot = 7,
        GetBackgroundColorSlot = 9, GetPositionSlot = 11;

    public string PositionName => Position.ToString().ToLowerInvariant();

    /// <summary>
    /// The wallpaper of the monitor at <paramref name="monitor"/> (screen px): Windows' own answer for that monitor
    /// (each can have its own picture), or failing that, the one in the registry that every monitor shares.
    /// </summary>
    public static WallpaperInfo For(Rectangle monitor)
    {
        try
        {
            using var wallpaper = ComObject.Create(ClsidDesktopWallpaper, IidDesktopWallpaper);
            int position;
            uint colour, count;
            ComObject.Check(((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)wallpaper.Slot(GetPositionSlot))(wallpaper.Pointer, &position));
            ComObject.Check(((delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)wallpaper.Slot(GetBackgroundColorSlot))(wallpaper.Pointer, &colour));
            ComObject.Check(((delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)wallpaper.Slot(GetMonitorDevicePathCountSlot))(wallpaper.Pointer, &count));
            var background = Color.FromArgb((int)(colour & 0xFF), (int)((colour >> 8) & 0xFF), (int)((colour >> 16) & 0xFF)); // a COLORREF
            for (uint i = 0; i < count; i++)
            {
                IntPtr id;
                if (((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)wallpaper.Slot(GetMonitorDevicePathAtSlot))(wallpaper.Pointer, i, &id) < 0 || id == IntPtr.Zero) continue;
                try
                {
                    RECT rect;
                    // Fails for a monitor Windows remembers but that isn't connected.
                    if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, RECT*, int>)wallpaper.Slot(GetMonitorRectSlot))(wallpaper.Pointer, id, &rect) < 0) continue;
                    if (rect.Left != monitor.Left || rect.Top != monitor.Top || rect.Right != monitor.Right || rect.Bottom != monitor.Bottom) continue;
                    IntPtr text;
                    if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)wallpaper.Slot(GetWallpaperSlot))(wallpaper.Pointer, id, &text) < 0) break;
                    var path = Marshal.PtrToStringUni(text);
                    Marshal.FreeCoTaskMem(text);
                    return new WallpaperInfo(path, (WallpaperPosition)position, background, ModifiedAt(path));
                }
                finally { Marshal.FreeCoTaskMem(id); }
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException)
        {
            // Below: what the registry says.
        }
        return FromRegistry();
    }

    private static WallpaperInfo FromRegistry()
    {
        try
        {
            using var desktop = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop");
            using var colours = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\Colors");
            var path = desktop?.GetValue("WallPaper") as string;
            var tiled = desktop?.GetValue("TileWallpaper") as string == "1";
            var position = (desktop?.GetValue("WallpaperStyle") as string) switch
            {
                "10" => WallpaperPosition.Fill, "6" => WallpaperPosition.Fit, "2" => WallpaperPosition.Stretch, "22" => WallpaperPosition.Span,
                _ => tiled ? WallpaperPosition.Tile : WallpaperPosition.Center,
            };
            var background = Color.Black;
            if ((colours?.GetValue("Background") as string)?.Split(' ', StringSplitOptions.RemoveEmptyEntries) is { Length: 3 } parts &&
                byte.TryParse(parts[0], out var r) && byte.TryParse(parts[1], out var g) && byte.TryParse(parts[2], out var b))
                background = Color.FromArgb(r, g, b);
            return new WallpaperInfo(path, position, background, ModifiedAt(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return new WallpaperInfo(null, WallpaperPosition.Fill, Color.Black, 0);
        }
    }

    private static long ModifiedAt(string? path)
    {
        try { return string.IsNullOrEmpty(path) ? 0 : File.GetLastWriteTimeUtc(path).Ticks; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return 0; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }
}
