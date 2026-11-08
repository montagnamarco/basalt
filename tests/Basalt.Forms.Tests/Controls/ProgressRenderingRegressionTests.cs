using System.Drawing;
using System.Windows.Forms;
using Avalonia.Headless.XUnit;

namespace Basalt.Forms.Tests.Controls;

public class ProgressRenderingRegressionTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(13)]
    [InlineData(16)]
    public void Vertical_chunks_preserve_gaps_and_stay_inside_the_requested_bounds(int height)
    {
        using var bitmap = new Bitmap(20, 30);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.Clear(Color.Magenta);
        var bounds = new Rectangle(4, 4, 8, height);

        ProgressBarRenderer.DrawVerticalChunks(graphics, bounds);

        for (var row = 0; row < bitmap.Height; row++)
        {
            var distanceFromBottom = bounds.Bottom - 1 - row;
            var insideChunk = row >= bounds.Top && row < bounds.Bottom
                && distanceFromBottom % (ProgressBarRenderer.ChunkThickness + ProgressBarRenderer.ChunkSpaceThickness)
                    < ProgressBarRenderer.ChunkThickness;
            var expected = insideChunk ? SystemColors.Highlight : Color.Magenta;

            Assert.Equal(expected.ToArgb(), bitmap.GetPixel(6, row).ToArgb());
            Assert.Equal(Color.Magenta.ToArgb(), bitmap.GetPixel(3, row).ToArgb());
            Assert.Equal(Color.Magenta.ToArgb(), bitmap.GetPixel(12, row).ToArgb());
        }
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void Changing_the_range_repaints_even_when_the_value_does_not_change(bool changeMaximum)
    {
        using var progress = new ProgressBar
        {
            Size = new Size(104, 24),
            Style = ProgressBarStyle.Continuous,
            Value = 50
        };
        using var before = new Bitmap(progress.Width, progress.Height);
        progress.DrawToBitmap(before, progress.ClientRectangle);
        var invalidations = 0;
        progress.Invalidated += (_, _) => invalidations++;

        if (changeMaximum)
        {
            progress.Maximum = 200;
        }
        else
        {
            progress.Minimum = 40;
        }

        Assert.True(invalidations > 0, "The new range must schedule a repaint of the existing fill.");
        Assert.Equal(50, progress.Value);

        using var after = new Bitmap(progress.Width, progress.Height);
        progress.DrawToBitmap(after, progress.ClientRectangle);
        Assert.NotEqual(before.GetPixel(35, 12).ToArgb(), after.GetPixel(35, 12).ToArgb());
    }

    [Fact]
    public void Increment_clamps_without_wrapping_at_the_integer_limit()
    {
        using var progress = new ProgressBar { Maximum = int.MaxValue, Value = int.MaxValue - 1 };

        progress.Increment(10);

        Assert.Equal(int.MaxValue, progress.Value);
    }
}
