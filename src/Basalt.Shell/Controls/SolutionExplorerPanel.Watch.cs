using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Basalt.Shell.ViewModels;
using Basalt.Workspace;

namespace Basalt.Shell.Controls;

/// <summary>
/// Keeps the tree in step with the disk while the panel is on screen.
///
/// A file written, renamed or deleted outside the IDE, by another editor, a
/// checkout or a build, appears in or leaves the tree without the user
/// pressing Refresh. The watch belongs to the panel rather than to the view
/// model, so detaching the panel, which closing the window does, disposes it:
/// a watcher left running would keep reading a tree nobody is looking at.
/// </summary>
public sealed partial class SolutionExplorerPanel
{
    private DiskWatch? _disk;
    private string? _diskDirectory;
    private bool _attachedToTree;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attachedToTree = true;
        if (DataContext is MainWindowViewModel viewModel) WatchDisk(viewModel);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _attachedToTree = false;
        StopWatchingDisk();
    }

    /// <summary>Watches the folder of the loaded solution or project, unless it already is.</summary>
    private void WatchDisk(MainWindowViewModel viewModel)
    {
        if (!_attachedToTree) return;

        var explorer = viewModel.Explorer;
        var directory = explorer.LoadedPath is { Length: > 0 } loaded
            ? Path.GetDirectoryName(Path.GetFullPath(loaded))
            : null;

        if (_disk is not null && string.Equals(directory, _diskDirectory, StringComparison.Ordinal)) return;

        StopWatchingDisk();
        if (directory is null) return;

        _diskDirectory = directory;
        _disk = new DiskWatch(directory, explorer.IsListed, () => RefreshFromDisk(explorer));
    }

    private void RefreshFromDisk(SolutionExplorerViewModel explorer)
    {
        var focusedPath = _tree.IsKeyboardFocusWithin ? explorer.SelectedNode?.Path : null;
        explorer.Refresh();
        if (focusedPath is null || explorer.SelectedNode is not { } selected || selected.Path != focusedPath)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            if (!_attachedToTree || !ReferenceEquals(explorer.SelectedNode, selected)
                || TopLevel.GetTopLevel(_tree) is not Window { IsActive: true } owner)
                return;

            // A keystroke or click elsewhere since refresh should keep its own focus.
            if (owner.FocusManager?.GetFocusedElement() is not null && !_tree.IsKeyboardFocusWithin)
                return;

            if (_tree.TreeContainerFromItem(selected) is TreeViewItem row)
                row.Focus();
        }, DispatcherPriority.Loaded);
    }

    /// <summary>Test seam: raises the same path a FileSystemWatcher error takes.</summary>
    internal void RaiseWatchErrorForTests() => _disk?.Overflowed();

    private void StopWatchingDisk()
    {
        _disk?.Dispose();
        _disk = null;
        _diskDirectory = null;
    }

    /// <summary>
    /// One folder tree under watch. Events come on thread-pool threads in
    /// bursts, so each listed change restarts a short quiet period, and the
    /// settled callback runs once on the UI thread after the burst.
    /// </summary>
    private sealed class DiskWatch : IDisposable
    {
        /// <summary>Quiet time after the last listed change: a save or a build writes many files at once.</summary>
        private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(300);

        private readonly string _directory;
        private readonly FileSystemWatcher? _parentWatcher;
        private FileSystemWatcher? _watcher;
        private readonly System.Threading.Timer _timer;
        private readonly Func<string, bool> _isListed;
        private readonly Action _settled;
        private readonly object _gate = new();
        private bool _disposed;
        private bool _rebindContents;

        public DiskWatch(string directory, Func<string, bool> isListed, Action settled)
        {
            _directory = directory;
            _isListed = isListed;
            _settled = settled;
            _timer = new System.Threading.Timer(
                _ => Dispatcher.UIThread.Post(Settle), null, Timeout.Infinite, Timeout.Infinite);

            // The contents watcher can follow the old directory after a rename. Watch its name from outside it.
            if (Path.GetDirectoryName(directory) is { } parent)
                _parentWatcher = StartWatcher(parent, watchContents: false);
            _watcher = StartWatcher(directory, watchContents: true);
        }

        private FileSystemWatcher? StartWatcher(string directory, bool watchContents)
        {
            if (!Directory.Exists(directory)) return null;

            FileSystemWatcher? watcher = null;
            try
            {
                watcher = new FileSystemWatcher(directory)
                {
                    IncludeSubdirectories = watchContents,
                    NotifyFilter = watchContents
                        ? NotifyFilters.FileName | NotifyFilters.DirectoryName
                        : NotifyFilters.DirectoryName,
                };
                watcher.Created += (_, change) => Notice(change.FullPath);
                watcher.Deleted += (_, change) => Notice(change.FullPath);
                watcher.Renamed += (_, change) =>
                {
                    Notice(change.OldFullPath);
                    Notice(change.FullPath);
                };
                watcher.Error += (_, _) => Overflowed();
                watcher.EnableRaisingEvents = true;
                return watcher;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                watcher?.Dispose();
                return null;
            }

            void Notice(string path)
            {
                if (watchContents && _isListed(path)) Schedule(rebindContents: false);
                if (!watchContents && PathIdentity.Comparer.Equals(path, _directory)) Overflowed();
            }
        }

        /// <summary>Schedules one full re-read of the tree, through the same quiet period as a change.</summary>
        internal void Overflowed() => Schedule(rebindContents: true);

        private void Schedule(bool rebindContents)
        {
            lock (_gate)
            {
                if (_disposed) return;

                _rebindContents |= rebindContents;
                _timer.Change(Quiet, Timeout.InfiniteTimeSpan);
            }
        }

        private void Settle()
        {
            bool rebindContents;
            lock (_gate)
            {
                if (_disposed) return;
                rebindContents = _rebindContents;
                _rebindContents = false;
            }

            if (rebindContents)
            {
                _watcher?.Dispose();
                _watcher = StartWatcher(_directory, watchContents: true);
            }

            try
            {
                _settled();
            }
            catch (DirectoryNotFoundException)
            {
                // A directory can be removed between a watch notification and tree enumeration.
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
            }

            _parentWatcher?.Dispose();
            _watcher?.Dispose();
            _timer.Dispose();
        }
    }
}
