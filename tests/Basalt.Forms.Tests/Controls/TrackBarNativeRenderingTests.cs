using System.Drawing;
using System.Drawing.Imaging;
using System.Windows.Forms;
using Avalonia.Headless.XUnit;

namespace Basalt.Forms.Tests.Controls;

public sealed class TrackBarNativeRenderingTests
{
    [AvaloniaFact]
    public void ClassicHorizontalTrackUsesNativeGrooveThumbAndTickGeometry()
    {
        using var trackBar = CreateTrackBar(Orientation.Horizontal, TickStyle.BottomRight);
        using var image = Draw(trackBar);

        Assert.Equal(SystemColors.Control.ToArgb(), image.GetPixel(30, 35).ToArgb());
        Assert.Equal(SystemColors.ControlDark.ToArgb(), image.GetPixel(8, 10).ToArgb());
        Assert.Equal(SystemColors.ControlLightLight.ToArgb(), image.GetPixel(45, 2).ToArgb());
        Assert.Equal(SystemColors.ControlDarkDark.ToArgb(), image.GetPixel(50, 23).ToArgb());
        Assert.Equal(Color.Black.ToArgb(), image.GetPixel(13, 28).ToArgb());
        Assert.Equal(SystemColors.Control.ToArgb(), image.GetPixel(22, 28).ToArgb());
    }

    [AvaloniaFact]
    public void ClassicVerticalTrackUsesNativeGrooveThumbAndTickGeometry()
    {
        using var trackBar = CreateTrackBar(Orientation.Vertical, TickStyle.Both);
        using var image = Draw(trackBar);

        Assert.Equal(SystemColors.ControlDark.ToArgb(), image.GetPixel(19, 8).ToArgb());
        Assert.Equal(SystemColors.ControlLightLight.ToArgb(), image.GetPixel(10, 64).ToArgb());
        Assert.Equal(SystemColors.ControlDarkDark.ToArgb(), image.GetPixel(31, 74).ToArgb());
        Assert.Equal(Color.Black.ToArgb(), image.GetPixel(5, 13).ToArgb());
        Assert.Equal(Color.Black.ToArgb(), image.GetPixel(36, 106).ToArgb());
    }

    [AvaloniaFact]
    public void ClassicTopTicksLeaveTheNativeGrooveAtItsOwnPosition()
    {
        using var trackBar = CreateTrackBar(Orientation.Horizontal, TickStyle.TopLeft);
        using var image = Draw(trackBar);

        Assert.Equal(SystemColors.Control.ToArgb(), image.GetPixel(8, 18).ToArgb());
        Assert.Equal(SystemColors.ControlDark.ToArgb(), image.GetPixel(8, 20).ToArgb());
        Assert.Equal(SystemColors.ControlLightLight.ToArgb(), image.GetPixel(8, 23).ToArgb());
    }

    [AvaloniaFact]
    public void DisabledClassicThumbStipplesThePointedEnd()
    {
        using var trackBar = CreateTrackBar(Orientation.Horizontal, TickStyle.BottomRight);
        trackBar.Enabled = false;
        using var image = Draw(trackBar);

        Assert.Equal(SystemColors.ControlLightLight.ToArgb(), image.GetPixel(49, 20).ToArgb());
        Assert.Equal(SystemColors.ControlLightLight.ToArgb(), image.GetPixel(51, 20).ToArgb());
        Assert.Equal(SystemColors.ControlLightLight.ToArgb(), image.GetPixel(50, 21).ToArgb());
    }

    [AvaloniaFact]
    public void VerticalOrientationRestoresTheRequestedHeight()
    {
        using var trackBar = new TrackBar { Size = new Size(45, 120) };
        trackBar.Orientation = Orientation.Vertical;

        Assert.Equal(new Size(45, 120), trackBar.Size);
    }

    [AvaloniaFact]
    public void ClassicTicksForFullIntegerRangeAreBoundedByVisiblePixels()
    {
        var ticks = TrackBar.ClassicTickPositions(int.MinValue, int.MaxValue, 1, 93, false)
            .Take(95)
            .ToArray();

        Assert.Equal(94, ticks.Length);
        Assert.Equal((0, true), ticks[0]);
        Assert.Equal((93, true), ticks[^1]);

        using var trackBar = CreateTrackBar(Orientation.Horizontal, TickStyle.BottomRight);
        trackBar.Minimum = int.MinValue;
        trackBar.Maximum = int.MaxValue;
        trackBar.Value = 0;
        using var image = Draw(trackBar);

        Assert.Equal(Color.Black.ToArgb(), image.GetPixel(13, 28).ToArgb());
        Assert.Equal(Color.Black.ToArgb(), image.GetPixel(106, 28).ToArgb());
    }

    private static TrackBar CreateTrackBar(Orientation orientation, TickStyle tickStyle) => new()
    {
        AutoSize = false,
        Orientation = orientation,
        Size = orientation == Orientation.Horizontal ? new Size(120, 45) : new Size(45, 120),
        TickStyle = tickStyle,
        Value = 4,
        VisualStylesOverride = false,
    };

    private static Bitmap Draw(Control control)
    {
        var bitmap = new Bitmap(control.Width, control.Height, PixelFormat.Format32bppArgb);
        control.DrawToBitmap(bitmap, new Rectangle(Point.Empty, control.Size));
        return bitmap;
    }
}
