using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Avalonia.Interactivity;
using AvaloniaEdit;
using Basalt.Shell;
using Basalt.Shell.Controls;
using Basalt.Shell.ViewModels;

namespace Basalt.Tests;

public sealed class CodeCleanupIdeTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("basalt-cleanup-ide-").FullName;

    private const string Source =
        "Imports System.Text\n"
        + "Imports System.IO\n"
        + "Public Class Probe\n"
        + "Private filePath As String\n"
        + "Public Function Name() As String\n"
        + "Return Path.GetFileName(filePath)   \n"
        + "End Function\n"
        + "End Class";

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private async Task<(TestWindow Host, string FilePath)> OpenAsync(
        string fileName = "Program.vb", string? source = null, bool inDesigner = false)
    {
        var filePath = Path.Combine(_root, fileName);

        await File.WriteAllTextAsync(Path.Combine(_root, "Probe.vbproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Library</OutputType>
                <TargetFramework>net10.0</TargetFramework>
                <RootNamespace></RootNamespace>
              </PropertyGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(filePath, source ?? Source);

        var host = new TestWindow(Path.Combine(_root, "Probe.vbproj"));
        var viewModel = (MainWindowViewModel)host.Window.DataContext!;

        await host.SettleAsync(10);
        await viewModel.OpenFileAsync(filePath, inDesigner);
        await host.SettleAsync(5);

        return (host, filePath);
    }

    private static async Task<RefactoringPreviewDialog> WaitForPreviewAsync(TestWindow host)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var dialog = host.Window.OwnedWindows.OfType<RefactoringPreviewDialog>().FirstOrDefault();

            if (dialog is not null)
            {
                return dialog;
            }

            await host.SettleAsync(1);
        }

        throw new InvalidOperationException("Clean Up Document did not open its preview.");
    }

    private static void ClickApply(RefactoringPreviewDialog dialog)
    {
        var button = dialog.GetVisualDescendants()
            .OfType<Button>()
            .Single(candidate => candidate.IsDefault);

        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    [AvaloniaFact]
    public async Task CleanupAppliesAsOneUndoableEditorChange()
    {
        var (host, filePath) = await OpenAsync();
        using var _ = host;

        var viewModel = (MainWindowViewModel)host.Window.DataContext!;
        var document = viewModel.OpenDocuments.Single(candidate => candidate.FilePath == filePath);
        var editor = host.Window.CodeEditorForTests(filePath)!
            .GetVisualDescendants()
            .OfType<TextEditor>()
            .Single();

        var cleanup = host.Window.CleanUpDocumentAsync();
        var preview = await WaitForPreviewAsync(host);
        ClickApply(preview);
        await cleanup;

        Assert.DoesNotContain("Imports System.Text", editor.Document.Text, StringComparison.Ordinal);
        Assert.Equal(editor.Document.Text, document.Text);

        editor.Undo();

        Assert.Equal(Source, editor.Document.Text);
        Assert.Equal(Source, document.Text);
    }

    [AvaloniaFact]
    public async Task CleanupDoesNotOverwriteTextChangedWhileThePreviewIsOpen()
    {
        var (host, filePath) = await OpenAsync();
        using var _ = host;

        var viewModel = (MainWindowViewModel)host.Window.DataContext!;
        var document = viewModel.OpenDocuments.Single(candidate => candidate.FilePath == filePath);
        var changed = Source.Replace("Class Probe", "Class NewProbe", StringComparison.Ordinal);

        var cleanup = host.Window.CleanUpDocumentAsync();
        var preview = await WaitForPreviewAsync(host);
        document.Text = changed;
        ClickApply(preview);
        await cleanup;

        Assert.Equal(changed, document.Text);
        Assert.Contains("NewProbe", host.Window.CurrentEditorForTests()!.Document.Text, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public async Task CleanupCanPreviewTheCodeHalfOfAFormsDesignerDocument()
    {
        const string designerSource = """
            Imports System.Text
            Imports System.IO
            Partial Class MainForm
                Inherits System.Windows.Forms.Form
                Private filePath As String
                Private Function GetName() As String
                    Return Path.GetFileName(filePath)
                End Function
            End Class
            """;

        var (host, filePath) = await OpenAsync("MainForm.Designer.vb", designerSource, inDesigner: true);
        using var _ = host;

        var designerHost = host.Window.GetVisualDescendants().OfType<DesignerHost>().Single();
        designerHost.ShowText();
        await host.SettleAsync(2);

        Assert.False(designerHost.ShowingDesigner);
        Assert.NotNull(host.Window.CurrentEditorForTests());

        var cleanup = host.Window.CleanUpDocumentAsync();
        var preview = await WaitForPreviewAsync(host);
        Assert.True(preview.GetVisualDescendants()
            .OfType<TextBlock>()
            .Any(textBlock => textBlock.Text?.Contains("Imports System.IO", StringComparison.Ordinal) == true));
        ClickCancel(preview);
        await cleanup;

        var viewModel = (MainWindowViewModel)host.Window.DataContext!;
        var document = viewModel.OpenDocuments.Single(candidate => candidate.FilePath == filePath);
        Assert.Equal(designerSource, document.Text);
    }

    private static void ClickCancel(RefactoringPreviewDialog dialog)
    {
        var button = dialog.GetVisualDescendants()
            .OfType<Button>()
            .Single(candidate => candidate.IsCancel);

        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }
}
