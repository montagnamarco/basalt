using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Basalt.Extensibility;
using Basalt.Shell;

namespace Basalt.Tests;

public sealed class NavigationDialogKeyboardTests
{
    [AvaloniaFact]
    public void QueryBoxesHaveAccessibleNames()
    {
        var fileDialog = new GoToFileDialog([new FileChoice("Main.vb", "/Main.vb", "")]);
        var symbolDialog = new GoToSymbolDialog(
            [new SymbolChoice("Main", SymbolKind.Module, "/Main.vb", 1)],
            "Go to Symbol");

        Assert.Equal(
            fileDialog.QueryBoxForTests.PlaceholderText,
            AutomationProperties.GetName(fileDialog.QueryBoxForTests));
        Assert.Equal(
            symbolDialog.QueryBoxForTests.PlaceholderText,
            AutomationProperties.GetName(symbolDialog.QueryBoxForTests));
    }

    [AvaloniaFact]
    public async Task EnterInTheFileResultsAcceptsTheSelectedFile()
    {
        var owner = ShowOwner();
        try
        {
            var file = new FileChoice("Main.vb", "/Main.vb", "");
            var dialog = new GoToFileDialog([file]);
            var result = dialog.ShowDialog<FileChoice?>(owner);
            Dispatcher.UIThread.RunJobs();

            FocusResults(dialog, dialog.QueryBoxForTests);
            Press(dialog, Key.Enter);

            Assert.False(dialog.IsVisible);
            Assert.Equal(file, await result);
        }
        finally
        {
            foreach (var openDialog in owner.OwnedWindows.Where(dialog => dialog.IsVisible))
            {
                openDialog.Close();
            }

            owner.Close();
        }
    }

    [AvaloniaFact]
    public async Task EscapeInTheFileResultsCancelsTheDialog()
    {
        var owner = ShowOwner();
        try
        {
            var dialog = new GoToFileDialog([new FileChoice("Main.vb", "/Main.vb", "")]);
            var result = dialog.ShowDialog<FileChoice?>(owner);
            Dispatcher.UIThread.RunJobs();

            FocusResults(dialog, dialog.QueryBoxForTests);
            Press(dialog, Key.Escape);

            Assert.False(dialog.IsVisible);
            Assert.Null(await result);
        }
        finally
        {
            foreach (var openDialog in owner.OwnedWindows.Where(dialog => dialog.IsVisible))
            {
                openDialog.Close();
            }

            owner.Close();
        }
    }

    [AvaloniaFact]
    public async Task EnterInTheSymbolResultsAcceptsTheSelectedSymbol()
    {
        var owner = ShowOwner();
        try
        {
            var symbol = new SymbolChoice("Main", SymbolKind.Module, "/Main.vb", 1);
            var dialog = new GoToSymbolDialog([symbol], "Go to Symbol");
            var result = dialog.ShowDialog<SymbolChoice?>(owner);
            Dispatcher.UIThread.RunJobs();

            FocusResults(dialog, dialog.QueryBoxForTests);
            Press(dialog, Key.Enter);

            Assert.False(dialog.IsVisible);
            Assert.Equal(symbol, await result);
        }
        finally
        {
            foreach (var openDialog in owner.OwnedWindows.Where(dialog => dialog.IsVisible))
            {
                openDialog.Close();
            }

            owner.Close();
        }
    }

    [AvaloniaFact]
    public async Task EscapeInTheSymbolResultsCancelsTheDialog()
    {
        var owner = ShowOwner();
        try
        {
            var dialog = new GoToSymbolDialog(
                [new SymbolChoice("Main", SymbolKind.Module, "/Main.vb", 1)],
                "Go to Symbol");
            var result = dialog.ShowDialog<SymbolChoice?>(owner);
            Dispatcher.UIThread.RunJobs();

            FocusResults(dialog, dialog.QueryBoxForTests);
            Press(dialog, Key.Escape);

            Assert.False(dialog.IsVisible);
            Assert.Null(await result);
        }
        finally
        {
            foreach (var openDialog in owner.OwnedWindows.Where(dialog => dialog.IsVisible))
            {
                openDialog.Close();
            }

            owner.Close();
        }
    }

    private static Window ShowOwner()
    {
        var owner = new Window();
        owner.Show();
        return owner;
    }

    private static void FocusResults(Window dialog, TextBox query)
    {
        var results = dialog.GetVisualDescendants().OfType<ListBox>().Single();
        query.Focus();
        Press(dialog, Key.Tab);
        Dispatcher.UIThread.RunJobs();

        var focused = Assert.IsAssignableFrom<Control>(dialog.FocusManager?.GetFocusedElement());
        Assert.True(focused.GetVisualAncestors().Any(ancestor => ReferenceEquals(ancestor, results)));
    }

    private static void Press(Window window, Key key)
    {
        var physicalKey = key switch
        {
            Key.Enter => PhysicalKey.Enter,
            Key.Escape => PhysicalKey.Escape,
            Key.Tab => PhysicalKey.Tab,
            _ => throw new ArgumentOutOfRangeException(nameof(key))
        };

        window.KeyPress(key, RawInputModifiers.None, physicalKey, null);
    }
}
