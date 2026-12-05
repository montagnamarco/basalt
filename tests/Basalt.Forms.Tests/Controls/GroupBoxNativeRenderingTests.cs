using System.Drawing;
using System.Windows.Forms;

namespace Basalt.Forms.Tests.Controls;

public class GroupBoxNativeRenderingTests
{
    [Fact]
    public void An_empty_caption_still_leaves_half_a_font_line_above_the_frame()
    {
        using var font = new Font("Microsoft Sans Serif", 8.25f);
        using var group = new GroupBox { Font = font, Size = new Size(140, 80), BackColor = SystemColors.Control };
        using var bitmap = new Bitmap(group.Width, group.Height);

        group.DrawToBitmap(bitmap, group.ClientRectangle);

        var face = OperatingSystem.IsWindows() ? SystemColors.Control : Color.FromArgb(240, 240, 240);
        Assert.Equal(face.ToArgb(), bitmap.GetPixel(0, 0).ToArgb());
        Assert.Equal(SystemColors.ControlDark.ToArgb(), bitmap.GetPixel(0, font.Height / 2 - 1).ToArgb());
        Assert.Equal(SystemColors.ControlLightLight.ToArgb(), bitmap.GetPixel(1, font.Height / 2).ToArgb());
        Assert.Equal(SystemColors.ControlDark.ToArgb(), bitmap.GetPixel(group.Width - 2, group.Height - 2).ToArgb());
        Assert.Equal(SystemColors.ControlLightLight.ToArgb(), bitmap.GetPixel(group.Width - 1, group.Height - 1).ToArgb());
    }

    [Fact]
    public void An_empty_caption_uses_the_custom_back_color_for_its_classic_frame_shades()
    {
        using var font = new Font("Microsoft Sans Serif", 8.25f);
        using var group = new GroupBox
        {
            Font = font,
            Size = new Size(140, 80),
            BackColor = Color.FromArgb(64, 128, 192)
        };
        using var bitmap = new Bitmap(group.Width, group.Height);

        group.DrawToBitmap(bitmap, group.ClientRectangle);

        var frameTop = font.Height / 2;
        Assert.Equal(Color.FromArgb(43, 85, 128).ToArgb(), bitmap.GetPixel(2, frameTop - 1).ToArgb());
        Assert.Equal(Color.FromArgb(159, 191, 223).ToArgb(), bitmap.GetPixel(2, frameTop).ToArgb());
    }

    [Fact]
    public void An_empty_caption_uses_native_integer_rounding_for_black_and_gray_shades()
    {
        AssertFrameShades(Color.Black, Color.Black, Color.FromArgb(127, 127, 127));
        AssertFrameShades(Color.FromArgb(128, 128, 128), Color.FromArgb(85, 85, 85), Color.FromArgb(191, 191, 191));
    }

    private static void AssertFrameShades(Color backColor, Color dark, Color light)
    {
        using var font = new Font("Microsoft Sans Serif", 8.25f);
        using var group = new GroupBox { Font = font, Size = new Size(140, 80), BackColor = backColor };
        using var bitmap = new Bitmap(group.Width, group.Height);

        group.DrawToBitmap(bitmap, group.ClientRectangle);

        var frameTop = font.Height / 2;
        Assert.Equal(dark.ToArgb(), bitmap.GetPixel(2, frameTop - 1).ToArgb());
        Assert.Equal(light.ToArgb(), bitmap.GetPixel(2, frameTop).ToArgb());
    }
}
