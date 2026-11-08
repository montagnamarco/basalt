using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using AvaloniaEdit;
using Basalt.Shell.Controls;
using Basalt.Shell.ViewModels;
using Basalt.Workspace.Search;

namespace Basalt.Tests;

public sealed class MetadataNavigationJourneyTests
{
    [AvaloniaFact]
    public async Task FrameworkDefinitionsOpenAsReadOnlyAndCannotBeEditedOrSaved()
    {
        using var shell = new MainWindowViewModel();
        const string source = "Module Probe\nSub Main()\nSystem.Console.WriteLine(42)\nEnd Sub\nEnd Module";
        var target = await shell.GoToDefinitionAsync(
            "Probe.vb", source, source.IndexOf("WriteLine", StringComparison.Ordinal));
        Assert.NotNull(target);

        var recordedAsRecent = false;
        shell.Opened += (_, _) => recordedAsRecent = true;
        await shell.OpenFileAsync(target.Value.FilePath);
        var document = Assert.IsType<EditorDocumentViewModel>(shell.ActiveDocument);
        var original = document.Text;
        var editor = new CodeEditor(document, shell);
        var window = new Window { Content = editor };
        window.Show();

        try
        {
            var textEditor = editor.GetVisualDescendants().OfType<TextEditor>().Single();
            Assert.True(document.IsReadOnly);
            Assert.True(textEditor.IsReadOnly);
            Assert.False(recordedAsRecent);

            editor.TypeForTests("Changed");
            CodeEditorLineCommands.DuplicateLine(textEditor);
            EditorFindBar.ApplyAsOneEdit(textEditor, [new TextReplacement(0, original.Length, "Changed by replace")]);
            textEditor.Select(0, original.Length);
            await editor.FormatSelectionAsync();
            await editor.FormatCurrentLineAsync();
            document.Text = "Changed by a command";
            await shell.FormatDocumentCommand.ExecuteAsync(null);
            await shell.SaveCommand.ExecuteAsync(null);
            await document.SaveAsync();

            Assert.Equal(original, document.Text);
            Assert.Equal(original, editor.TextForTests);
            Assert.False(document.IsModified);
            Assert.Equal(original, await File.ReadAllTextAsync(document.FilePath));
            Assert.DoesNotContain(document.FilePath, shell.CaptureSession().OpenFiles);
            Assert.Null(shell.CaptureSession().ActiveFile);
        }
        finally
        {
            window.Close();
        }
    }
}
