using Avalonia.Headless.XUnit;
using Basalt.Extensibility;
using Basalt.Shell;

namespace Basalt.Tests;

public sealed class GoToSymbolSearchLifetimeTests
{
    [AvaloniaFact]
    public async Task OlderSearchFinishingLastDoesNotReplaceNewerQueryResults()
    {
        var firstResponse = new TaskCompletionSource<IReadOnlyList<SymbolChoice>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var secondResponse = new TaskCompletionSource<IReadOnlyList<SymbolChoice>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var dialog = new GoToSymbolDialog(query =>
        {
            if (query == "ca")
            {
                firstStarted.SetResult();
                return firstResponse.Task;
            }

            secondStarted.SetResult();
            return secondResponse.Task;
        }, "Go to Symbol");

        dialog.QueryBoxForTests.Text = "ca";
        await firstStarted.Task;
        var firstSearch = dialog.LastQueryChangeForTests;

        dialog.QueryBoxForTests.Text = "cat";
        await secondStarted.Task;
        var secondSearch = dialog.LastQueryChangeForTests;

        secondResponse.SetResult([new SymbolChoice("Catalog", SymbolKind.Class, "/Catalog.vb", 1)]);
        await secondSearch;

        firstResponse.SetResult([new SymbolChoice("Cache", SymbolKind.Class, "/Cache.vb", 1)]);
        await firstSearch;

        var choice = Assert.Single(dialog.Choices);
        Assert.Equal("Catalog", choice.Name);
    }

    [AvaloniaFact]
    public async Task ClosingDialogInvalidatesPendingSearchResults()
    {
        var response = new TaskCompletionSource<IReadOnlyList<SymbolChoice>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dialog = new GoToSymbolDialog(_ =>
        {
            started.SetResult();
            return response.Task;
        }, "Go to Symbol");

        dialog.Show();
        dialog.QueryBoxForTests.Text = "ca";
        await started.Task;
        var search = dialog.LastQueryChangeForTests;

        dialog.Close();

        response.SetResult([new SymbolChoice("Catalog", SymbolKind.Class, "/Catalog.vb", 1)]);
        await search;

        Assert.Empty(dialog.Choices);
    }
}
