using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using AvaloniaEdit;
using Basalt.Core.Localization;
using Basalt.Shell.Controls;
using Basalt.Shell.ViewModels;

namespace Basalt.Tests;

[Collection(SettingsFileCollection.Name)]
public sealed class EditorToolbarHistoryTests : IDisposable
{
    private const string OriginalText = "Module Program\nEnd Module\n";
    private const string AddedText = "' An editor change\n";
    private readonly string _directory = Directory.CreateTempSubdirectory("basalt-toolbar-history-").FullName;
    private readonly string? _previousSettings = Environment.GetEnvironmentVariable("BASALT_SETTINGS");

    public EditorToolbarHistoryTests() =>
        Environment.SetEnvironmentVariable("BASALT_SETTINGS", Path.Combine(_directory, "settings.json"));

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ToolbarUsesTheCodeEditorsUndoAndRedoHistory(bool redo)
    {
        var path = Path.Combine(_directory, "Program.vb");
        await File.WriteAllTextAsync(path, OriginalText);
        using var host = new TestWindow();
        var viewModel = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
        await viewModel.OpenFileAsync(path);
        await host.SettleAsync();
        var codeEditor = Assert.Single(host.Window.GetVisualDescendants().OfType<CodeEditor>());
        var editor = Assert.Single(codeEditor.GetVisualDescendants().OfType<TextEditor>());
        editor.TextArea.Focus();
        editor.Document.Insert(editor.Document.TextLength, AddedText);
        Assert.Equal(OriginalText + AddedText, viewModel.ActiveDocument!.Text);

        if (redo)
        {
            editor.Undo();
            Assert.Equal(OriginalText, viewModel.ActiveDocument.Text);
        }

        var toolbar = Assert.Single(host.Window.GetVisualDescendants().OfType<IdeToolbar>());
        var tooltip = Localizer.Get(redo ? StringKeys.MenuEditRedo : StringKeys.MenuEditUndo);
        var button = Assert.Single(toolbar.GetVisualDescendants().OfType<Button>(),
            candidate => Equals(ToolTip.GetTip(candidate), tooltip));
        var position = button.TranslatePoint(
            new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), host.Window);
        Assert.NotNull(position);
        host.Window.MouseDown(position.Value, MouseButton.Left);
        host.Window.MouseUp(position.Value, MouseButton.Left);
        await host.SettleAsync(1);

        Assert.Equal(redo ? OriginalText + AddedText : OriginalText, viewModel.ActiveDocument.Text);
        Assert.Equal(redo, viewModel.ActiveDocument.IsModified);
        Assert.Equal(OriginalText, await File.ReadAllTextAsync(path));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("BASALT_SETTINGS", _previousSettings);
        WindowsDesktopSamples.DeleteQuietly(_directory);
    }
}
