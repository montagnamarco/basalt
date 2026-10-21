namespace Basalt.Workspace.CodeStyle;

/// <summary>
/// Announces, after the burst has settled, that an .editorconfig under or above the solution changed.
///
/// The folders of the solution are watched with their subfolders. The folders above them are not
/// watched: on macOS a watcher is an FSEvents stream, which reports every file change below its folder
/// and leaves the filtering to .NET, so a watcher on a parent costs CPU for every file written anywhere
/// beside the solution (measured: creating 20000 files in a sibling folder took about 30% more process
/// CPU with the watchers of every parent folder than with none). A parent's .editorconfig applies to the
/// solution too, and it almost never changes, so the files above are looked at by their timestamps
/// every few seconds instead: one stat call per folder above.
///
/// Events come on thread-pool threads in bursts (an editor saves by writing a temporary file and
/// renaming it), so each restarts a short quiet period and the callback runs once after it, on a
/// thread-pool thread.
/// </summary>
public sealed class EditorConfigWatch : IDisposable
{
    private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(250);

    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly System.Threading.Timer _timer;
    private readonly System.Threading.Timer? _parentPoll;
    private readonly object _gate = new();
    private readonly Dictionary<string, string> _parentStamps = new(StringComparer.Ordinal);
    private bool _disposed;

    /// <param name="solutionDirectories">The folders to watch with everything below them.</param>
    /// <param name="settled">Called once after a burst of changes.</param>
    /// <param name="parentPollInterval">How often the files above the solution are looked at; the default is a few seconds.</param>
    public EditorConfigWatch(
        IReadOnlyCollection<string> solutionDirectories, Action settled, TimeSpan? parentPollInterval = null)
    {
        _timer = new System.Threading.Timer(_ => settled(), null, Timeout.Infinite, Timeout.Infinite);

        var watched = new HashSet<string>(StringComparer.Ordinal);

        foreach (var directory in solutionDirectories)
        {
            if (watched.Add(directory)) Watch(directory);
        }

        var parents = new HashSet<string>(StringComparer.Ordinal);

        foreach (var directory in solutionDirectories)
        {
            for (var parent = Path.GetDirectoryName(directory); parent is not null; parent = Path.GetDirectoryName(parent))
            {
                if (!watched.Contains(parent)) parents.Add(parent);
            }
        }

        ParentFolders = [.. parents];

        foreach (var parent in ParentFolders) _parentStamps[parent] = StampOf(parent);

        var interval = parentPollInterval ?? TimeSpan.FromSeconds(4);

        if (ParentFolders.Count > 0) _parentPoll = new System.Threading.Timer(_ => PollParents(), null, interval, interval);
    }

    /// <summary>The folders above the solution whose .editorconfig is polled, not watched.</summary>
    internal IReadOnlyList<string> ParentFolders { get; }

    /// <summary>The folders that have a watcher of their own, with their subfolders.</summary>
    internal IReadOnlyList<string> WatchedFolders => [.. _watchers.Select(watcher => watcher.Path)];

    private static string StampOf(string directory)
    {
        var file = new FileInfo(Path.Combine(directory, ".editorconfig"));

        try
        {
            return file.Exists ? file.LastWriteTimeUtc.Ticks + ":" + file.Length : "";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    private void PollParents()
    {
        var changed = false;

        lock (_gate)
        {
            if (_disposed) return;

            foreach (var parent in ParentFolders)
            {
                var stamp = StampOf(parent);

                if (_parentStamps[parent] == stamp) continue;

                _parentStamps[parent] = stamp;
                changed = true;
            }
        }

        if (changed) Noticed();
    }

    private void Watch(string directory)
    {
        if (!Directory.Exists(directory)) return;

        try
        {
            var watcher = new FileSystemWatcher(directory, ".editorconfig")
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
            };

            watcher.Changed += (_, _) => Noticed();
            watcher.Created += (_, _) => Noticed();
            watcher.Deleted += (_, _) => Noticed();
            watcher.Renamed += (_, _) => Noticed();
            // Lost events cannot be told from changes: read the files again.
            watcher.Error += (_, _) => Noticed();
            watcher.EnableRaisingEvents = true;

            _watchers.Add(watcher);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or PlatformNotSupportedException)
        {
            // A folder that cannot be watched (no inotify watches left, no permission) is a file that
            // is read only at the next load: the editor still works.
        }
    }

    private void Noticed()
    {
        lock (_gate)
        {
            if (!_disposed) _timer.Change(Quiet, Timeout.InfiniteTimeSpan);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }

        foreach (var watcher in _watchers) watcher.Dispose();

        _parentPoll?.Dispose();
        _timer.Dispose();
    }
}
