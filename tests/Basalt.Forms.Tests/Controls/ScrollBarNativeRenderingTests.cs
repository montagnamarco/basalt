using System.Drawing;
using System.Windows.Forms;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;

namespace Basalt.Forms.Tests.Controls;

public class ScrollBarNativeRenderingTests
{
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void Classic_scrollbar_uses_native_track_thumb_and_arrows(bool vertical)
    {
        using ScrollBar scrollBar = vertical ? new VScrollBar() : new HScrollBar();
        scrollBar.VisualStylesOverride = false;
        scrollBar.Size = vertical ? new Size(17, 100) : new Size(100, 17);
        scrollBar.Value = 50;
        using var bitmap = new Bitmap(scrollBar.Width, scrollBar.Height);

        scrollBar.DrawToBitmap(bitmap, scrollBar.ClientRectangle);

        AssertPixel(bitmap, vertical, 17, 0, SystemColors.ControlLightLight.ToArgb());
        AssertPixel(bitmap, vertical, 18, 0, ClassicRasterColors.Face);
        AssertPixel(bitmap, vertical, 49, 0, ClassicRasterColors.Light);
        AssertPixel(bitmap, vertical, 56, 0, ClassicRasterColors.DarkDark);
        AssertPixel(bitmap, vertical, 57, 0, SystemColors.ControlLightLight.ToArgb());
        AssertPixel(bitmap, vertical, vertical ? 6 : 5, 8, SystemColors.ControlText.ToArgb());
        AssertPixel(bitmap, vertical, vertical ? 5 : 4, 8, ClassicRasterColors.Face);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void Disabled_classic_scrollbar_hides_thumb_and_embosses_arrows(bool vertical)
    {
        using ScrollBar scrollBar = vertical ? new VScrollBar() : new HScrollBar();
        scrollBar.VisualStylesOverride = false;
        scrollBar.Size = vertical ? new Size(17, 100) : new Size(100, 17);
        scrollBar.Value = 50;
        scrollBar.Enabled = false;
        using var bitmap = new Bitmap(scrollBar.Width, scrollBar.Height);

        scrollBar.DrawToBitmap(bitmap, scrollBar.ClientRectangle);

        for (var axis = 17; axis < 83; axis++)
        {
            var expected = axis % 2 == 0 ? ClassicRasterColors.Face : SystemColors.ControlLightLight.ToArgb();
            AssertPixel(bitmap, vertical, axis, 0, expected);
        }

        AssertPixel(bitmap, vertical, vertical ? 6 : 5, 8, ClassicRasterColors.Dark);
        AssertPixel(bitmap, vertical, vertical ? 10 : 9, vertical ? 8 : 12, SystemColors.ControlLightLight.ToArgb());
    }

    [AvaloniaFact]
    public void Dragging_the_last_pixel_of_the_native_thumb_tracks_the_value()
    {
        using var form = new Form { ClientSize = new Size(120, 40) };
        using var scrollBar = new HScrollBar { Size = new Size(100, 17), Value = 50 };
        scrollBar.VisualStylesOverride = false;
        form.Controls.Add(scrollBar);
        form.Show();
        Dispatcher.UIThread.RunJobs();
        var events = new List<ScrollEventType>();
        scrollBar.Scroll += (_, args) => events.Add(args.Type);

        form.Host!.MouseDown(new Avalonia.Point(56, 8), MouseButton.Left);
        form.Host.MouseMove(new Avalonia.Point(66, 8));
        form.Host.MouseUp(new Avalonia.Point(66, 8), MouseButton.Left);

        Assert.Contains(ScrollEventType.ThumbTrack, events);
        Assert.True(scrollBar.Value > 50);
        form.Close();
    }

    private static void AssertPixel(Bitmap bitmap, bool vertical, int axis, int crossAxis, int expected)
    {
        var actual = vertical ? bitmap.GetPixel(crossAxis, axis) : bitmap.GetPixel(axis, crossAxis);
        Assert.Equal(expected, actual.ToArgb());
    }
}
