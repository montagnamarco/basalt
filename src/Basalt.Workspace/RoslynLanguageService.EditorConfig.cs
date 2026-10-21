using Basalt.Workspace.CodeStyle;

namespace Basalt.Workspace;

/// <summary>Keeps the .editorconfig files of the loaded solution in step with the disk.</summary>
public sealed partial class RoslynLanguageService
{
    /// <summary>
    /// Raised after what the style analyzers read changed: the user's code style from Settings, or an
    /// .editorconfig edited on disk. The diagnostics of the open files are out of date then. Raised on a
    /// thread-pool thread, never on the interface thread; a subscriber that touches controls must marshal.
    /// </summary>
    public event EventHandler? CodeStyleChanged;

    private EditorConfigWatch? _editorConfigWatch;

    /// <summary>Watches the files of the solution that was just loaded. The caller holds the gate.</summary>
    private void WatchEditorConfigLocked(string solutionOrProjectPath)
    {
        _editorConfigWatch?.Dispose();
        _editorConfigWatch = null;

        if (Current is not { } solution) return;

        var folders = new List<string> { Path.GetDirectoryName(Path.GetFullPath(solutionOrProjectPath))! };

        folders.AddRange(solution.Projects
            .Where(project => project.FilePath is { Length: > 0 })
            .Select(project => Path.GetDirectoryName(Path.GetFullPath(project.FilePath!))!));

        _editorConfigWatch = new EditorConfigWatch(OutermostOf(folders), () => _ = RefreshEditorConfigFilesAsync());
    }

    // A folder inside another one that is watched with its subfolders needs no watcher of its own.
    private static List<string> OutermostOf(IEnumerable<string> folders)
    {
        var outermost = new List<string>();

        foreach (var folder in folders.Distinct(StringComparer.Ordinal).OrderBy(folder => folder.Length))
        {
            var separator = Path.DirectorySeparatorChar;

            if (outermost.Any(kept => folder.StartsWith(kept.TrimEnd(separator) + separator, StringComparison.Ordinal))) continue;

            outermost.Add(folder);
        }

        return outermost;
    }

    /// <summary>
    /// Reads the .editorconfig files again into the solution the questions are answered from, so the
    /// analyzers, the quick actions and Sort Imports follow a file edited on disk without reopening
    /// the solution. Off the interface thread: it reads files and takes the gate.
    /// </summary>
    internal async Task RefreshEditorConfigFilesAsync()
    {
        try
        {
            await _gate.WaitAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // The watcher outlived the service by one callback.
            return;
        }

        var changed = false;

        try
        {
            if (Current is not { } solution) return;

            var refreshed = await EditorConfigDocuments.RefreshAsync(solution).ConfigureAwait(false);

            if (ReferenceEquals(refreshed, solution)) return;

            _edited = refreshed;

            // A file that gained or lost naming rules changes what the user's naming rules may add.
            await ApplyCodeStyleLockedAsync().ConfigureAwait(false);
            changed = true;
        }
        finally
        {
            _gate.Release();
        }

        if (changed) CodeStyleChanged?.Invoke(this, EventArgs.Empty);
    }
}
