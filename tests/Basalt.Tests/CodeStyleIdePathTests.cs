using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using AvaloniaEdit;
using Basalt.Core.Settings;
using Basalt.Shell.Controls;
using Basalt.Shell.ViewModels;

namespace Basalt.Tests;

/// <summary>
/// The code style as the IDE itself applies it: a save writes the file rules, Format Document lays out
/// the .editorconfig indentation, and the editor indents by the same width. The services have their
/// own tests; these fail when the shell stops handing the style to them.
/// </summary>
public sealed class CodeStyleIdePathTests : IDisposable
{
    private const string Source = "Class C\nSub M()\nDim x = 1\nEnd Sub\nEnd Class\n";

    private readonly string _root = Directory.CreateTempSubdirectory("basalt-style-ide-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string PathOf(string name) => Path.Combine(_root, name);

    private void WriteEditorConfig(string text) => File.WriteAllText(PathOf(".editorconfig"), text);

    private static async Task<string> SavedAsync(MainWindowViewModel vm, EditorDocumentViewModel document, string typed)
    {
        vm.FormatOnSave = false;
        vm.OpenDocuments.Add(document);
        document.Text = typed;

        await vm.SaveAllAsync();

        return await File.ReadAllTextAsync(document.FilePath);
    }

    [Fact]
    public async Task SavingTrimsAndEndsTheFileAsTheSettingsAsk()
    {
        using var vm = new MainWindowViewModel();
        var settings = new IdeSettings();
        settings.CodeStyle.TrimTrailingWhitespace = true;
        settings.CodeStyle.InsertFinalNewline = true;
        vm.ApplyCodeStyle(settings);

        var path = PathOf("A.vb");
        File.WriteAllText(path, "Module A\nEnd Module\n");

        var saved = await SavedAsync(vm, new EditorDocumentViewModel(path, "Module A\nEnd Module\n"), "Module A   \nEnd Module\t");

        Assert.Equal("Module A\nEnd Module\n", saved);
    }

    [Fact]
    public async Task SavingLeavesTheTextAloneWhenNeitherTheSettingsNorAnEditorConfigAsk()
    {
        using var vm = new MainWindowViewModel();
        vm.ApplyCodeStyle(new IdeSettings());

        var path = PathOf("A.vb");
        File.WriteAllText(path, "Module A\nEnd Module\n");

        var saved = await SavedAsync(vm, new EditorDocumentViewModel(path, "Module A\nEnd Module\n"), "Module A   \nEnd Module");

        Assert.Equal("Module A   \nEnd Module", saved);
    }

    [Fact]
    public async Task AnEditorConfigAboveTheFileDecidesWhatASaveWritesEvenForAFileTheDefaultsDoNotCover()
    {
        WriteEditorConfig("root = true\n[*.md]\ntrim_trailing_whitespace = true\ninsert_final_newline = true\n");

        using var vm = new MainWindowViewModel();
        vm.ApplyCodeStyle(new IdeSettings());

        var notes = PathOf("Notes.md");
        var other = PathOf("Notes.txt");
        File.WriteAllText(notes, "# Title\n");
        File.WriteAllText(other, "# Title\n");

        var savedMarkdown = await SavedAsync(vm, new EditorDocumentViewModel(notes, "# Title\n"), "# Title   \ntext  ");
        var savedText = await SavedAsync(vm, new EditorDocumentViewModel(other, "# Title\n"), "# Title   \ntext  ");

        Assert.Equal("# Title\ntext\n", savedMarkdown);
        Assert.Equal("# Title   \ntext  ", savedText);
    }

    [AvaloniaFact]
    public async Task FormatDocumentLaysOutTheIndentSizeOfTheEditorConfigAboveTheFile()
    {
        WriteEditorConfig("root = true\n[*.vb]\nindent_size = 3\n");

        using var vm = new MainWindowViewModel();
        var settings = new IdeSettings();
        settings.Editor.IndentationSize = 2;
        vm.ApplyCodeStyle(settings);

        var path = PathOf("A.vb");
        File.WriteAllText(path, Source);
        var document = new EditorDocumentViewModel(path, Source);
        vm.OpenDocuments.Add(document);
        vm.ActiveDocument = document;

        await vm.FormatDocumentCommand.ExecuteAsync(null);

        Assert.Equal("Class C\n   Sub M()\n      Dim x = 1\n   End Sub\nEnd Class\n", document.Text);
    }

    [AvaloniaFact]
    public async Task FormatDocumentUsesTheIndentSizeOfSettingsWhereNoEditorConfigSpeaks()
    {
        using var vm = new MainWindowViewModel();
        var settings = new IdeSettings();
        settings.Editor.IndentationSize = 2;
        vm.ApplyCodeStyle(settings);

        var path = PathOf("A.vb");
        File.WriteAllText(path, Source);
        var document = new EditorDocumentViewModel(path, Source);
        vm.OpenDocuments.Add(document);
        vm.ActiveDocument = document;

        await vm.FormatDocumentCommand.ExecuteAsync(null);

        Assert.Equal("Class C\n  Sub M()\n    Dim x = 1\n  End Sub\nEnd Class\n", document.Text);
    }

    private static async Task<bool> BecomesAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);

        while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(20);

        return condition();
    }

    [AvaloniaFact]
    public async Task TheEditorIndentsByTheWidthAndWithTheCharacterTheEditorConfigGives()
    {
        WriteEditorConfig("root = true\n[*.vb]\nindent_size = 3\nindent_style = tab\n");

        using var vm = new MainWindowViewModel();
        var code = new CodeEditor(new EditorDocumentViewModel(PathOf("A.vb"), Source), vm) { AutoFormatWhileTyping = false };
        var window = new Window { Content = code, Width = 700, Height = 500 };

        try
        {
            window.Show();
            window.UpdateLayout();
            var editor = code.GetVisualDescendants().OfType<TextEditor>().Single();

            var settings = new IdeSettings();
            settings.Editor.IndentationSize = 8;
            settings.Editor.ConvertTabsToSpaces = true;
            code.ApplySettings(settings);

            Assert.True(
                await BecomesAsync(() => editor.Options.IndentationSize == 3 && !editor.Options.ConvertTabsToSpaces),
                $"The editor kept size {editor.Options.IndentationSize}, spaces {editor.Options.ConvertTabsToSpaces}.");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task AFileNoEditorConfigSpeaksForKeepsTheIndentationOfSettings()
    {
        using var vm = new MainWindowViewModel();
        var code = new CodeEditor(new EditorDocumentViewModel(PathOf("A.vb"), Source), vm) { AutoFormatWhileTyping = false };
        var window = new Window { Content = code, Width = 700, Height = 500 };

        try
        {
            window.Show();
            window.UpdateLayout();
            var editor = code.GetVisualDescendants().OfType<TextEditor>().Single();

            var settings = new IdeSettings();
            settings.Editor.IndentationSize = 8;
            code.ApplySettings(settings);
            await Task.Delay(300);

            Assert.Equal(8, editor.Options.IndentationSize);
            Assert.True(editor.Options.ConvertTabsToSpaces);
        }
        finally
        {
            window.Close();
        }
    }
}
