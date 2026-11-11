using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Basalt.Core.Localization;
using Basalt.Shell.Controls;
using Basalt.Shell.ViewModels;
using Basalt.Workspace;
using Forms = System.Windows.Forms;

namespace Basalt.Tests;

public sealed class WinFormsTabSmartTagTests
{
    [AvaloniaFact]
    public async Task AddTabSelectsNewPageAndIsOneUndoableCompilableEdit()
    {
        await RunAsync(WinFormsDesignerTabNavigationTests.Source, async (view, surface, document) =>
        {
            surface.Select(surface.RootForm!.Controls[0]);
            var add = OpenTask(view, "Add Tab");
            Click(add);
            await WaitUntilAsync(() => view.IsEnabled && surface.SelectedControl is Forms.TabPage);

            var page = Assert.IsType<Forms.TabPage>(surface.SelectedControl);
            var tabs = Assert.IsType<Forms.TabControl>(page.Parent);
            Assert.Equal(3, tabs.TabPages.Count);
            Assert.Same(page, tabs.SelectedTab);
            Assert.Equal("TabPage1", page.Name);
            WinFormsCompilationAssert.AssertCompiles(document.Text);

            var afterAdd = document.Text;
            Click(add);
            await WaitUntilAsync(() => view.IsEnabled);
            Assert.Equal(afterAdd, document.Text);

            ClickHistory(view, StringKeys.MenuEditUndo);
            await WaitUntilAsync(() => document.Text == WinFormsDesignerTabNavigationTests.Source);
            ClickHistory(view, StringKeys.MenuEditRedo);
            await WaitUntilAsync(() => document.Text == afterAdd);
            Assert.Equal(3, Assert.IsType<Forms.TabControl>(surface.RootForm!.Controls[0]).TabPages.Count);
        });
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemoveTabDeletesItsChildrenAndUndoRestoresExactSource(bool removeLastPage)
    {
        var source = new WinFormsDesignerDocument(WinFormsDesignerTabNavigationTests.Source)
            .AddControl("NestedButton", "Global.System.Windows.Forms.Button", "SecondPage");
        if (removeLastPage) source = new WinFormsDesignerDocument(source).RemoveControl("FirstPage");

        const string companionSource = """
            Partial Class TabForm
                Private Sub SharedHandler(sender As Object, e As System.EventArgs) Handles NestedButton.Click, Me.Load
                    System.Console.WriteLine("Keep handler body")
                End Sub
            End Class
            """;
        var code = new EditorDocumentViewModel("TabForm.vb", companionSource);
        await RunAsync(source, async (view, surface, document) =>
        {
            var tabs = Assert.IsType<Forms.TabControl>(surface.RootForm!.Controls[0]);
            var originalPageCount = tabs.TabPages.Count;
            tabs.SelectedIndex = originalPageCount - 1;
            surface.Select(tabs);
            Click(OpenTask(view, "Remove Tab"));
            await WaitUntilAsync(() => view.IsEnabled && document.Text != source);

            Assert.Equal(originalPageCount - 1,
                Assert.IsType<Forms.TabControl>(surface.RootForm!.Controls[0]).TabPages.Count);
            Assert.DoesNotContain("SecondPage", document.Text);
            Assert.DoesNotContain("NestedButton", document.Text);
            Assert.Empty(WinFormsEventHandlers.Read(code.Text, "TabForm", "NestedButton"));
            Assert.Contains("Handles Me.Load", code.Text);
            Assert.Contains("Keep handler body", code.Text);
            WinFormsCompilationAssert.AssertCompiles(document.Text, code.Text);
            var removedDesigner = document.Text;
            var removedCode = code.Text;

            ClickHistory(view, StringKeys.MenuEditUndo);
            await WaitUntilAsync(() => document.Text == source);
            Assert.Equal(companionSource, code.Text);
            Assert.Equal(originalPageCount,
                Assert.IsType<Forms.TabControl>(surface.RootForm!.Controls[0]).TabPages.Count);

            ClickHistory(view, StringKeys.MenuEditRedo);
            await WaitUntilAsync(() => document.Text == removedDesigner);
            Assert.Equal(removedCode, code.Text);
        }, code);
    }

    [AvaloniaFact]
    public async Task RemoveTaskFromAnEarlierPageSelectionDoesNotDeleteAnotherPage()
    {
        await RunAsync(WinFormsDesignerTabNavigationTests.Source, async (view, surface, document) =>
        {
            var tabs = Assert.IsType<Forms.TabControl>(surface.RootForm!.Controls[0]);
            tabs.SelectedIndex = 1;
            surface.Select(tabs);
            var remove = OpenTask(view, "Remove Tab");
            tabs.SelectedIndex = 0;

            Click(remove);
            await WaitUntilAsync(() => view.IsEnabled);

            Assert.Equal(WinFormsDesignerTabNavigationTests.Source, document.Text);
            Assert.Equal(2, tabs.TabPages.Count);
        });
    }

    [AvaloniaFact]
    public async Task EmptyTabControlDisablesRemovalAndCanAddItsFirstPage()
    {
        var withoutFirstPage = new WinFormsDesignerDocument(WinFormsDesignerTabNavigationTests.Source)
            .RemoveControl("FirstPage");
        var source = new WinFormsDesignerDocument(withoutFirstPage).RemoveControl("SecondPage");
        await RunAsync(source, async (view, surface, document) =>
        {
            surface.Select(surface.RootForm!.Controls[0]);
            Assert.False(OpenTask(view, "Remove Tab").IsEnabled);
            Click(FindTask(view, "Add Tab"));
            await WaitUntilAsync(() => view.IsEnabled && surface.SelectedControl is Forms.TabPage);

            var page = Assert.IsType<Forms.TabPage>(surface.SelectedControl);
            Assert.Single(Assert.IsType<Forms.TabControl>(page.Parent).TabPages);
            WinFormsCompilationAssert.AssertCompiles(document.Text);
        });
    }

    private static async Task RunAsync(string source,
        Func<WinFormsDesignerView, WinFormsDesignSurface, EditorDocumentViewModel, Task> action,
        EditorDocumentViewModel? companion = null)
    {
        var document = new EditorDocumentViewModel("TabForm.Designer.vb", source, true);
        using var view = new WinFormsDesignerView(document,
            findCode: path => companion?.FilePath == path ? companion : null,
            getCode: companion is null ? null : _ => Task.FromResult(companion));
        var window = new Window { Content = view, Width = 1100, Height = 700 };
        window.Show();

        try
        {
            var surface = Assert.Single(view.GetVisualDescendants().OfType<WinFormsDesignSurface>());
            await WaitUntilAsync(() => surface.RootForm is not null);
            await action(view, surface, document);
        }
        finally
        {
            window.Close();
        }
    }

    private static Button OpenTask(WinFormsDesignerView view, string text)
    {
        var glyph = Assert.Single(view.GetVisualDescendants().OfType<Button>(),
            button => button.Name == "WinFormsSmartTagGlyphButton");
        Click(glyph);
        return FindTask(view, text);
    }

    private static Button FindTask(WinFormsDesignerView view, string text) =>
        Assert.Single(view.GetVisualDescendants().OfType<Button>(), button => Equals(button.Content, text));

    private static void ClickHistory(WinFormsDesignerView view, string key) =>
        Click(FindTask(view, Localizer.Get(key)));

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition())
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10, timeout.Token);
        }
    }
}
