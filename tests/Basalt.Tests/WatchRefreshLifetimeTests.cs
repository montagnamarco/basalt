using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Basalt.Shell.Controls;

namespace Basalt.Tests;

public sealed class WatchRefreshLifetimeTests
{
    [AvaloniaFact]
    public async Task ResumingDoesNotRestoreAnEvaluationFromThePreviousStop()
    {
        var panel = new WatchPanel();
        panel.Add("total");
        var answer = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var refresh = panel.RefreshAsync(_ => answer.Task);

        panel.ClearValues();
        answer.SetResult("old value");
        await refresh;

        Assert.Null(panel.Entries[0].Value);
    }

    [AvaloniaFact]
    public async Task APreviousFrameCannotOverwriteTheSelectedFramesValues()
    {
        var panel = new WatchPanel();
        panel.Add("total");
        var previous = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldRefresh = panel.RefreshAsync(_ => previous.Task);

        await panel.RefreshAsync(_ => Task.FromResult<string?>("current frame"));
        previous.SetResult("previous frame");
        await oldRefresh;

        Assert.Equal("current frame", panel.Entries[0].Value);
    }

    [AvaloniaFact]
    public async Task CancellationAfterTheAdapterAnswerDoesNotPublishTheValue()
    {
        var panel = new WatchPanel();
        panel.Add("total");
        using var cancellation = new CancellationTokenSource();
        var answer = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var refresh = panel.RefreshAsync(_ => answer.Task, cancellation.Token);

        await cancellation.CancelAsync();
        answer.SetResult("canceled value");

#pragma warning disable VSTHRD003 // The in-flight task must start before cancellation to test a late adapter answer.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => refresh);
#pragma warning restore VSTHRD003
        Assert.Null(panel.Entries[0].Value);
    }

    [AvaloniaFact]
    public async Task SteppingKeepsTheWatchSelectedForKeyboardNavigation()
    {
        var panel = new WatchPanel();
        panel.Add("first");
        panel.Add("second");
        var window = new Window { Content = panel, Width = 360, Height = 240 };
        window.Show();
        try
        {
            var list = panel.GetVisualDescendants().OfType<ListBox>().Single();
            var selected = panel.Entries[1];
            list.SelectedItem = selected;

            await panel.RefreshAsync(_ => Task.FromResult<string?>("42"));

            Assert.Same(selected, list.SelectedItem);
        }
        finally
        {
            window.Close();
        }
    }
}
