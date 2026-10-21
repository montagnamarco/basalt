using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Basalt.Shell.Git;

namespace Basalt.Tests;

/// <summary>
/// The colours of the lanes of the Git History graph: a lane keeps one hue, a
/// history wider than the palette still draws, and neighbouring lanes can be
/// told apart.
/// </summary>
public sealed class HistoryGraphPaletteTests
{
    [AvaloniaFact]
    public void EveryLaneColourOfThePaletteIsDistinct()
    {
        var palette = HistoryGraphPalette.For(new Border());

        Assert.Equal(palette.Lanes.Count, palette.Lanes.Distinct().Count());
        Assert.True(palette.Lanes.Count > 1);
    }

    [AvaloniaFact]
    public void ColoursRepeatOnceTheyRunOutAndNeverFailForAVeryWideHistory()
    {
        var palette = HistoryGraphPalette.For(new Border());
        var size = palette.Lanes.Count;

        Assert.Equal(palette.LaneColour(0), palette.LaneColour(size));
        Assert.Equal(palette.LaneColour(size - 1), palette.LaneColour(2 * size - 1));
        Assert.Equal(palette.LaneColour(3), palette.LaneColour(3 + 1_000 * size));
        Assert.NotEqual(palette.LaneColour(0), palette.LaneColour(1));
    }
}
