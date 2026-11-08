using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using AvaloniaEdit;
using Basalt.Shell;
using Basalt.Shell.Controls;
using Basalt.Shell.ViewModels;

namespace Basalt.Tests;

[Collection(WindowsDesktopCollection.Name)]
public sealed class BareMessageBoxJourneyTests
{
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TypingOnlyMessageBoxAndClickingTheBulbOffersAnUndoableFormsImport(bool openProject)
    {
        var folder = Directory.CreateTempSubdirectory("basalt-bare-messagebox-journey-").FullName;
        try
        {
            var path = Path.Combine(folder, "Probe.vb");
            await File.WriteAllTextAsync(path, "");
            using var host = new TestWindow();
            var model = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
            if (openProject)
            {
                var project = Path.Combine(folder, "Probe.vbproj");
                if (!OperatingSystem.IsWindows()) WindowsDesktopSamples.RequireSources();
                await File.WriteAllTextAsync(project,
                    "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0-windows</TargetFramework>"
                    + "<UseWindowsForms>true</UseWindowsForms></PropertyGroup>"
                    + "<ItemGroup><Import Remove=\"System.Windows.Forms\" /></ItemGroup></Project>");
                await model.OpenSolutionAsync(project);
            }

            await model.OpenFileAsync(path);
            await host.SettleAsync();
            var code = host.Window.CodeEditorForTests(path)!;
            var editor = code.GetVisualDescendants().OfType<TextEditor>().Single();
            editor.TextArea.Focus();
            host.Window.KeyTextInput("MessageBox");
            await WaitUntilAsync(host, () => code.SmartTagMargin.IsVisible);
            Assert.Equal("MessageBox", editor.Text);

            var raster = Raster.Of(host.Window);
            Assert.True(raster.Contains(Raster.BoundsIn(code.SmartTagMargin, host.Window), Color.FromRgb(255, 205, 55)));
            var bulb = code.SmartTagMargin.TranslatePoint(new Point(9, 6), host.Window)!.Value;
            host.Window.MouseDown(bulb, MouseButton.Left);
            host.Window.MouseUp(bulb, MouseButton.Left);
            await WaitUntilAsync(host, () => code.SmartTagMargin.ContextMenu?.IsOpen == true);

            var menu = code.SmartTagMargin.ContextMenu!;
            var import = Assert.Single(menu.Items.OfType<MenuItem>(), item =>
                item.Header?.ToString() == "Imports System.Windows.Forms");
            import.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await WaitUntilAsync(host, () => host.Window.OwnedWindows.OfType<RefactoringPreviewDialog>().Any());
            var preview = host.Window.OwnedWindows.OfType<RefactoringPreviewDialog>().Single();
            preview.GetVisualDescendants().OfType<Button>().Single(button => button.IsDefault)
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntilAsync(host, () => editor.Text.Contains("Imports System.Windows.Forms", StringComparison.Ordinal));
            Assert.Equal(editor.Text, Assert.Single(model.OpenDocuments).Text);
            Assert.Equal("", await File.ReadAllTextAsync(path));

            editor.Undo();
            Assert.Equal("MessageBox", editor.Text);
            menu.Close();
        }
        finally
        {
            ScratchFolder.Delete(folder);
        }
    }

    private static async Task WaitUntilAsync(TestWindow host, Func<bool> condition)
    {
        for (var attempt = 0; attempt < 300; attempt++)
        {
            if (condition()) return;
            await host.SettleAsync(1);
        }

        Assert.True(condition(), "The typed identifier did not reach the expected smart-tag state.");
    }
}
