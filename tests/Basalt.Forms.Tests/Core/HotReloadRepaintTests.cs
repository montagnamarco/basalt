using System.Drawing;
using System.Reflection;
using System.Reflection.Metadata;
using System.Windows.Forms;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;

namespace Basalt.Forms.Tests.Core;

/// <summary>
/// After Hot Reload changes a running program's code, the open forms paint again, so an edited Paint handler
/// shows its new output. The handler is reached as the Hot Reload agent reaches it: through the assembly's
/// MetadataUpdateHandler attribute, from a thread that is not the UI thread.
/// </summary>
public class HotReloadRepaintTests
{
    [AvaloniaFact]
    public void An_update_repaints_the_controls_of_an_open_form()
    {
        using var form = new Form { ClientSize = new Size(200, 120) };
        var child = new Control { Bounds = new Rectangle(10, 10, 50, 30), Parent = form };
        var paintColor = Color.Red;
        var childPaints = 0;
        child.Paint += (_, arguments) =>
        {
            childPaints++;
            using var brush = new SolidBrush(paintColor);
            arguments.Graphics.FillRectangle(brush, child.ClientRectangle);
        };
        form.Show();

        AssertRenderedColor(form, Color.Red);
        childPaints = 0;
        var childInvalidations = 0;
        child.Invalidated += (_, _) => childInvalidations++;
        paintColor = Color.Blue;

        var updateApplication = UpdateApplicationOfTheFormsAssembly();
        Task.Run(() => updateApplication.Invoke(null, [null])).Wait();
        Application.DoEvents();

        Assert.True(childInvalidations > 0, "the child was not invalidated after the update");
        AssertRenderedColor(form, Color.Blue);
        Assert.True(childPaints > 0, "the child was not painted again after the update");
    }

    private static void AssertRenderedColor(Form form, Color expected)
    {
        // Draining dispatcher jobs does not advance the headless render clock.
        // Capture a frame to verify what the user sees after invalidation.
        using var frame = form.Host!.CaptureRenderedFrame()!;
        using var buffer = frame.Lock();
        var scale = buffer.Size.Width / (double)form.ClientSize.Width;
        var pixelColumn = (int)(20 * scale);
        var pixelRow = (int)(20 * scale);

        unsafe
        {
            var pixel = (byte*)buffer.Address + pixelRow * buffer.RowBytes + pixelColumn * 4;
            var actual = buffer.Format == Avalonia.Platform.PixelFormat.Rgba8888
                ? Color.FromArgb(pixel[3], pixel[0], pixel[1], pixel[2])
                : Color.FromArgb(pixel[3], pixel[2], pixel[1], pixel[0]);

            Assert.Equal(expected.ToArgb(), actual.ToArgb());
        }
    }

    private static MethodInfo UpdateApplicationOfTheFormsAssembly()
    {
        var handler = Assert.Single(typeof(Form).Assembly.GetCustomAttributes<MetadataUpdateHandlerAttribute>());

        var method = handler.HandlerType.GetMethod(
            "UpdateApplication",
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);

        return Assert.IsAssignableFrom<MethodInfo>(method);
    }
}
