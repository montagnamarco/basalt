using System.Drawing;

namespace System.Windows.Forms;

internal static class BindingNavigatorImages
{
    private const int ImageSize = 16;

    internal static Bitmap[] CreateStandardImages() =>
    [
        CreateArrow(pointingRight: false, hasEndBar: true),
        CreateArrow(pointingRight: false, hasEndBar: false),
        CreateArrow(pointingRight: true, hasEndBar: false),
        CreateArrow(pointingRight: true, hasEndBar: true),
        CreateAddImage(),
        CreateDeleteImage()
    ];

    private static Bitmap CreateArrow(bool pointingRight, bool hasEndBar)
    {
        var image = new Bitmap(ImageSize, ImageSize);
        using var graphics = Graphics.FromImage(image);
        graphics.Clear(Color.Transparent);

        Point[] triangle;
        if (pointingRight)
        {
            triangle = hasEndBar
                ? [new Point(3, 2), new Point(3, 14), new Point(11, 8)]
                : [new Point(3, 2), new Point(3, 14), new Point(13, 8)];
        }
        else
        {
            triangle = hasEndBar
                ? [new Point(13, 2), new Point(13, 14), new Point(5, 8)]
                : [new Point(13, 2), new Point(13, 14), new Point(3, 8)];
        }

        graphics.FillPolygon(Brushes.Black, triangle);

        if (hasEndBar)
        {
            var barX = pointingRight ? 13 : 2;
            graphics.FillRectangle(Brushes.Black, barX, 2, 2, 12);
        }

        return image;
    }

    private static Bitmap CreateAddImage()
    {
        var image = new Bitmap(ImageSize, ImageSize);
        using var graphics = Graphics.FromImage(image);
        graphics.Clear(Color.Transparent);
        graphics.FillRectangle(Brushes.Black, 7, 2, 2, 12);
        graphics.FillRectangle(Brushes.Black, 2, 7, 12, 2);

        return image;
    }

    private static Bitmap CreateDeleteImage()
    {
        var image = new Bitmap(ImageSize, ImageSize);
        using var graphics = Graphics.FromImage(image);
        graphics.Clear(Color.Transparent);

        using var pen = new Pen(Color.Black, 2);
        graphics.DrawLine(pen, 3, 3, 13, 13);
        graphics.DrawLine(pen, 13, 3, 3, 13);

        return image;
    }
}
