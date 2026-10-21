using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;
using Basalt.Shell;
using Basalt.Shell.Controls;
using Basalt.Shell.Git;

namespace Basalt.Tests;

/// <summary>
/// What the journeys that open a diff share: clicking a row of the Git Changes
/// list the way a pointer does, and reading the diff tab that comes of it.
/// </summary>
internal static class GitDiffTabTesting
{
    /// <summary>
    /// Selects the row and raises the tap on its list item, which is what a
    /// click is. Setting the selection alone opens nothing, by design.
    /// </summary>
    public static void Click(ListBox list, ChangeRow row)
    {
        list.SelectedItem = row;

        // Items become list items at the next layout pass, which a test that has
        // just refreshed the panel has not waited for.
        (TopLevel.GetTopLevel(list) as Layoutable)?.UpdateLayout();
        Dispatcher.UIThread.RunJobs();

        var item = list.ContainerFromItem(row)
            ?? throw new InvalidOperationException("The row has no list item yet: lay the panel out first.");

        item.RaiseEvent(new TappedEventArgs(Control.TappedEvent, null!));
    }

    /// <summary>The open tab for a changed file, or null when none is open.</summary>
    public static GitDiffDocument? TabFor(MainWindow window, ChangeRow row) =>
        window.GitDiffTabsForTests.Documents.FirstOrDefault(d => d.Key == GitDiffKey.ForChange(row.Change));

    public static GitDiffDocument? TabFor(MainWindow window, GitDiffKey key) =>
        window.GitDiffTabsForTests.Documents.FirstOrDefault(d => d.Key == key);
}
