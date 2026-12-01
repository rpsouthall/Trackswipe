using System.Drawing;
using TrackSwipe.Overlay;

namespace TrackSwipe.Tests;

/// <summary>Where a window dragged from one monitor's overview to another's is put on the monitor it lands on.</summary>
public class MonitorPlacementTests
{
    // A laptop below a larger monitor, each with a taskbar along its top.
    private static readonly Rectangle Laptop = new(0, 48, 2496, 1616);
    private static readonly Rectangle Large = new(-720, -2112, 3840, 2112);

    [Fact]
    public void KeepsItsSize_AndItsPlaceAcrossAndDown()
    {
        // In the middle of the laptop: the middle of the large monitor, the same size.
        var window = new Rectangle(Laptop.Left + (Laptop.Width - 1000) / 2, Laptop.Top + (Laptop.Height - 700) / 2, 1000, 700);
        var moved = MonitorPlacement.Place(window, Laptop, Large);
        Assert.Equal(new Size(1000, 700), moved.Size);
        Assert.Equal(Large.Left + Large.Width / 2, moved.Left + moved.Width / 2);
        Assert.Equal(Large.Top + Large.Height / 2, moved.Top + moved.Height / 2);
    }

    [Fact]
    public void ALargerWindowThanTheMonitorItLandsOn_IsCutDownToFit()
    {
        var window = new Rectangle(Large.Left + 100, Large.Top + 100, 3400, 1900);
        var moved = MonitorPlacement.Place(window, Large, Laptop);
        Assert.Equal(Laptop.Size, moved.Size);
        Assert.Equal(Laptop.Location, moved.Location);
    }

    [Theory]
    [InlineData(0, 48)]          // hard against the laptop's top-left corner
    [InlineData(1896, 1164)]     // and its bottom-right
    [InlineData(-300, -200)]     // partly off the monitor it came from
    public void AllOfItIsOnTheMonitorItLandsOn(int left, int top)
    {
        var moved = MonitorPlacement.Place(new Rectangle(left, top, 600, 500), Laptop, Large);
        Assert.True(Large.Contains(moved), $"{moved} is not inside {Large}");
        Assert.Equal(new Size(600, 500), moved.Size);
    }

    [Fact]
    public void AWindowAtTheLeftOfOneMonitor_IsAtTheLeftOfTheOther()
    {
        var moved = MonitorPlacement.Place(new Rectangle(Large.Left, Large.Top + 400, 800, 600), Large, Laptop);
        Assert.True(moved.Left - Laptop.Left < Laptop.Right - moved.Right, "it should stay nearer the left edge");
    }
}
