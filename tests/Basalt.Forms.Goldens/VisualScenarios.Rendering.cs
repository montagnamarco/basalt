using System.Drawing;
using System.Drawing.Imaging;
using System.Windows.Forms;

namespace Basalt.Forms.Goldens;

public static partial class VisualScenarios
{
    private sealed class VisualHostForm : Form
    {
        internal void ShowKeyboardCuesForCapture()
        {
            // A scheduled desktop task and a headless host can inherit different last-input states.
            var message = Message.Create(Handle, 0x127, (IntPtr)(2 | 3 << 16), IntPtr.Zero);
            WndProc(ref message);
        }
    }

    /// <summary>Renders a scenario under the same shown-form conditions for both sides of the oracle.</summary>
    internal static Bitmap RenderHosted(Scenario scenario)
    {
        var bitmap = new Bitmap(scenario.Size.Width, scenario.Size.Height, PixelFormat.Format32bppArgb);

        try
        {
            using var host = new VisualHostForm
            {
                AutoScaleMode = AutoScaleMode.None,
                FormBorderStyle = FormBorderStyle.None,
                ShowInTaskbar = false,
                ClientSize = scenario.Size,
            };
            var control = scenario.Create();
            control.Location = Point.Empty;
            try
            {
                host.Controls.Add(control);
            }
            catch
            {
                control.Dispose();
                throw;
            }

            host.Show();
            Application.DoEvents();
            host.ShowKeyboardCuesForCapture();
            control.DrawToBitmap(bitmap, new Rectangle(Point.Empty, scenario.Size));
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }
}
