using System.Drawing;
using System.Drawing.Imaging;
using System.Windows.Forms;
using Avalonia.Headless.XUnit;

namespace Basalt.Forms.Tests.ToolStrips;

public class BindingNavigatorImageCompatibilityTests
{
    [AvaloniaFact]
    public void Standard_items_have_distinct_rasterized_images_owned_by_the_navigator()
    {
        var source = new BindingSource { DataSource = new List<string> { "one", "two" } };
        var navigator = new BindingNavigator(true) { BindingSource = source, Size = new Size(420, 32) };
        var standardButtons = new[]
        {
            navigator.MoveFirstItem!,
            navigator.MovePreviousItem!,
            navigator.MoveNextItem!,
            navigator.MoveLastItem!,
            navigator.AddNewItem!,
            navigator.DeleteItem!
        };

        var images = standardButtons.Select(button => Assert.IsType<Bitmap>(button.Image)).ToArray();
        var pixelSignatures = images.Select(GetPixelSignature).ToArray();

        Assert.Equal(6, pixelSignatures.Distinct(StringComparer.Ordinal).Count());

        navigator.PerformLayout();
        using var raster = new Bitmap(navigator.Width, navigator.Height, PixelFormat.Format32bppArgb);
        navigator.DrawToBitmap(raster, new Rectangle(Point.Empty, navigator.Size));

        var nextItem = navigator.MoveNextItem!;
        var imageBounds = Rectangle.Inflate(nextItem.Bounds, -4, -4);
        Assert.True(CountDarkPixels(raster, imageBounds) > 0);

        navigator.Dispose();

        foreach (var image in images)
        {
            Assert.Throws<ArgumentException>(() => image.GetPixel(0, 0));
        }
    }

    private static string GetPixelSignature(Bitmap bitmap)
    {
        var pixels = new char[bitmap.Width * bitmap.Height];
        var pixelIndex = 0;

        for (var row = 0; row < bitmap.Height; row++)
        {
            for (var column = 0; column < bitmap.Width; column++)
            {
                var pixel = bitmap.GetPixel(column, row);
                pixels[pixelIndex++] = pixel.A > 0 ? '#' : '.';
            }
        }

        return new string(pixels);
    }

    private static int CountDarkPixels(Bitmap bitmap, Rectangle bounds)
    {
        var darkPixelCount = 0;

        for (var row = Math.Max(0, bounds.Top); row < Math.Min(bitmap.Height, bounds.Bottom); row++)
        {
            for (var column = Math.Max(0, bounds.Left); column < Math.Min(bitmap.Width, bounds.Right); column++)
            {
                var pixel = bitmap.GetPixel(column, row);
                if (pixel.A > 100 && pixel.R < 100 && pixel.G < 100 && pixel.B < 100) darkPixelCount++;
            }
        }

        return darkPixelCount;
    }
}
