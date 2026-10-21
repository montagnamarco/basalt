using System.ComponentModel;
using Avalonia.Controls;
using Basalt.Core.Services;
using Basalt.Shell.Docking;
using Basalt.Workspace;
using Basalt.Workspace.SourceControl;
using Dock.Model.Core;

namespace Basalt.Shell.Git;

/// <summary>
/// The diff tabs of the window: opens them, finds the one already open for a
/// file, keeps them in step with the repository and releases them when closed.
/// </summary>
/// <remarks>
/// Kept out of <c>MainWindow</c>, which only gives it the dock factory and the
/// two callbacks that tie a tab to the window's table of contents.
/// </remarks>
internal sealed class GitDiffTabs : IDisposable
{
    private readonly IdeDockFactory _factory;
    private readonly Func<ISourceControlService?> _repository;
    private readonly Action<IDockable, Control> _attach;
    private readonly Action<IDockable> _detach;
    private readonly Action<string> _report;
    private readonly Func<Task> _refreshAll;
    private readonly Dictionary<GitDiffKey, GitDiffDocument> _documents = [];
    private readonly GitDiffFileWatch _watch;
    private readonly SemaphoreSlim _watchTurn = new(1, 1);

    private ISourceControlService? _owner;
    private RepositoryLocation? _location;
    private GitSourceControlService? _locationOf;
    private IReadOnlyDictionary<(string Path, bool Staged), FileChange> _status =
        new Dictionary<(string, bool), FileChange>();

    /// <param name="attach">Registers the tab's view with the window, which looks it up when the dock asks for the tab's content.</param>
    /// <param name="detach">Forgets that view once the tab is gone.</param>
    /// <param name="refreshAll">Runs when a watched file changes on disk: reads the whole repository state again.</param>
    public GitDiffTabs(
        IdeDockFactory factory,
        Func<ISourceControlService?> repository,
        Action<IDockable, Control> attach,
        Action<IDockable> detach,
        Action<string> report,
        Func<Task> refreshAll)
        : this(factory, repository, attach, detach, report, refreshAll, createWatcher: null)
    {
    }

    /// <param name="createWatcher">Replaces the operating system's file watcher, which the tests cannot make fail or wait on.</param>
    internal GitDiffTabs(
        IdeDockFactory factory,
        Func<ISourceControlService?> repository,
        Action<IDockable, Control> attach,
        Action<IDockable> detach,
        Action<string> report,
        Func<Task> refreshAll,
        Func<string, Action<string>, Action, IDisposable>? createWatcher)
    {
        _factory = factory;
        _repository = repository;
        _attach = attach;
        _detach = detach;
        _report = report;
        _refreshAll = refreshAll;

        Action changed = () => _ = RefreshAfterDiskChangeAsync();

        _watch = createWatcher is null
            ? new GitDiffFileWatch(changed)
            : new GitDiffFileWatch(changed, createWatcher);
    }

    /// <summary>The diff tabs open now.</summary>
    public IReadOnlyCollection<GitDiffDocument> Documents => _documents.Values;

    /// <summary>The files being watched for the open tabs. For the tests.</summary>
    internal IReadOnlyCollection<string> WatchedFiles => _watch.Files;

    /// <summary>Opens the diff of a changed file, or brings the open one to the front.</summary>
    public Task OpenAsync(FileChange change)
    {
        var key = GitDiffKey.ForChange(change);

        // A fresher view of this file than the last full status read, in case
        // the user clicked it before the next refresh arrived.
        var known = new Dictionary<(string, bool), FileChange>(_status) { [(change.Path, change.Staged)] = change };

        _status = known;

        return OpenAsync(key, () => LoadWorkingTreeAsync(key));
    }

    /// <summary>Opens what one commit did to one file.</summary>
    public Task OpenCommitFileAsync(HistoryCommit commit, CommitFileChange file, GitHistoryReader reader) =>
        OpenAsync(
            GitDiffKey.ForCommitFile(commit.Sha, file.Path),
            () => reader.GetFileDiffAsync(commit, file));

    /// <summary>Opens the tab of a key, reading its text with <paramref name="load"/>. Also the entry point of the tests.</summary>
    internal async Task OpenAsync(GitDiffKey key, Func<Task<string>> load)
    {
        if (!_documents.TryGetValue(key, out var document))
        {
            document = new GitDiffDocument(key, load);

            _documents[key] = document;
            _owner ??= _repository();
            _attach(document, document.Host);
        }

        // Shown before it is read: the tab appears at the click, and its lines
        // follow when git has answered.
        _factory.ShowDocument(document);

        // Watched before the first read, not after: a write that lands between
        // the two would be in neither the text just read nor an event. A watch
        // that cannot start must not stop the read, or the tab would say "No
        // changes" for a file that has some.
        await UpdateWatchAsync();
        await RefreshOneAsync(document);
    }

    /// <summary>
    /// Brings every open working-tree tab up to date after the repository
    /// changed, given the status that was just read.
    /// </summary>
    /// <remarks>
    /// A tab whose change is gone, because the file was staged or committed or
    /// its edit undone, says "No changes" and stays: closing it would take away
    /// the place the user was reading, and a status read that failed for a
    /// moment would close every tab at once. Tabs of another repository, left
    /// over from the previous solution, are closed.
    /// </remarks>
    public async Task RefreshAsync(IReadOnlyList<FileChange> status)
    {
        if (_owner is not null && !ReferenceEquals(_owner, _repository())) CloseAll();

        _owner = _repository();

        _status = status.ToDictionary(change => (change.Path, change.Staged));

        foreach (var document in _documents.Values.Where(d => d.Key.IsWorkingTree).ToList())
            await RefreshOneAsync(document);

        await UpdateWatchAsync();
    }

    private async Task RefreshOneAsync(GitDiffDocument document)
    {
        try
        {
            await document.RefreshAsync();
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or Win32Exception)
        {
            // The tab already says so; the output keeps the reason.
            _report($"[git] {ex.Message}");
        }
    }

    private async Task<string> LoadWorkingTreeAsync(GitDiffKey key)
    {
        if (_repository() is not { } git) return "";

        var staged = key.Source == GitDiffSource.Staged;
        var known = _status.TryGetValue((key.Path, staged), out var change);

        if (known && change!.Kind == FileChangeKind.Untracked && git is GitSourceControlService service)
            return await Task.Run(() => service.GetUntrackedDiffAsync(key.Path)).ConfigureAwait(true);

        // The old name of a renamed file, or git shows it as wholly new.
        var oldPath = known ? change!.OldPath : null;

        return await Task.Run(() => git.GetDiffAsync(key.Path, staged, oldPath)).ConfigureAwait(true);
    }

    /// <summary>Called by the window when the dock closed a document.</summary>
    public void Forget(IDockable? dockable)
    {
        if (dockable is not GitDiffDocument document) return;
        if (!_documents.Remove(document.Key)) return;

        _detach(document);
        _ = UpdateWatchAsync();
    }

    /// <summary>Closes every diff tab, for a solution whose repository is gone.</summary>
    public void CloseAll()
    {
        foreach (var document in _documents.Values.ToList())
        {
            _factory.CloseDockable(document);
            Forget(document);
        }
    }

    /// <summary>Puts the open tabs back into the document area of a rebuilt layout.</summary>
    public void RestoreAfterReset()
    {
        if (_factory.DocumentArea is not { } area) return;

        foreach (var document in _documents.Values) _factory.AddDockable(area, document);
    }

    private async Task RefreshAfterDiskChangeAsync()
    {
        try
        {
            await _refreshAll();
        }
        catch (Exception ex)
        {
            // Nothing awaits this task: an exception left in it would never be
            // seen, and the next refresh would run on as if this one had worked.
            _report($"[git] {ex.Message}");
        }
    }

    /// <summary>
    /// Points the file watch at the files the open working-tree tabs show, and
    /// at the index, which a stage from a terminal changes.
    /// </summary>
    /// <remarks>
    /// One at a time, each working out what to watch when its turn comes: two
    /// running together both wait for git on their first call and could finish
    /// in the other order, leaving the older list of files watched. A watch that
    /// fails is reported and noted in the tabs, never thrown.
    /// </remarks>
    private async Task UpdateWatchAsync()
    {
        await _watchTurn.WaitAsync();

        try
        {
            await ApplyWatchAsync();
            SayWhetherWatched(null);
        }
        catch (Exception ex)
        {
            // Whatever the system refuses with (the limit of watches on Linux,
            // a git that cannot start, a folder that is gone) means the same to
            // the user: the tabs still work but do not follow the disk. This
            // also runs with nobody awaiting it, so nothing may escape.
            _report($"[git] {ex.Message}");
            SayWhetherWatched(ex.Message);
        }
        finally
        {
            _watchTurn.Release();
        }
    }

    private void SayWhetherWatched(string? failure)
    {
        foreach (var document in _documents.Values.Where(d => d.Key.IsWorkingTree))
            document.ShowWatchFailure(failure);
    }

    private async Task ApplyWatchAsync()
    {
        var paths = _documents.Keys.Where(k => k.IsWorkingTree).Select(k => k.Path).Distinct().ToList();

        if (paths.Count == 0 || _repository() is not GitSourceControlService git)
        {
            _watch.Watch([]);
            return;
        }

        // Asked once per repository: it does not move, and this runs on every refresh.
        if (!ReferenceEquals(_locationOf, git))
        {
            _location = await Task.Run(() => git.GetRepositoryLocationAsync()).ConfigureAwait(true);
            _locationOf = git;
        }

        if (_location is not { } location) return;

        var watched = paths.Select(path => Path.GetFullPath(Path.Combine(location.WorkTree, path))).ToList();

        watched.Add(Path.Combine(location.GitDirectory, "index"));

        _watch.Watch(watched);
    }

    public void Dispose() => _watch.Dispose();
}
