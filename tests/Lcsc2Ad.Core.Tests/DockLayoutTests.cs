using System.Drawing;
using Lcsc2Ad.App;

namespace Lcsc2Ad.Core.Tests;

public class DockLayoutTests
{
    [Theory]
    [InlineData(40, 740, 420)]
    [InlineData(1180, 760, 420)]
    [InlineData(100, 800, 420)]
    public void FloatingEditorKeepsItsLocation(int x, int panelX, int width)
    {
        var editor = new Rectangle(x, 80, 700, 600);
        var layout = DockLayout.Calculate(new(0, 0, 1920, 1032), editor, 420, 96, false)!.Value;
        Assert.Equal(editor, layout.Editor);
        Assert.Equal(new Rectangle(panelX, 80, width, 600), layout.Panel);
    }

    [Fact]
    public void SecondaryScreenHonorsDpiAndTaskbar()
    {
        var area = new Rectangle(-2560, -120, 2560, 1380);
        var layout = DockLayout.Calculate(area, area, 420, 144, true)!.Value;
        Assert.Equal(new Rectangle(-630, -120, 630, 1380), layout.Panel);
        Assert.Equal(area, Rectangle.Union(layout.Panel, layout.Editor));
        Assert.False(layout.Panel.IntersectsWith(layout.Editor));
    }

    [Theory]
    [InlineData(600, 600)]
    [InlineData(820, 644)]
    public void CenteredWindowUsesAvailableSpaceBeforeShrinking(int width, int expected)
    {
        var area = new Rectangle(0, 40, 1024, 680);
        var editor = new Rectangle((area.Width-width)/2, 300, width, 400);
        var layout = DockLayout.Calculate(area, editor, 420, 96, false)!.Value;
        Assert.Equal(expected, layout.Editor.Width);
        Assert.Equal(new Rectangle(644, 220, 380, 500), layout.Panel);
        Assert.Equal(layout.Editor.Right, layout.Panel.Left);
        Assert.True(area.Contains(layout.Editor));
    }

    [Theory]
    [InlineData(1920, -520, 2560, 1528, 144, 2531, -220, 1508, 1069)]
    [InlineData(1920, -520, 2560, 1528, 144, 2531, -220, 1950, 1400)]
    [InlineData(0, 0, 1920, 1032, 96, -350, -40, 2010, 1200)]
    [InlineData(-1600, 65, 1600, 900, 120, -1670, 750, 800, 250)]
    public void PartlyOffscreenWindowAndPanelStayInOneWorkArea(int x, int y, int width, int height,
        uint dpi, int ex, int ey, int ew, int eh)
    {
        var work = new Rectangle(x, y, width, height);
        var result = DockLayout.Calculate(work, new(ex, ey, ew, eh), 420, dpi, false)!.Value;
        Assert.True(work.Contains(result.Editor) && work.Contains(result.Panel));
        Assert.True(result.Editor.Right == result.Panel.Left || result.Editor.Left == result.Panel.Right);
        Assert.False(result.Editor.IntersectsWith(result.Panel));
    }

    [Fact]
    public void ResizingPanelRetainsSideAndReclaimsFreeSpace()
    {
        var work = new Rectangle(0, 0, 1920, 1032);
        var result = DockLayout.Calculate(work, new(470, 100, 1010, 700), 524, 96, false, false, true)!.Value;
        Assert.Equal(524, result.Panel.Width);
        Assert.Equal(1010, result.Editor.Width);
        Assert.Equal(result.Editor.Right, result.Panel.Left);
        Assert.Equal(work.Right, result.Panel.Right);
    }

    [Theory]
    [InlineData(939, 720, 96)]
    [InlineData(1366, 720, 144)]
    [InlineData(1920, 749, 144)]
    public void SmallScreenDoesNotForceSplit(int width, int height, uint dpi)
    {
        var area = new Rectangle(0, 0, width, height);
        Assert.Null(DockLayout.Calculate(area, area, 420, dpi, true));
    }
}
