using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using SkiaSharp;

namespace Basalt.Drawing.Tests;

public class ScaledImageNativeRenderingTests
{
    [Fact]
    public void Bilinear_scaling_exports_the_Windows_transparent_edge_as_straight_alpha()
    {
        using var source = new Bitmap(10, 10);
        for (var row = 0; row < source.Height; row++)
        {
            for (var column = 0; column < source.Width; column++)
                source.SetPixel(column, row, Color.FromArgb(38 + row * 21, 21, 122, 245));
        }

        using var target = new Bitmap(23, 71);
        using (var graphics = Graphics.FromImage(target))
            graphics.DrawImage(source, new Rectangle(0, 0, target.Width, target.Height));

        using var stream = new MemoryStream();
        target.Save(stream, ImageFormat.Png);
        stream.Position = 0;
        using var decoded = SKBitmap.Decode(stream,
            new SKImageInfo(target.Width, target.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul));

        Assert.Equal(new SKColor(26, 120, 254, 19), decoded.GetPixel(22, 2));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Bilinear_scaling_matches_Windows_edge_pixels(bool recorded)
    {
        using var source = new Bitmap(10, 10);
        using (var graphics = Graphics.FromImage(source))
            graphics.Clear(Color.Blue);

        using var target = new Bitmap(60, 40);
        using (var background = Graphics.FromImage(target))
            background.Clear(Color.White);
        if (recorded)
        {
            using var recorder = new SKPictureRecorder();
            var recordingCanvas = recorder.BeginRecording(SKRect.Create(60, 40));
            using (var recording = Graphics.FromCanvas(recordingCanvas))
                recording.DrawImage(source, new Rectangle(0, 0, 60, 40));

            using var picture = recorder.EndRecording();
            using var targetCanvas = new SKCanvas(target.Pixels);
            targetCanvas.DrawPicture(picture);
        }
        else
        {
            using var graphics = Graphics.FromImage(target);
            graphics.DrawImage(source, new Rectangle(0, 0, 60, 40));
        }

        Assert.Equal(Color.FromArgb(42, 42, 255).ToArgb(), target.GetPixel(55, 0).ToArgb());
        Assert.Equal(Color.FromArgb(127, 127, 255).ToArgb(), target.GetPixel(57, 0).ToArgb());
        Assert.Equal(Color.Blue.ToArgb(), target.GetPixel(54, 0).ToArgb());
    }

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
