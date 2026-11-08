using System.Drawing;
using System.Drawing.Drawing2D;

namespace Basalt.Drawing.Tests;

public sealed class LinearGradientNativeRenderingTests
{
    [Fact]
    public void ForwardDiagonalUsesBothDimensionsOfTheRectangle()
    {
        using var bitmap = new Bitmap(40, 20);
        using (var graphics = Graphics.FromImage(bitmap))
        using (var brush = new LinearGradientBrush(new Rectangle(0, 0, 40, 20),
            Color.Red, Color.Blue, LinearGradientMode.ForwardDiagonal))
        {
            graphics.FillRectangle(brush, 0, 0, 40, 20);
        }

        Assert.Equal(Color.FromArgb(255, 223, 0, 32).ToArgb(), bitmap.GetPixel(10, 0).ToArgb());
        Assert.Equal(Color.FromArgb(255, 223, 0, 32).ToArgb(), bitmap.GetPixel(0, 5).ToArgb());
        Assert.Equal(Color.FromArgb(255, 128, 0, 128).ToArgb(), bitmap.GetPixel(20, 10).ToArgb());
    }
}
