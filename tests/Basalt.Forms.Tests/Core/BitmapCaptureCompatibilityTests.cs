using System.Drawing;
using System.Windows.Forms;
using Avalonia.Headless.XUnit;

namespace Basalt.Forms.Tests.Core;

public class BitmapCaptureCompatibilityTests
{
    [Fact]
    public void Each_bitmap_capture_repaints_the_complete_client_without_invalidating_it()
    {
        using var control = new Control { Size = new Size(40, 20) };
        var clips = new List<Rectangle>();
        var invalidations = 0;
        control.Paint += (_, arguments) => clips.Add(arguments.ClipRectangle);
        control.Invalidated += (_, _) => invalidations++;
        using var bitmap = new Bitmap(40, 20);

        control.DrawToBitmap(bitmap, control.ClientRectangle);
        var invalidationsAfterFirstCapture = invalidations;
        control.DrawToBitmap(bitmap, control.ClientRectangle);

        Assert.Equal([control.ClientRectangle, control.ClientRectangle], clips);
        Assert.Equal(invalidationsAfterFirstCapture, invalidations);
    }

    [AvaloniaFact]
    public void A_focused_empty_edit_box_has_no_caret_in_its_bitmap_capture()
    {
        using var form = new Form();
        var text = new TextBox
        {
            Multiline = true,
            BorderStyle = BorderStyle.None,
            Size = new Size(80, 40),
            BackColor = Color.White,
        };
        form.Controls.Add(text);
        form.Show();
        Assert.True(text.Focus());
        using var bitmap = new Bitmap(text.Width, text.Height);

        text.DrawToBitmap(bitmap, new Rectangle(Point.Empty, text.Size));

        for (var row = 0; row < bitmap.Height; row++)
        {
            for (var column = 0; column < bitmap.Width; column++)
            {
                Assert.Equal(Color.White.ToArgb(), bitmap.GetPixel(column, row).ToArgb());
            }
        }
    }
}
