using System.Runtime.Loader;
using System.Text;
using Avalonia.Headless.XUnit;
using Basalt.Workspace;
using Forms = System.Windows.Forms;

namespace Basalt.Tests;

[Collection(WindowsDesktopCollection.Name)]
public sealed class WindowsDesktopFormRuntimeTests
{
    [AvaloniaFact]
    public void LoadPermitsClicksOnVisibleEnabledButtons()
    {
        using var form = new Forms.Form();
        using var command = new Forms.Button();
        using var hiddenCommand = new Forms.Button { Visible = false };
        using var disabledCommand = new Forms.Button { Enabled = false };
        form.Controls.AddRange([command, hiddenCommand, disabledCommand]);
        var clicks = new List<Forms.Control>();
        command.Click += (_, _) => clicks.Add(command);
        hiddenCommand.Click += (_, _) => clicks.Add(hiddenCommand);
        disabledCommand.Click += (_, _) => clicks.Add(disabledCommand);
        form.Load += (_, _) =>
        {
            command.PerformClick();
            hiddenCommand.PerformClick();
            disabledCommand.PerformClick();
        };

        command.PerformClick();
        Assert.Empty(clicks);
        form.Show();

        Assert.Same(command, Assert.Single(clicks));
        form.Close();
    }

    [AvaloniaFact]
    public async Task FormattingUtilityRunsItsOriginalForm()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows uses the real WinForms runtime.");
        WindowsDesktopSamples.RequireSources();

        using var copy = WindowsDesktopSamples.CopyFixture("formatting-utility");
        var projectPath = Path.Combine(copy.Root, WindowsDesktopSamples.Projects["formatting-utility"]);
        var projectDirectory = Path.GetDirectoryName(projectPath)!;
        var sourcePaths = new[]
        {
            projectPath,
            Path.Combine(projectDirectory, "Form1.vb"),
            Path.Combine(projectDirectory, "Form1.Designer.vb")
        }.Concat(Directory.GetFiles(projectDirectory, "*.resx", SearchOption.AllDirectories));
        var originalBytes = sourcePaths.ToDictionary(path => path, File.ReadAllBytes);

        var builder = new MsBuildBuildService();
        var output = new StringBuilder();
        builder.OutputReceived += (_, line) =>
        {
            lock (output)
                output.AppendLine(line);
        };
        var build = await Task.Run(() => builder.BuildAsync(projectPath));
        Assert.True(build.Succeeded, output.ToString());

        var assemblyPath = Assert.IsType<string>(build.OutputAssemblyPath);
        var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(assemblyPath));
        var formType = assembly.GetType("Formatter.Form1");
        Assert.NotNull(formType);
        using var form = Assert.IsAssignableFrom<Forms.Form>(Activator.CreateInstance(formType));
        try
        {
            form.Show();

            var cultureNames = FindControl<Forms.ComboBox>(form, "CultureNames");
            var value = FindControl<Forms.TextBox>(form, "Value");
            var formatStrings = FindControl<Forms.ComboBox>(form, "FormatStrings");
            var okButton = FindControl<Forms.Button>(form, "OKButton");
            var result = FindControl<Forms.TextBox>(form, "Result");

            cultureNames.SelectedItem = "en-US";
            Assert.Equal("en-US", cultureNames.SelectedItem);
            value.Text = "1234";
            formatStrings.Text = "N2";
            Assert.Equal("N2", formatStrings.Text);
            Assert.True(okButton.Enabled);
            okButton.PerformClick();
            Assert.Equal("1,234.00", result.Text);
        }
        finally
        {
            form.Close();
        }

        foreach (var (path, bytes) in originalBytes)
            Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    private static T FindControl<T>(Forms.Form form, string name) where T : Forms.Control
    {
        var control = Assert.Single(form.Controls.Find(name, searchAllChildren: true));
        return Assert.IsType<T>(control);
    }
}
