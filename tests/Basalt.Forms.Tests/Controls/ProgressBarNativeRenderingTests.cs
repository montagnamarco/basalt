using System.Drawing;
using System.Windows.Forms;
using Avalonia.Headless.XUnit;

namespace Basalt.Forms.Tests.Controls;

public class ProgressBarNativeRenderingTests
{
    [AvaloniaTheory]
    [InlineData(0)]
    [InlineData(50)]
    [InlineData(100)]
    public void Classic_blocks_match_native_foreground_and_chunk_positions(int value)
    {
        using var progress = new ProgressBar
        {
            Size = new Size(120, 23),
            Value = value,
            ForeColor = SystemColors.ControlText,
            VisualStylesOverride = false
        };
        using var bitmap = new Bitmap(progress.Width, progress.Height);

        progress.DrawToBitmap(bitmap, progress.ClientRectangle);

        var interiorLeft = 2;
        var interiorRight = progress.Width - 3;
        var interiorWidth = interiorRight - interiorLeft;
        var filledWidth = interiorWidth * value / 100;
        var fillEnd = interiorLeft + filledWidth;
        var chunkWidth = (progress.Height - 4) * 2 / 3;
        var chunkStep = chunkWidth + 2;
        var centerY = progress.Height / 2;

        for (var x = interiorLeft; x < interiorRight; x++)
        {
            var chunkStart = interiorLeft + (x - interiorLeft) / chunkStep * chunkStep;
            var isFilled = chunkStart < fillEnd && (x - interiorLeft) % chunkStep < chunkWidth;
            var expected = isFilled ? progress.ForeColor.ToArgb() : ClassicRasterColors.Face;

            Assert.Equal(expected, bitmap.GetPixel(x, centerY).ToArgb());
        }
    }
}
