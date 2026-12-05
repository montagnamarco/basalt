using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Basalt.Core.Localization;
using Basalt.Shell;
using Basalt.Shell.Controls;
using Basalt.Shell.Database;
using Basalt.Shell.Docking;
using Basalt.Shell.ViewModels;
using Dock.Avalonia.Controls;

namespace Basalt.Tests;

/// <summary>
/// View > Reset Layout with documents open: they come back in the new layout, and the window still closes.
///
/// A tab taken out of its strip lost its close template and asked the window's template for the document's
/// view, which the document area already showed: closing the window then threw. The query tab was also
/// lost, unsaved text with it, because only file documents were put back.
/// </summary>
public sealed class ResetLayoutTests
{
    private static void Invoke(MainWindow window, string header)
    {
        var entry = Leaves(window.MenuEntriesForTests()).First(e => e.Header == header);

        if (entry.Action is { } action) action();
        else entry.Command!.Execute(null);
    }

    private static IEnumerable<MenuEntry> Leaves(IReadOnlyList<MenuEntry> entries)
    {
        foreach (var entry in entries)
        {
            if (entry.IsSeparator) continue;

            if (entry.Children is { Count: > 0 } children)
            {
                foreach (var leaf in Leaves(children)) yield return leaf;
            }
            else
            {
                yield return entry;
            }
        }
    }

    /// <summary>The document tabs drawn now, by their titles.</summary>
    private static IReadOnlyList<string> TabTitles(TestWindow host) =>
        [.. host.Window.GetVisualDescendants().OfType<DocumentTabStripItem>()
            .Where(tab => tab.IsEffectivelyVisible)
            .SelectMany(tab => tab.GetVisualDescendants().OfType<TextBlock>())
            .Where(text => text.IsEffectivelyVisible && !string.IsNullOrEmpty(text.Text))
            .Select(text => text.Text!)];

    [AvaloniaFact]
    public async Task ACodeTabSurvivesAResetAndTheWindowStillCloses()
    {
        var file = Path.Combine(Directory.CreateTempSubdirectory("basalt-reset-").FullName, "Module1.vb");
        await File.WriteAllTextAsync(file, "Module Module1\nEnd Module\n");

        var host = new TestWindow();
        await host.SettleAsync(3);
        await ((MainWindowViewModel)host.Window.DataContext!).OpenFileAsync(file);
        await host.SettleAsync(3);

        Invoke(host.Window, Localizer.Get(StringKeys.MenuViewResetLayout));
        await host.SettleAsync(5);

        Assert.Contains("Module1.vb", TabTitles(host));

        // Closing is where the tab, out of its strip, asked for the editor a second time.
        host.Dispose();
        await host.SettleAsync(5);
    }

    [AvaloniaFact]
    public async Task ResetKeepsTheSelectedDesignerAheadOfALaterCodeTab()
    {
        var directory = Directory.CreateTempSubdirectory("basalt-reset-active-");
        try
        {
            var markup = Path.Combine(directory.FullName, "MainWindow.axaml");
            var code = Path.Combine(directory.FullName, "Module1.vb");
            await File.WriteAllTextAsync(markup, """<UserControl xmlns="https://github.com/avaloniaui"><Button Content="Before" /></UserControl>""");
            await File.WriteAllTextAsync(code, "Module Module1\nEnd Module\n");

            using var host = new TestWindow();
            var model = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
            await model.OpenFileAsync(markup, inDesigner: true);
            await model.OpenFileAsync(code);
            await model.OpenFileAsync(markup, inDesigner: true);
            await host.SettleAsync();
            var designer = Assert.IsType<EditorDocumentViewModel>(model.ActiveDocument);
            var session = Assert.IsType<Basalt.Designer.DesignerSession>(model.ActiveDesigner);
            designer.Text = designer.Text.Replace("Before", "Kept after reset", StringComparison.Ordinal);

            Invoke(host.Window, Localizer.Get(StringKeys.MenuViewResetLayout));
            await host.SettleAsync();

            Assert.Same(designer, model.ActiveDocument);
            Assert.True(designer.IsModified);
            Assert.Contains("Module1.vb", TabTitles(host));
            var surface = Assert.Single(host.Window.GetVisualDescendants().OfType<DesignSurface>());
            Assert.Same(model.ActiveDesigner, surface.Session);
            Assert.NotSame(session, surface.Session);
            Assert.Contains(surface.GetVisualDescendants().OfType<Button>(), button => Equals(button.Content, "Kept after reset"));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task ReplacedTabStopsFollowingDocumentTitleChanges()
    {
        var directory = Directory.CreateTempSubdirectory("basalt-reset-tab-lifetime-");
        try
        {
            var file = Path.Combine(directory.FullName, "Module1.vb");
            await File.WriteAllTextAsync(file, "Module Module1\nEnd Module\n");
            using var host = new TestWindow();
            var model = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
            await model.OpenFileAsync(file);
            await host.SettleAsync();
            var previousTab = FileTab();
            var previousTitle = previousTab.Title;

            Invoke(host.Window, Localizer.Get(StringKeys.MenuViewResetLayout));
            await host.SettleAsync();
            var currentTab = FileTab();
            Assert.NotSame(previousTab, currentTab);

            currentTab.Document.Text += "' Unsaved change\n";

            Assert.Equal(currentTab.Document.Title, currentTab.Title);
            Assert.NotEqual(previousTitle, currentTab.Title);
            Assert.Equal(previousTitle, previousTab.Title);

            IdeDocument FileTab() => Assert.IsType<IdeDocument>(
                Assert.Single(host.Window.GetVisualDescendants().OfType<DocumentTabStripItem>(),
                    tab => tab.DataContext is IdeDocument document && document.Document.FilePath == file).DataContext);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task AQueryTabKeepsItsTextThroughAResetAndTheWindowStillCloses()
    {
        var host = new TestWindow();
        await host.SettleAsync(3);

        Invoke(host.Window, Localizer.Get(StringKeys.DbNewQuery));
        await host.SettleAsync(3);

        var query = Assert.IsType<QueryView>(Assert.Single(host.Window.DatabaseDocumentsForTests).View);
        query.Sql = "SELECT 42 AS Answer";
        var title = Assert.Single(host.Window.DatabaseDocumentsForTests).Title!;

        Invoke(host.Window, Localizer.Get(StringKeys.MenuViewResetLayout));
        await host.SettleAsync(5);

        Assert.True(query.IsEffectivelyVisible && query.IsAttachedToVisualTree(), "The query tab is not shown after the reset.");
        Assert.Equal("SELECT 42 AS Answer", query.Sql);
        Assert.Contains(title, TabTitles(host));

        host.Dispose();
        await host.SettleAsync(5);
    }
}
