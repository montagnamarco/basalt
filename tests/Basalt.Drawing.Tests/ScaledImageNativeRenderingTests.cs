using System.Drawing;
using System.Drawing.Drawing2D;

namespace Basalt.Drawing.Tests;

public class ScaledImageNativeRenderingTests
{
    [Fact]
    public void Default_scaling_interpolates_from_pixel_centers_and_fades_at_image_edges()
    {
        using var image = MakeChecker();
        using var target = new Bitmap(12, 8);

        using (var graphics = Graphics.FromImage(target))
        {
            graphics.DrawImage(image, new Rectangle(0, 0, 12, 8));
        }

        Assert.Equal(Color.Black.ToArgb(), target.GetPixel(0, 0).ToArgb());
        Assert.Equal(Color.FromArgb(255, 85, 85, 85).ToArgb(), target.GetPixel(1, 0).ToArgb());
        Assert.Equal(Color.FromArgb(255, 170, 170, 170).ToArgb(), target.GetPixel(2, 0).ToArgb());
        Assert.Equal(Color.White.ToArgb(), target.GetPixel(3, 0).ToArgb());
        Assert.Equal(170, target.GetPixel(10, 0).A);
        Assert.Equal(85, target.GetPixel(11, 0).A);
        Assert.Equal(191, target.GetPixel(0, 6).A);
        Assert.Equal(96, target.GetPixel(0, 7).A);
    }

    [Fact]
    public void Nearest_scaling_samples_pixel_centers_and_stops_at_image_edges()
    {
        using var image = MakeChecker();
        using var target = new Bitmap(12, 8);

        using (var graphics = Graphics.FromImage(target))
        {
            graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
            graphics.DrawImage(image, new Rectangle(0, 0, 12, 8));
        }

        int[] sourceColumns = [0, 0, 1, 1, 1, 2, 2, 2, 3, 3, 3, -1];
        int[] sourceRows = [0, 0, 1, 1, 2, 2, 2, -1];

        for (var y = 0; y < sourceRows.Length; y++)
        {
            for (var x = 0; x < sourceColumns.Length; x++)
            {
                var sourceX = sourceColumns[x];
                var sourceY = sourceRows[y];
                var expected = 0;

                if (sourceX >= 0 && sourceY >= 0)
                {
                    expected = (sourceX + sourceY) % 2 == 0 ? Color.Black.ToArgb() : Color.White.ToArgb();
                }

                Assert.Equal(expected, target.GetPixel(x, y).ToArgb());
            }
        }
    }

    private static Bitmap MakeChecker()
    {
        var image = new Bitmap(4, 3);

        for (var y = 0; y < image.Height; y++)
        {
            for (var x = 0; x < image.Width; x++)
            {
                image.SetPixel(x, y, (x + y) % 2 == 0 ? Color.Black : Color.White);
            }
        }

        return image;
    }
}
