using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using AvaloniaEdit;
using Basalt.Extensibility;
using Basalt.Shell.ViewModels;

namespace Basalt.Tests;

/// <summary>
/// A language the editor's own extension list does not name colours itself: its provider declares the built-in
/// definition it wants, and the editor applies it.
/// </summary>
public sealed class PluginHighlightingTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("basalt-plugin-highlight-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>A language shipped outside the IDE, with a file extension the editor knows nothing about.</summary>
    private sealed class SampleLanguage : ILanguageProvider
    {
        public LanguageIdentity Identity { get; } = new("sample", "Sample", [".sample"]);

        public ICompletionProvider? Completion => null;
        public IDiagnosticProvider? Diagnostics => null;
        public ISyntaxHighlightProvider? Highlighting { get; } = new JavaHighlighting();
        public INavigationProvider? Navigation => null;
        public IFormattingProvider? Formatting => null;
        public ICompilerBackend? Compiler => null;
    }

    private sealed class JavaHighlighting : ISyntaxHighlightProvider
    {
        public string? BuiltInDefinitionName => "Java";
    }

    [AvaloniaFact]
    public async Task AFileOfAPluginLanguageOpensWithTheDefinitionItsProviderDeclares()
    {
        var path = Path.Combine(_root, "game.sample");
        await File.WriteAllTextAsync(path, "class Game { }\n");

        using var host = new TestWindow();
        var viewModel = (MainWindowViewModel)host.Window.DataContext!;
        viewModel.Languages.Register(new SampleLanguage());

        await viewModel.OpenFileAsync(path);
        await host.SettleAsync(5);

        var editor = host.Window.CodeEditorForTests(path);
        Assert.NotNull(editor);
        var text = editor!.GetVisualDescendants().OfType<TextEditor>().Single();
        Assert.Equal("Java", text.SyntaxHighlighting?.Name);
    }

    [AvaloniaFact]
    public async Task AFileNoLanguageClaimsOpensWithoutAColouringDefinition()
    {
        var path = Path.Combine(_root, "notes.sample");
        await File.WriteAllTextAsync(path, "class Game { }\n");

        using var host = new TestWindow();
        var viewModel = (MainWindowViewModel)host.Window.DataContext!;

        await viewModel.OpenFileAsync(path);
        await host.SettleAsync(5);

        var text = host.Window.CodeEditorForTests(path)!.GetVisualDescendants().OfType<TextEditor>().Single();
        Assert.Null(text.SyntaxHighlighting);
    }
}
