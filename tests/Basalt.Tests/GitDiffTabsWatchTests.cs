using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Basalt.Core.Localization;
using Basalt.Core.Services;
using Basalt.Shell.Controls;
using Basalt.Shell.Docking;
using Basalt.Shell.Git;
using Basalt.Workspace;

namespace Basalt.Tests;

/// <summary>
/// A diff tab whose file watch cannot start or breaks later: the diff is still
/// read, the tab says that it will not follow the disk, and no exception is
/// left in a task nobody awaits.
/// </summary>
public sealed class GitDiffTabsWatchTests : IDisposable
{
    private readonly GitTestRepository _repository = GitTestRepository.Create("basalt-diff-watch-");
    private readonly List<string> _reports = [];

    public void Dispose() => _repository.Dispose();

    private GitDiffTabs Tabs(
        Func<string, Action<string>, Action, IDisposable> createWatcher,
        Func<Task>? refreshAll = null)
    {
        // One service for the life of the tabs: a different one reads as another repository.
        var git = new GitSourceControlService(_repository.Root);

        return new(
            new IdeDockFactory(),
            () => git,
            (_, _) => { },
            _ => { },
            _reports.Add,
            refreshAll ?? (() => Task.CompletedTask),
            createWatcher);
    }

    private static FileChange Modified(string path) => new(path, FileChangeKind.Modified, Staged: false);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);

        while (!condition() && DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(20);
        }

        Assert.True(condition(), "the condition was not met within 10 seconds");
    }

    // ------------------------------------------------------------------
    // Reintroduced once (UpdateWatchAsync without its catch): the exception
    // went out of OpenAsync before the diff was read, and the tab said
    // "No changes" for a file that had some.
    // ------------------------------------------------------------------
    [AvaloniaFact]
    public async Task AWatchThatCannotStartDoesNotStopTheDiffBeingReadAndTheTabSaysSo()
    {
        _repository.Commit("a.txt", "one\n", "first");
        File.WriteAllText(Path.Combine(_repository.Root, "a.txt"), "two\n");

        using var tabs = Tabs((_, _, _) => throw new IOException("inotify watch limit reached"));

        await tabs.OpenAsync(Modified("a.txt"));

        var document = Assert.Single(tabs.Documents);

        Assert.Contains("+two", document.ShownText);
        Assert.Contains(document.View.Lines, line => line.Kind == DiffLineKind.Added);
        Assert.Equal(
            Localizer.Get(StringKeys.GitDiffNotWatched, "inotify watch limit reached"),
            document.WatchNote);
        Assert.Contains(_reports, report => report.Contains("inotify watch limit reached"));
    }

    [AvaloniaFact]
    public async Task TheNoteGoesAwayOnceTheFilesCanBeWatchedAgain()
    {
        _repository.Commit("a.txt", "one\n", "first");
        File.WriteAllText(Path.Combine(_repository.Root, "a.txt"), "two\n");

        var failing = true;

        using var tabs = Tabs((_, _, _) => failing
            ? throw new IOException("inotify watch limit reached")
            : new NullWatcher());

        await tabs.OpenAsync(Modified("a.txt"));

        var document = Assert.Single(tabs.Documents);

        Assert.NotNull(document.WatchNote);

        failing = false;

        await tabs.RefreshAsync([Modified("a.txt")]);

        Assert.Null(document.WatchNote);
        Assert.Contains("+two", document.ShownText);
    }

    // ------------------------------------------------------------------
    // Closing a tab starts the watch again without anybody awaiting it.
    // Reintroduced once (the catch removed): nothing was reported and the
    // failure sat in a discarded task.
    // ------------------------------------------------------------------
    [AvaloniaFact]
    public async Task AWatchThatFailsWhileATabIsClosedIsReportedNotLost()
    {
        _repository.Commit("a.txt", "one\n", "first");
        _repository.Commit("sub/b.txt", "one\n", "second");
        File.WriteAllText(Path.Combine(_repository.Root, "a.txt"), "two\n");
        File.WriteAllText(Path.Combine(_repository.Root, "sub", "b.txt"), "two\n");

        var releasing = false;

        using var tabs = Tabs((directory, _, _) => new NullWatcher(() =>
        {
            if (releasing) throw new IOException($"cannot release {Path.GetFileName(directory)}");
        }));

        await tabs.OpenAsync(Modified("a.txt"));
        await tabs.OpenAsync(Modified("sub/b.txt"));

        Assert.Empty(_reports);

        var closed = tabs.Documents.Single(d => d.Key.Path == "sub/b.txt");

        try
        {
            // The folder of the closed file is no longer watched, so its watcher is released.
            releasing = true;
            tabs.Forget(closed);

            await WaitUntilAsync(() => _reports.Count > 0);

            Assert.Contains(_reports, report => report.Contains("cannot release sub"));
            Assert.Equal("a.txt", Assert.Single(tabs.Documents).Key.Path);
        }
        finally
        {
            // The remaining watchers are released when the tabs are disposed.
            releasing = false;
        }
    }

    // ------------------------------------------------------------------
    // Reintroduced once (the catch narrowed to InvalidOperationException and
    // IOException again): an UnauthorizedAccessException from the full refresh
    // ended in a discarded task and nothing was reported.
    // ------------------------------------------------------------------
    [AvaloniaFact]
    public async Task AFullRefreshAfterAChangeOnDiskThatFailsIsReportedWhateverTheFailure()
    {
        _repository.Commit("a.txt", "one\n", "first");
        File.WriteAllText(Path.Combine(_repository.Root, "a.txt"), "two\n");

        Action<string>? noticed = null;

        using var tabs = Tabs(
            (_, onChange, _) =>
            {
                noticed = onChange;
                return new NullWatcher();
            },
            () => throw new UnauthorizedAccessException("access to the repository was denied"));

        await tabs.OpenAsync(Modified("a.txt"));

        Assert.NotNull(noticed);

        // As git spells it, which on macOS is not the temp folder's own spelling.
        noticed!(tabs.WatchedFiles.Single(file => file.EndsWith("a.txt", StringComparison.Ordinal)));

        await WaitUntilAsync(() => _reports.Count > 0);

        Assert.Contains(_reports, report => report.Contains("access to the repository was denied"));
    }

    private sealed class NullWatcher(Action? onDispose = null) : IDisposable
    {
        public void Dispose() => onDispose?.Invoke();
    }
}
