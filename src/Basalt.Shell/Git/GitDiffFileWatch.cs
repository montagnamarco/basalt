using Avalonia.Threading;

namespace Basalt.Shell.Git;

/// <summary>
/// Watches the few files that open diff tabs depend on and says so, once, when
/// any of them changes.
/// </summary>
/// <remarks>
/// A diff tab must follow a file saved by another program and a stage done from
/// a terminal, neither of which goes through the IDE. Watching the whole working
/// tree would drown in build output, so only the directories of the files in
/// question are watched, and only events about those files count. Events come
/// on pool threads in bursts (an editor writes a temporary file and renames it),
/// so each one restarts a short quiet period and the callback runs once on the
/// interface thread after it.
/// </remarks>
internal sealed class GitDiffFileWatch : IDisposable
{
    private static readonly TimeSpan QuietPeriod = TimeSpan.FromMilliseconds(250);

    private readonly Action _changed;
    private readonly Timer _timer;
    private readonly Func<string, Action<string>, Action, IDisposable> _createWatcher;
    private readonly Dictionary<string, IDisposable> _watchers = new(PathComparer);
    private readonly object _gate = new();
    private HashSet<string> _files = new(PathComparer);
    private bool _disposed;

    public GitDiffFileWatch(Action changed)
        : this(changed, CreateFileSystemWatcher)
    {
    }

    /// <param name="createWatcher">
    /// Starts watching a directory; given the directory, what to call with the
    /// path of each file that changed and what to call when events were lost.
    /// Replaced in the tests, which cannot make a real watcher wait on a callback.
    /// </param>
    internal GitDiffFileWatch(Action changed, Func<string, Action<string>, Action, IDisposable> createWatcher)
    {
        _changed = changed;
        _createWatcher = createWatcher;
        _timer = new Timer(_ => Dispatcher.UIThread.Post(Settled), null, Timeout.Infinite, Timeout.Infinite);
    }

    private static StringComparer PathComparer =>
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    /// <summary>The files being watched.</summary>
    internal IReadOnlyCollection<string> Files
    {
        get
        {
            lock (_gate) return [.. _files];
        }
    }

    /// <summary>Replaces what is watched with the given files, absolute paths.</summary>
    public void Watch(IEnumerable<string> files)
    {
        var released = new List<IDisposable>();

        lock (_gate)
        {
            if (_disposed) return;

            _files = new HashSet<string>(files, PathComparer);

            var directories = _files
                .Select(Path.GetDirectoryName)
                .OfType<string>()
                .Where(Directory.Exists)
                .ToHashSet(PathComparer);

            foreach (var gone in _watchers.Keys.Where(d => !directories.Contains(d)).ToList())
            {
                released.Add(_watchers[gone]);
                _watchers.Remove(gone);
            }

            foreach (var directory in directories.Where(d => !_watchers.ContainsKey(d)))
                _watchers[directory] = _createWatcher(directory, Noticed, Restart);
        }

        // Outside the lock: disposing a watcher waits for its callbacks that are
        // running, and those take the lock to ask what is watched.
        foreach (var watcher in released) watcher.Dispose();
    }

    private static FileSystemWatcher CreateFileSystemWatcher(
        string directory, Action<string> noticed, Action eventsLost)
    {
        var watcher = new FileSystemWatcher(directory)
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
        };

        watcher.Changed += (_, e) => noticed(e.FullPath);
        watcher.Created += (_, e) => noticed(e.FullPath);
        watcher.Deleted += (_, e) => noticed(e.FullPath);
        watcher.Renamed += (_, e) =>
        {
            noticed(e.OldFullPath);
            noticed(e.FullPath);
        };

        // Events were lost, so nothing says which file changed: read them all.
        watcher.Error += (_, _) => eventsLost();

        watcher.EnableRaisingEvents = true;

        return watcher;
    }

    private void Noticed(string path)
    {
        lock (_gate)
        {
            if (_disposed || !_files.Contains(path)) return;
        }

        Restart();
    }

    private void Restart()
    {
        lock (_gate)
        {
            if (!_disposed) _timer.Change(QuietPeriod, Timeout.InfiniteTimeSpan);
        }
    }

    private void Settled()
    {
        lock (_gate)
        {
            if (_disposed) return;
        }

        _changed();
    }

    public void Dispose()
    {
        List<IDisposable> released;

        lock (_gate)
        {
            if (_disposed) return;

            _disposed = true;
            released = [.. _watchers.Values];

            _watchers.Clear();
        }

        // Outside the lock, for the reason given in Watch.
        foreach (var watcher in released) watcher.Dispose();

        _timer.Dispose();
    }
}
