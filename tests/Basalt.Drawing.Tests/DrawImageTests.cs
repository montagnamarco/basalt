using System.Drawing;
using System.Drawing.Drawing2D;

namespace Basalt.Drawing.Tests;

/// <summary>
/// Where the pixels of an image land: copied one for one at its own size,
/// scaled to a rectangle, or mapped onto a parallelogram.
/// </summary>
public class DrawImageTests
{
    private static readonly Color[,] Source =
    {
        { Color.Red, Color.Lime, Color.Blue },
        { Color.Yellow, Color.Cyan, Color.Magenta },
    };

    /// <summary>
    /// The case every button with an icon depends on: at its own size and on
    /// whole pixels, every pixel arrives unchanged, not blended with its
    /// neighbour by the pixel-grid shift.
    /// </summary>
    [Fact]
    public void At_its_own_size_an_image_is_copied_pixel_for_pixel()
    {
        using var image = MakeSource();
        using var target = new Bitmap(8, 6);

        using (var graphics = Graphics.FromImage(target))
        {
            graphics.DrawImage(image, 2, 1);
        }

        AssertCopied(target, 2, 1, mirrored: false);
        Assert.Equal(0, target.GetPixel(1, 1).A);
        Assert.Equal(0, target.GetPixel(5, 1).A);
        Assert.Equal(0, target.GetPixel(2, 3).A);
    }

    [Fact]
    public void An_image_keeps_its_physical_size_at_another_resolution()
    {
        using var image = MakeSource();
        using var target = new Bitmap(10, 6);
        image.SetResolution(48, 48);

        using (var graphics = Graphics.FromImage(target))
        {
            graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
            graphics.DrawImage(image, 0, 0);
        }

        // At half of 96 dpi the native renderer samples at twice the size.
        Assert.Equal(Color.Cyan.ToArgb(), target.GetPixel(1, 1).ToArgb());
        Assert.Equal(Color.Lime.ToArgb(), target.GetPixel(2, 0).ToArgb());
        Assert.Equal(Color.Magenta.ToArgb(), target.GetPixel(4, 2).ToArgb());
        Assert.Equal(0, target.GetPixel(5, 3).A);
        Assert.Equal(0, target.GetPixel(6, 0).A);
    }

    [Fact]
    public void Drawn_into_a_rectangle_an_image_uses_native_nearest_sampling()
    {
        using var image = MakeSource();
        using var target = new Bitmap(6, 4);

        using (var graphics = Graphics.FromImage(target))
        {
            graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
            graphics.DrawImage(image, new Rectangle(0, 0, 6, 4));
        }

        for (var y = 0; y < 4; y++)
        {
            for (var x = 0; x < 6; x++)
            {
                var sourceX = (x + 1) / 2;
                var sourceY = (y + 1) / 2;
                var expected = 0;

                if (sourceX < 3 && sourceY < 2)
                {
                    expected = Source[sourceY, sourceX].ToArgb();
                }

                Assert.Equal(expected, target.GetPixel(x, y).ToArgb());
            }
        }
    }

    [Fact]
    public void Three_points_map_the_image_onto_a_parallelogram_with_half_pixel_sampling()
    {
        using var image = MakeSource();
        using var target = new Bitmap(5, 4);

        using (var graphics = Graphics.FromImage(target))
        {
            graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
            graphics.PixelOffsetMode = PixelOffsetMode.Half;

            // Upper-left on the right and upper-right on the left: a mirror image.
            graphics.DrawImage(image, new[] { new PointF(4, 1), new PointF(1, 1), new PointF(4, 3) });
        }

        AssertCopied(target, 1, 1, mirrored: true);
    }

    [Fact]
    public void The_default_pixel_offset_samples_integer_coordinates_in_a_mirror()
    {
        using var image = MakeSource();
        using var target = new Bitmap(5, 4);
        using var graphics = Graphics.FromImage(target);
        graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
        graphics.DrawImage(image, new[] { new PointF(4, 1), new PointF(1, 1), new PointF(4, 3) });

        for (var row = 0; row < target.Height; row++)
        {
            for (var column = 0; column < target.Width; column++)
            {
                var inside = row is 1 or 2 && column is 2 or 3;
                var expected = inside ? Source[row - 1, 4 - column].ToArgb() : 0;
                Assert.Equal(expected, target.GetPixel(column, row).ToArgb());
            }
        }
    }

    /// <summary>
    /// The lower-left point slants the image: each row starts further right
    /// by the slope, here a pixel and a half per row.
    /// </summary>
    [Fact]
    public void A_lower_left_point_to_the_right_slants_the_image()
    {
        using var image = MakeSource();
        using var target = new Bitmap(8, 3);

        using (var graphics = Graphics.FromImage(target))
        {
            graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
            graphics.DrawImage(image, new[] { new PointF(1, 0), new PointF(4, 0), new PointF(4, 2) });
        }

        Assert.Equal(Color.Red.ToArgb(), target.GetPixel(1, 0).ToArgb());
        Assert.Equal(Color.Lime.ToArgb(), target.GetPixel(2, 0).ToArgb());
        Assert.Equal(Color.Blue.ToArgb(), target.GetPixel(3, 0).ToArgb());
        Assert.Equal(Color.Cyan.ToArgb(), target.GetPixel(3, 1).ToArgb());
        Assert.Equal(Color.Magenta.ToArgb(), target.GetPixel(4, 1).ToArgb());
        Assert.Equal(0, target.GetPixel(2, 1).A);
        Assert.Equal(0, target.GetPixel(5, 1).A);
    }

    [Fact]
    public void A_part_of_the_image_can_be_drawn_into_a_rectangle()
    {
        using var image = MakeSource();
        using var target = new Bitmap(4, 4);

        using (var graphics = Graphics.FromImage(target))
        {
            graphics.DrawImage(image, new Rectangle(1, 1, 2, 1), new Rectangle(1, 1, 2, 1), GraphicsUnit.Pixel);
        }

        Assert.Equal(Color.Cyan.ToArgb(), target.GetPixel(1, 1).ToArgb());
        Assert.Equal(Color.Magenta.ToArgb(), target.GetPixel(2, 1).ToArgb());
        Assert.Equal(0, target.GetPixel(0, 1).A);
        Assert.Equal(0, target.GetPixel(1, 0).A);
    }

    [Fact]
    public void Unscaled_and_clipped_stops_at_the_rectangle()
    {
        using var image = MakeSource();
        using var target = new Bitmap(6, 4);

        using (var graphics = Graphics.FromImage(target))
        {
            graphics.DrawImageUnscaledAndClipped(image, new Rectangle(1, 1, 2, 5));
        }

        Assert.Equal(Color.Red.ToArgb(), target.GetPixel(1, 1).ToArgb());
        Assert.Equal(Color.Lime.ToArgb(), target.GetPixel(2, 1).ToArgb());
        Assert.Equal(Color.Cyan.ToArgb(), target.GetPixel(2, 2).ToArgb());
        Assert.Equal(0, target.GetPixel(3, 1).A);
    }

    [Fact]
    public void An_image_obeys_the_transform_and_the_clip()
    {
        using var image = MakeSource();
        using var target = new Bitmap(8, 6);

        using (var graphics = Graphics.FromImage(target))
        {
            graphics.SetClip(new Rectangle(0, 0, 5, 6));
            graphics.TranslateTransform(3, 2);
            graphics.DrawImage(image, 0, 0);
        }

        Assert.Equal(Color.Red.ToArgb(), target.GetPixel(3, 2).ToArgb());
        Assert.Equal(Color.Lime.ToArgb(), target.GetPixel(4, 2).ToArgb());

        // Column 5 is outside the clip.
        Assert.Equal(0, target.GetPixel(5, 2).A);
    }

    [Fact]
    public void Destination_points_must_be_three()
    {
        using var image = MakeSource();
        using var target = new Bitmap(4, 4);
        using var graphics = Graphics.FromImage(target);

        Assert.Throws<ArgumentException>(() => graphics.DrawImage(image, new[] { new PointF(0, 0), new PointF(1, 0) }));
        Assert.Throws<NotImplementedException>(() => graphics.DrawImage(image, new[] { new PointF(0, 0), new PointF(1, 0), new PointF(0, 1), new PointF(1, 1) }));
        Assert.Throws<ArgumentNullException>(() => graphics.DrawImage(null!, 0, 0));
        Assert.Throws<ArgumentException>(() => graphics.DrawImage(image, new Rectangle(0, 0, 2, 2), new Rectangle(0, 0, 0, 1), GraphicsUnit.Pixel));
    }

    /// <summary>
    /// The colour matrix of ImageAttributes reaches the drawing: one that
    /// swaps red and blue turns the red pixel blue.
    /// </summary>
    [Fact]
    public void Image_attributes_adjust_the_colours_of_the_drawn_image()
    {
        using var image = MakeSource();
        using var target = new Bitmap(3, 2);
        using var attributes = new System.Drawing.Imaging.ImageAttributes();
        attributes.SetColorMatrix(new System.Drawing.Imaging.ColorMatrix(
        [
            [0, 0, 1, 0, 0],
            [0, 1, 0, 0, 0],
            [1, 0, 0, 0, 0],
            [0, 0, 0, 1, 0],
            [0, 0, 0, 0, 1],
        ]));

        using (var graphics = Graphics.FromImage(target))
        {
            graphics.DrawImage(image, new Rectangle(0, 0, 3, 2), 0, 0, 3, 2, GraphicsUnit.Pixel, attributes);
        }

        Assert.Equal(Color.Blue.ToArgb(), target.GetPixel(0, 0).ToArgb());
        Assert.Equal(Color.Red.ToArgb(), target.GetPixel(2, 0).ToArgb());
        Assert.Equal(Color.Lime.ToArgb(), target.GetPixel(1, 0).ToArgb());
    }

    [Fact]
    public void A_colour_key_makes_its_colour_transparent()
    {
        using var image = MakeSource();
        using var target = new Bitmap(3, 2);
        using var attributes = new System.Drawing.Imaging.ImageAttributes();
        attributes.SetColorKey(Color.Lime, Color.Lime);

        using (var graphics = Graphics.FromImage(target))
        {
            graphics.DrawImage(image, new Rectangle(0, 0, 3, 2), 0, 0, 3, 2, GraphicsUnit.Pixel, attributes);
        }

        Assert.Equal(0, target.GetPixel(1, 0).A);
        Assert.Equal(Color.Red.ToArgb(), target.GetPixel(0, 0).ToArgb());
    }

    [Fact]
    public void An_abort_callback_that_answers_true_stops_the_drawing()
    {
        using var image = MakeSource();
        using var target = new Bitmap(3, 2);
        var asked = 0;

        using (var graphics = Graphics.FromImage(target))
        {
            graphics.DrawImage(image, new Rectangle(0, 0, 3, 2), 0, 0, 3, 2, GraphicsUnit.Pixel, null, _ => ++asked > 0);
        }

        Assert.Equal(1, asked);
        Assert.Equal(0, target.GetPixel(0, 0).A);
    }

    [Theory]
    [InlineData(System.Drawing.Drawing2D.WrapMode.Tile, "Red")]
    [InlineData(System.Drawing.Drawing2D.WrapMode.TileFlipX, "Blue")]
    public void A_source_reaching_past_the_image_wraps_as_ImageAttributes_says(System.Drawing.Drawing2D.WrapMode mode, string fourthColumn)
    {
        using var image = MakeSource();
        using var target = new Bitmap(6, 2);
        using var attributes = new System.Drawing.Imaging.ImageAttributes();
        attributes.SetWrapMode(mode);

        using (var graphics = Graphics.FromImage(target))
        {
            graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
            graphics.DrawImage(image, new Rectangle(0, 0, 6, 2), 0, 0, 6, 2, GraphicsUnit.Pixel, attributes);
        }

        Assert.Equal(Color.FromName(fourthColumn).ToArgb(), target.GetPixel(3, 0).ToArgb());
    }

    [Fact]
    public void Without_a_wrap_mode_nothing_is_drawn_past_the_image()
    {
        using var image = MakeSource();
        using var target = new Bitmap(6, 2);

        using (var graphics = Graphics.FromImage(target))
        {
            graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
            graphics.DrawImage(image, new Rectangle(0, 0, 6, 2), 0, 0, 6, 2, GraphicsUnit.Pixel);
        }

        Assert.Equal(Color.Red.ToArgb(), target.GetPixel(0, 0).ToArgb());
        Assert.Equal(0, target.GetPixel(4, 0).A);
    }

    private static Bitmap MakeSource()
    {
        var image = new Bitmap(3, 2);

        for (var y = 0; y < 2; y++)
        {
            for (var x = 0; x < 3; x++)
            {
                image.SetPixel(x, y, Source[y, x]);
            }
        }

        return image;
    }

    private static void AssertCopied(Bitmap target, int left, int top, bool mirrored)
    {
        for (var y = 0; y < 2; y++)
        {
            for (var x = 0; x < 3; x++)
            {
                var expected = Source[y, mirrored ? 2 - x : x];
                Assert.Equal(expected.ToArgb(), target.GetPixel(left + x, top + y).ToArgb());
            }
        }
    }
}
