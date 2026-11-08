using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using AvaloniaEdit;
using AvaloniaEdit.Rendering;
using Basalt.Core.Settings;
using Basalt.Shell.Controls;
using Basalt.Shell.ViewModels;

namespace Basalt.Tests;

public sealed class VisualBasicSemanticHighlightingTests
{
    private const string Source = "Public Class Counter\n"
        + "    Public Function Increment(value As Integer) As Integer\n"
        + "        Return value + 1\n"
        + "    End Function\n"
        + "End Class\n";

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UserTypesAndMethodsHaveSemanticColorsInTheRenderedEditor(bool dark)
    {
        using var shell = new MainWindowViewModel();
        var document = new EditorDocumentViewModel("Counter.vb", Source, true);
        var editor = new CodeEditor(document, shell);
        var settings = new IdeSettings();
        settings.Appearance.Theme = dark ? AppTheme.Dark : AppTheme.Light;
        editor.ApplySettings(settings);
        var window = new Window
        {
            Content = editor,
            Width = 800,
            Height = 260,
            RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light
        };
        window.Show();
        try
        {
            await editor.SemanticRefreshForTests;
            window.UpdateLayout();
            var text = editor.GetVisualDescendants().OfType<TextEditor>().Single();
            var raster = Raster.Of(window);
            var typeColor = Color.Parse(dark ? "#4EC9B0" : "#267F99");
            var methodColor = Color.Parse(dark ? "#DCDCAA" : "#795E26");

            Assert.True(raster.Contains(TokenArea(window, text, "Counter"), typeColor),
                "The declared VB type is still painted as plain text.");
            Assert.True(raster.Contains(TokenArea(window, text, "Increment"), methodColor),
                "The declared VB method is still painted as plain text.");

            text.TextArea.SelectionForeground = Brushes.White;
            text.TextArea.SelectionBrush = Brushes.DarkBlue;
            text.Select(Source.IndexOf("Counter", StringComparison.Ordinal), "Counter".Length);
            var selected = Raster.Of(window);
            Assert.True(selected.Contains(TokenArea(window, text, "Counter"), Colors.White),
                "Semantic colors must preserve the selected text foreground.");
        }
        finally
        {
            window.Close();
        }
    }

    private static PixelRect TokenArea(Window window, TextEditor editor, string token)
    {
        var offset = editor.Text.IndexOf(token, StringComparison.Ordinal);
        var first = editor.Document.GetLocation(offset);
        var last = editor.Document.GetLocation(offset + token.Length);
        var view = editor.TextArea.TextView;
        var start = view.GetVisualPosition(new TextViewPosition(first.Line, first.Column), VisualYPosition.LineTop);
        var end = view.GetVisualPosition(new TextViewPosition(last.Line, last.Column), VisualYPosition.LineBottom);
        var topLeft = view.TranslatePoint(start, window)!.Value;
        var bottomRight = view.TranslatePoint(end, window)!.Value;

        return new PixelRect((int)Math.Floor(topLeft.X), (int)Math.Floor(topLeft.Y),
            (int)Math.Ceiling(bottomRight.X - topLeft.X), (int)Math.Ceiling(bottomRight.Y - topLeft.Y));
    }

    [AvaloniaFact]
    public async Task FollowingTheSystemUpdatesAnAlreadyOpenEditorsNameColors()
    {
        using var shell = new MainWindowViewModel();
        var editor = new CodeEditor(new EditorDocumentViewModel("Counter.vb", Source, true), shell);
        var settings = new IdeSettings();
        settings.Appearance.Theme = AppTheme.System;
        editor.ApplySettings(settings);
        var window = new Window
        {
            Content = editor,
            Width = 800,
            Height = 260,
            RequestedThemeVariant = ThemeVariant.Light
        };
        window.Show();
        try
        {
            await editor.SemanticRefreshForTests;
            window.RequestedThemeVariant = ThemeVariant.Dark;
            window.UpdateLayout();
            var text = editor.GetVisualDescendants().OfType<TextEditor>().Single();

            Assert.True(Raster.Of(window).Contains(TokenArea(window, text, "Counter"), Color.Parse("#4EC9B0")),
                "The open editor kept its light syntax palette after the theme changed.");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task RenamingTheOpenDocumentInstallsAndRemovesVisualBasicColors()
    {
        using var shell = new MainWindowViewModel();
        var document = new EditorDocumentViewModel("Counter.txt", Source, true);
        var editor = new CodeEditor(document, shell);
        var settings = new IdeSettings();
        settings.Appearance.Theme = AppTheme.Dark;
        editor.ApplySettings(settings);
        var window = new Window
        {
            Content = editor, Width = 800, Height = 260, RequestedThemeVariant = ThemeVariant.Dark
        };
        window.Show();
        try
        {
            var text = editor.GetVisualDescendants().OfType<TextEditor>().Single();
            document.Retarget("Counter.vb");
            await editor.SemanticRefreshForTests;
            window.UpdateLayout();

            Assert.True(Raster.Of(window).Contains(TokenArea(window, text, "Counter"), Color.Parse("#4EC9B0")),
                "Renaming the existing buffer to .vb did not install VB name colors.");

            document.Retarget("Counter.txt");

            Assert.DoesNotContain(text.TextArea.TextView.LineTransformers, transformer => transformer is VisualBasicNameColorizer);
            Assert.Null(text.SyntaxHighlighting);
        }
        finally
        {
            window.Close();
        }
    }
}
