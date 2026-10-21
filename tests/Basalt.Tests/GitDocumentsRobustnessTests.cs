using System.Diagnostics;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Basalt.Core.Localization;
using Basalt.Shell.Controls;
using Basalt.Shell.Git;
using Basalt.Workspace.SourceControl;

namespace Basalt.Tests;

/// <summary>
/// The parts of the Git diff tabs and the Git History document that fail
/// quietly when they are wrong: keyboard navigation at the ends of the list, a
/// git that fails, a diff too long to build a control per line, a file watch
/// released while its callbacks run.
/// </summary>
public sealed class GitDocumentsRobustnessTests(ITestOutputHelper output)
{
    private static HistoryCommit Commit(string sha, params string[] parents) => new(
        sha, parents, "Ada", DateTimeOffset.UnixEpoch, $"subject of {sha}", []);

    private static Window Show(Control content, double width = 800, double height = 240)
    {
        var window = new Window { Width = width, Height = height, Content = content };

        window.Show();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();

        return window;
    }

    private static void Press(Control target, Key key) => target.RaiseEvent(new KeyEventArgs
    {
        RoutedEvent = InputElement.KeyDownEvent,
        Key = key
    });

    // ------------------------------------------------------------------
    // Keyboard: Up on the first row selected -1 and cleared the details.
    // Reintroduced once (the clamp removed): Up on row 0 selected nothing.
    // ------------------------------------------------------------------
    [AvaloniaFact]
    public void ArrowAndPageKeysStopAtTheEndsOfTheHistoryInsteadOfClearingTheSelection()
    {
        const int Count = 30;

        var layout = new HistoryLaneLayout();
        var commits = Enumerable.Range(0, Count)
            .Select(number => Commit($"c{number}", number == Count - 1 ? [] : [$"c{number + 1}"]))
            .ToList();

        var view = new HistoryGraphView();
        view.SetEntries(commits.Select(commit => new HistoryEntry(commit, layout.Add(commit.Node))).ToList());

        var selections = new List<HistoryEntry?>();
        view.SelectionChanged += (_, entry) => selections.Add(entry);

        var window = Show(view);

        try
        {
            Press(view, Key.Up);
            Assert.Equal(0, view.SelectedIndex);

            Press(view, Key.Up);
            Assert.Equal(0, view.SelectedIndex);

            Press(view, Key.PageUp);
            Assert.Equal(0, view.SelectedIndex);

            Press(view, Key.Down);
            Assert.Equal(1, view.SelectedIndex);

            Press(view, Key.PageDown);
            Assert.InRange(view.SelectedIndex, 2, Count - 1);

            Press(view, Key.End);
            Assert.Equal(Count - 1, view.SelectedIndex);

            Press(view, Key.Down);
            Press(view, Key.PageDown);
            Assert.Equal(Count - 1, view.SelectedIndex);

            Press(view, Key.PageUp);
            Assert.InRange(view.SelectedIndex, 1, Count - 2);

            Press(view, Key.Home);
            Assert.Equal(0, view.SelectedIndex);

            Press(view, Key.PageUp);
            Assert.Equal(0, view.SelectedIndex);

            // The details below the list are cleared by a null selection: there must never be one.
            Assert.DoesNotContain(selections, entry => entry is null);
            Assert.NotNull(view.SelectedEntry);
        }
        finally
        {
            window.Close();
        }
    }

    // ------------------------------------------------------------------
    // A git that fails is said in the document, not shown as an empty one.
    // ------------------------------------------------------------------
    [AvaloniaFact]
    public async Task AHistoryThatGitCannotReadSaysSoInsteadOfLookingLikeARepositoryWithoutCommits()
    {
        var folder = Directory.CreateTempSubdirectory("basalt-not-a-repository-").FullName;

        try
        {
            var view = new GitHistoryView(new GitHistoryReader(folder));
            var failures = new List<string>();
            view.Failed += (_, message) => failures.Add(message);

            await view.LoadAsync();

            Assert.True(view.IsShowingEmptyState);
            Assert.StartsWith(L(StringKeys.GitHistoryReadFailed, "").TrimEnd(), view.EmptyMessage);
            Assert.NotEqual(L(StringKeys.GitHistoryEmpty), view.EmptyMessage);
            Assert.Single(failures);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [AvaloniaFact]
    public async Task ADiffTabWhoseGitFailedSaysSoAndReportsItsReason()
    {
        var document = new GitDiffDocument(
            new GitDiffKey(GitDiffSource.Commit, "a.txt", "0123456789abcdef"),
            () => throw new InvalidOperationException("fatal: bad object 0123456789abcdef"));

        var window = Show(document.Host);

        try
        {
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(document.RefreshAsync);
            window.UpdateLayout();

            Assert.Empty(document.View.Lines);

            var shown = Assert.IsType<EmptyState>(document.View.Content);
            Assert.Equal(L(StringKeys.GitDiffFailed, failure.Message), shown.Message);
            Assert.NotEqual(L(StringKeys.DiffNoChanges), shown.Message);
        }
        finally
        {
            window.Close();
        }
    }

    // ------------------------------------------------------------------
    // A diff of twenty thousand lines: read off the interface thread and drawn
    // for the lines on screen only.
    // ------------------------------------------------------------------
    [AvaloniaFact]
    public async Task ATwentyThousandLineDiffIsParsedOffTheInterfaceThreadAndBuildsOnlyTheLinesOnScreen()
    {
        const int Lines = 20_000;

        var text = new StringBuilder("diff --git a/Big.vb b/Big.vb\n--- a/Big.vb\n+++ b/Big.vb\n@@ -1,20000 +1,20000 @@\n");

        for (var number = 0; number < Lines; number++)
            text.Append(number % 2 == 0 ? $" context line {number}\n" : $"+added line {number}\n");

        var document = new GitDiffDocument(
            new GitDiffKey(GitDiffSource.Unstaged, "Big.vb"), () => Task.FromResult(text.ToString()));

        var window = Show(document.Host, height: 400);

        try
        {
            var started = Stopwatch.StartNew();
            var refresh = document.RefreshAsync();
            var blockedByStart = started.Elapsed;

            // The continuation needs this thread, which the test holds: a refresh
            // that parsed inline would already be complete.
            Assert.False(refresh.IsCompleted, "the diff was parsed on the interface thread");

            await refresh;

            var layout = Stopwatch.StartNew();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            var blockedByLayout = layout.Elapsed;

            Assert.True(document.View.Lines.Count > Lines);

            var built = window.GetVisualDescendants().OfType<TextBlock>().Count();

            output.WriteLine(
                $"start {blockedByStart.TotalMilliseconds:F1} ms, layout {blockedByLayout.TotalMilliseconds:F1} ms, "
                + $"{built} lines built of {document.View.Lines.Count}");

            Assert.InRange(built, 1, 200);

            // Measured on the development machine (macOS, headless): the start
            // of the refresh returns in 0.8 ms and building the 29 lines on
            // screen takes 50 ms; the bounds leave room for a slow CI.
            Assert.True(blockedByStart < TimeSpan.FromSeconds(1), $"starting the refresh blocked for {blockedByStart}");
            Assert.True(blockedByLayout < TimeSpan.FromSeconds(2), $"building the lines blocked for {blockedByLayout}");
        }
        finally
        {
            window.Close();
        }
    }

    // ------------------------------------------------------------------
    // The file watch: disposing a watcher waits for its callbacks that are
    // running, and those take the watch's lock.
    // ------------------------------------------------------------------
    [Fact]
    public void ReplacingTheWatchedFilesDoesNotHoldTheLockWhileAWatcherWaitsForItsCallback()
    {
        var first = Directory.CreateTempSubdirectory("basalt-watch-first-").FullName;
        var second = Directory.CreateTempSubdirectory("basalt-watch-second-").FullName;
        var watchers = new List<CallbackWaitingWatcher>();

        try
        {
            using var watch = new GitDiffFileWatch(
                () => { },
                (_, noticed, _) =>
                {
                    var watcher = new CallbackWaitingWatcher(noticed);
                    watchers.Add(watcher);

                    return watcher;
                });

            watch.Watch([Path.Combine(first, "a.vb")]);
            watch.Watch([Path.Combine(second, "b.vb")]);

            Assert.True(watchers[0].CallbackFinished, "releasing a watcher deadlocked with its callback");

            watch.Dispose();

            Assert.True(watchers[1].CallbackFinished, "disposing the watch deadlocked with a callback");
        }
        finally
        {
            Directory.Delete(first, true);
            Directory.Delete(second, true);
        }
    }

    /// <summary>
    /// A watcher whose disposal waits for a callback to finish, as a real
    /// FileSystemWatcher does with the events it is delivering.
    /// </summary>
    private sealed class CallbackWaitingWatcher(Action<string> noticed) : IDisposable
    {
        public bool CallbackFinished { get; private set; }

        public void Dispose() =>
            CallbackFinished = Task.Run(() => noticed("not-a-watched-file")).Wait(TimeSpan.FromSeconds(5));
    }

    private static string L(string key, params object[] arguments) => Localizer.Get(key, arguments);
}
