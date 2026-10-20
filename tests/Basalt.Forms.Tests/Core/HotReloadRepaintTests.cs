using System.Reflection;
using System.Reflection.Metadata;
using System.Windows.Forms;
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
        using var form = new Form { Size = new System.Drawing.Size(200, 120) };
        var child = new Control { Bounds = new System.Drawing.Rectangle(10, 10, 50, 30), Parent = form };
        var childPaints = 0;
        child.Paint += (_, _) => childPaints++;
        form.Show();
        Application.DoEvents();
        childPaints = 0;

        var updateApplication = UpdateApplicationOfTheFormsAssembly();
        Task.Run(() => updateApplication.Invoke(null, [null])).Wait();
        Application.DoEvents();

        Assert.True(childPaints > 0, "the child was not painted again after the update");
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
