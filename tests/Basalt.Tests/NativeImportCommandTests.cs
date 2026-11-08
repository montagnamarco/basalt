using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using AvaloniaEdit;
using Basalt.Shell;
using Basalt.Shell.Controls;
using Basalt.Shell.ViewModels;

namespace Basalt.Tests;

public sealed class NativeImportCommandTests
{
    [AvaloniaFact]
    public async Task AddImportCommandOffersReferencedFormsNamespaceForTheUnsavedNativeBuffer()
    {
        var folder = Directory.CreateTempSubdirectory("basalt-native-import-command-").FullName;
        try
        {
            var project = Path.Combine(folder, "Probe.vbproj");
            var path = Path.Combine(folder, "Probe.vb");
            var reference = System.Security.SecurityElement.Escape(typeof(System.Windows.Forms.MessageBox).Assembly.Location);
            await File.WriteAllTextAsync(project,
                "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>"
                + "<ItemGroup><Reference Include=\"System.Windows.Forms\"><HintPath>" + reference
                + "</HintPath></Reference></ItemGroup></Project>");
            const string original = "Public Class Probe\nEnd Class\n";
            const string edited = "Public Class Probe\nPublic Sub Test()\nMessageBox.Show(\"Hello\")\nEnd Sub\nEnd Class\n";
            await File.WriteAllTextAsync(path, original);
            using var host = new TestWindow();
            var model = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
            await model.OpenSolutionAsync(project);
            await model.OpenFileAsync(path);
            await host.SettleAsync();
            var document = Assert.Single(model.OpenDocuments);
            document.Text = edited;
            var code = Assert.Single(host.Window.GetVisualDescendants().OfType<CodeEditor>());
            var text = Assert.Single(code.GetVisualDescendants().OfType<TextEditor>());
            text.CaretOffset = edited.IndexOf("MessageBox", StringComparison.Ordinal) + "MessageBox.Show(\"Hello\")".Length;
            var command = typeof(MainWindow).GetMethod("AddImportAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
            await Assert.IsAssignableFrom<Task>(command.Invoke(host.Window, null));

            var menu = Assert.IsType<ContextMenu>(typeof(CodeEditor)
                .GetField("_smartTagMenu", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(code));
            try
            {
                Assert.Contains(menu.Items.OfType<MenuItem>(), item =>
                    item.Header?.ToString()?.Contains("System.Windows.Forms", StringComparison.Ordinal) == true);
                Assert.Equal(edited, document.Text);
                Assert.Equal(original, await File.ReadAllTextAsync(path));
            }
            finally
            {
                menu.Close();
            }
        }
        finally
        {
            ScratchFolder.Delete(folder);
        }
    }
}
