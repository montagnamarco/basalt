using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using SkiaSharp;

namespace Basalt.Drawing.Tests;

public class RecordedImageTests
{
    [Fact]
    public void DrawCachedBitmap_survives_picture_recording_and_replay()
    {
        using var source = new Bitmap(8, 8);
        using (var graphics = Graphics.FromImage(source)) graphics.Clear(Color.Lime);

        using var recorder = new SKPictureRecorder();
        var recordingCanvas = recorder.BeginRecording(new SKRect(0, 0, 20, 20));
        using (var graphics = Graphics.FromCanvas(recordingCanvas))
        {
            using var cached = new CachedBitmap(source, graphics);
            graphics.DrawCachedBitmap(cached, 3, 3);
        }

        using var picture = recorder.EndRecording();
        using var surface = new SKBitmap(20, 20);
        using (var canvas = new SKCanvas(surface)) canvas.DrawPicture(picture);

        var pixel = surface.GetPixel(6, 6);
        Assert.True(pixel.Green > 180 && pixel.Red < 100 && pixel.Blue < 100, $"Recorded pixel: {pixel}");
    }

    [Fact]
    public void DrawImage_survives_picture_recording_and_replay()
    {
        var source = new Bitmap(8, 8);
        using (var graphics = Graphics.FromImage(source)) graphics.Clear(Color.Lime);

        using var recorder = new SKPictureRecorder();
        var recordingCanvas = recorder.BeginRecording(new SKRect(0, 0, 20, 20));
        using (var graphics = Graphics.FromCanvas(recordingCanvas)) graphics.DrawImage(source, 3, 3, 8, 8);
        source.Dispose();

        using var picture = recorder.EndRecording();
        using var surface = new SKBitmap(20, 20);
        using (var canvas = new SKCanvas(surface)) canvas.DrawPicture(picture);

        var pixel = surface.GetPixel(6, 6);
        Assert.True(pixel.Green > 180 && pixel.Red < 100 && pixel.Blue < 100, $"Recorded pixel: {pixel}");
    }

    [Fact]
    public void A_sheared_image_keeps_its_coverage_when_a_recording_is_scaled()
    {
        var source = new Bitmap(3, 2);
        source.SetPixel(0, 0, Color.Red);
        source.SetPixel(1, 0, Color.Lime);
        source.SetPixel(2, 0, Color.Blue);
        source.SetPixel(0, 1, Color.Yellow);
        source.SetPixel(1, 1, Color.Cyan);
        source.SetPixel(2, 1, Color.Magenta);

        using var recorder = new SKPictureRecorder();
        var recordingCanvas = recorder.BeginRecording(new SKRect(0, 0, 10, 10));

        using (var graphics = Graphics.FromCanvas(recordingCanvas))
        {
            graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
            graphics.DrawImage(source, new[] { new PointF(1, 0), new PointF(4, 0), new PointF(4, 2) });
        }

        source.Dispose();

        using var picture = recorder.EndRecording();
        using var surface = new SKBitmap(20, 20);

        using (var canvas = new SKCanvas(surface))
        {
            canvas.Scale(2);
            canvas.DrawPicture(picture);
        }

        Assert.Equal(SKColors.Blue, surface.GetPixel(8, 1));
    }
}
