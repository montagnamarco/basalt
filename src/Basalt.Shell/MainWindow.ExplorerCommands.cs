using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Basalt.Core.Localization;
using Basalt.Shell.Controls;
using Basalt.Shell.ViewModels;
using Basalt.Workspace;

namespace Basalt.Shell;

/// <summary>
/// Solution Explorer's New File, New Folder, Rename and Delete.
///
/// The filesystem work (naming rules, creating, moving, deleting) lives in
/// <see cref="ExplorerFileOperations"/>, which needs no window and no
/// Avalonia control to be tested. What stays here is asking the user for a
/// name or a confirmation, and telling the tree and the editor what
/// happened.
/// </summary>
public partial class MainWindow
{
    /// <summary>The Solution Explorer panel, for a test to focus and select in.</summary>
    internal SolutionExplorerPanel? SolutionExplorerForTests => _solutionExplorer;

    /// <summary>
    /// F2 and Delete, acted on the Solution Explorer's own selection when it
    /// has keyboard focus, rather than on whatever the global shortcut
    /// registry has them bound to (Rename Symbol and, on the editor side,
    /// nothing).
    /// </summary>
    private async Task<bool> TryRunExplorerShortcutAsync(Key key, KeyModifiers modifiers)
    {
        if (_solutionExplorer is not { IsKeyboardFocusWithin: true } explorer) return false;

        // Ctrl+X, Ctrl+C and Ctrl+V act on the tree only while the tree has
        // focus; the editor's own clipboard gestures are left alone otherwise.
        if (modifiers == KeyModifiers.Control)
        {
            SolutionExplorerPanel.ExplorerCommand? clipboard = key switch
            {
                Key.X => SolutionExplorerPanel.ExplorerCommand.Cut,
                Key.C => SolutionExplorerPanel.ExplorerCommand.Copy,
                Key.V => SolutionExplorerPanel.ExplorerCommand.Paste,
                _ => null
            };

            if (clipboard is not { } command) return false;

            await RunExplorerFileCommandAsync(command, explorer.SelectedNode);
            return true;
        }

        if (modifiers != KeyModifiers.None) return false;

        switch (key)
        {
            case Key.F2:
                await RunExplorerCommandAsync(
                    SolutionExplorerPanel.ExplorerCommand.Rename, explorer.SelectedNode);
                return true;

            case Key.Delete:
                await RunExplorerCommandAsync(
                    SolutionExplorerPanel.ExplorerCommand.Delete, explorer.SelectedNode);
                return true;

            default:
                return false;
        }
    }

    /// <summary>
    /// Creates a file under the selected folder or project (or under the
    /// solution's own folder when nothing is selected), then opens it.
    /// </summary>
    private async Task NewFileInExplorerAsync(SolutionTreeNode? node)
    {
        if (DirectoryFor(node) is not { Length: > 0 } directory) return;

        var name = await AskForTextAsync(
            Localizer.Get(StringKeys.ExplorerNewFileTitle),
            Localizer.Get(StringKeys.ExplorerNewFilePrompt),
            "NewFile.vb");

        if (name is not { Length: > 0 }) return;

        var problem = ExplorerFileOperations.Validate(name, directory);
        if (problem != ExplorerFileOperations.NameProblem.None)
        {
            ViewModel.WriteOutput(DescribeNameProblem(problem, name));
            return;
        }

        string created;
        try
        {
            created = ExplorerFileOperations.CreateFile(directory, name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ViewModel.WriteOutput(Localizer.Get(StringKeys.ExplorerOperationFailed, ex.Message));
            return;
        }

        ViewModel.Explorer.Refresh();
        await ViewModel.OpenFileAsync(created);
    }

    /// <summary>
    /// Creates a folder under the selected folder or project (or under the
    /// solution's own folder when nothing is selected).
    /// </summary>
    private async Task NewFolderInExplorerAsync(SolutionTreeNode? node)
    {
        if (DirectoryFor(node) is not { Length: > 0 } directory) return;

        var name = await AskForTextAsync(
            Localizer.Get(StringKeys.ExplorerNewFolderTitle),
            Localizer.Get(StringKeys.ExplorerNewFolderPrompt),
            "NewFolder");

        if (name is not { Length: > 0 }) return;

        var problem = ExplorerFileOperations.Validate(name, directory);
        if (problem != ExplorerFileOperations.NameProblem.None)
        {
            ViewModel.WriteOutput(DescribeNameProblem(problem, name));
            return;
        }

        try
        {
            ExplorerFileOperations.CreateFolder(directory, name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ViewModel.WriteOutput(Localizer.Get(StringKeys.ExplorerOperationFailed, ex.Message));
            return;
        }

        ViewModel.Explorer.Refresh();
    }

    /// <summary>
    /// Renames the selected file or folder on disk — together with a
    /// form's Designer.vb and .resx companions, when the file renamed is
    /// one — retargets every open document under it to the new path
    /// (keeping unsaved text), reopens the Roslyn workspace from disk so it
    /// sees the move, refreshes the tree, and then offers to rename the
    /// file's own class to match, the way Visual Studio does.
    /// </summary>
    private async Task RenameInExplorerAsync(SolutionTreeNode? node)
    {
        // Defensive: the menu already greys this out and the shortcut
        // already refuses on the explorer's own node (see
        // SolutionTreeNode.CanRenameOrDelete), but this is the one place
        // every path into a rename ends up, so it refuses too rather than
        // trusting every caller to have checked already.
        if (node is not { CanRenameOrDelete: true }) return;

        // Same defensive refusal while a debug session is running: the
        // adapter and the breakpoints it was given are keyed by path, and a
        // rename mid-session would leave both pointing at a file that no
        // longer exists where they think it does, the way Visual Studio
        // refuses to edit a running item rather than leave the debugger
        // confused about where it is.
        if (_debug.IsRunning)
        {
            ViewModel.StatusMessage = Localizer.Get(StringKeys.ExplorerBlockedWhileDebugging);
            return;
        }

        var oldPath = node.Path;

        if (Path.GetDirectoryName(oldPath) is not { Length: > 0 } directory) return;

        var currentName = Path.GetFileName(oldPath);

        var name = await AskForTextAsync(
            Localizer.Get(StringKeys.ExplorerRenameTitle),
            Localizer.Get(StringKeys.ExplorerRenamePrompt),
            currentName);

        if (name is not { Length: > 0 } || name == currentName) return;

        await RelocateInExplorerAsync(oldPath, node.Kind == NodeKind.Folder, directory, name, isRename: true);
    }

    /// <summary>
    /// Moves a file or folder to <paramref name="targetDirectory"/> under
    /// <paramref name="name"/>: the one path Rename, Cut and Paste, and a
    /// drag all go through. The entry on disk moves, the open tabs and
    /// breakpoints under it follow, the Roslyn workspace reloads from disk,
    /// and the tree is read again. Returns whether the entry moved.
    /// </summary>
    private async Task<bool> RelocateInExplorerAsync(
        string oldPath, bool isDirectory, string targetDirectory, string name, bool isRename)
    {
        if (_debug.IsRunning)
        {
            ViewModel.StatusMessage = Localizer.Get(StringKeys.ExplorerBlockedWhileDebugging);
            return false;
        }

        var currentName = Path.GetFileName(oldPath);

        var problem = ExplorerFileOperations.Validate(name, targetDirectory, isRename ? oldPath : null);
        if (problem != ExplorerFileOperations.NameProblem.None)
        {
            ViewModel.WriteOutput(DescribeNameProblem(problem, name));
            return false;
        }

        // Snapshot both sets before the move so breakpoints in closed files
        // can follow the same filesystem result as open documents.
        var openDocuments = ViewModel.OpenDocuments.ToList();
        var breakpointPaths = _debug.AllBreakpoints
            .Select(b => b.FilePath)
            .Distinct()
            .ToList();

        string newPath;
        var fileRetargets = new Dictionary<string, string>(PathComparer);
        var projectBuffers = new List<EditorDocumentViewModel>();

        try
        {
            if (isDirectory)
            {
                newPath = ExplorerFileOperations.RelocateProjectDirectory(
                    oldPath, targetDirectory, name, ViewModel.Explorer.SolutionProjectPaths, CheckProjectBuffer,
                    solutionPath: ViewModel.Explorer.LoadedPath);
            }
            else
            {
                var moves = ExplorerFileOperations.RelocateFile(oldPath, targetDirectory, name,
                    updateProjectItems: true, projects: ViewModel.Explorer.SolutionProjectPaths,
                    beforeProjectWrite: CheckProjectBuffer);
                newPath = moves[0].NewPath;
                foreach (var (source, destination) in moves)
                    fileRetargets[source] = destination;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ViewModel.WriteOutput(Localizer.Get(StringKeys.ExplorerOperationFailed, ex.Message));
            return false;
        }

        void CheckProjectBuffer(string projectPath)
        {
            foreach (var document in openDocuments)
            {
                if (!PathIdentity.Same(document.FilePath, projectPath)) continue;
                if (document.IsModified)
                    throw new IOException(Localizer.Get(StringKeys.ExplorerSaveProjectBeforeMoving, Path.GetFileName(projectPath)));

                projectBuffers.Add(document);
            }
        }

        string? Retarget(string oldItemPath)
        {
            if (!isDirectory) return fileRetargets.GetValueOrDefault(oldItemPath);
            return IsAtOrUnder(oldItemPath, oldPath)
                ? ExplorerFileOperations.Retarget(oldItemPath, oldPath, newPath)
                : null;
        }

        foreach (var document in openDocuments)
        {
            var documentOldPath = document.FilePath;
            var documentNewPath = Retarget(documentOldPath);
            if (documentNewPath is null) continue;

            document.Retarget(documentNewPath);
            RetargetMarginFor(documentOldPath, documentNewPath);
        }

        foreach (var breakpointPath in breakpointPaths)
        {
            if (Retarget(breakpointPath) is { } destination)
                _debug.RetargetBreakpoints(breakpointPath, destination);
        }

        foreach (var document in projectBuffers)
        {
            try
            {
                document.RefreshCleanBuffer(File.ReadAllText(document.FilePath));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                ViewModel.WriteOutput(Localizer.Get(StringKeys.ExplorerOperationFailed, exception.Message));
            }
        }

        // Reopens the Roslyn workspace from disk rather than asking
        // MSBuildWorkspace to apply the move itself: see
        // RoslynLanguageService.ReloadAsync for why. This also pushes every
        // open tab's current buffer back in, since reopening forgets them.
        await ViewModel.ReloadLanguageServiceAsync();

        ViewModel.Explorer.Refresh();

        // Only for a form just renamed with its companions: offering to
        // rename the class for every .vb file whose module or class happens
        // to be named like it (a "Program.vb" with "Module Program", say)
        // would ask far more often than Visual Studio's own WinForms rename
        // does.
        if (isRename && fileRetargets.Count > 1) await OfferClassRenameAsync(currentName, newPath, name);

        return true;
    }

    /// <summary>
    /// The file commands of the Solution Explorer: Cut, Copy and Paste, and
    /// Exclude From Project and Include In Project. The menu and the
    /// shortcuts both come here, as the rename and delete commands do.
    /// </summary>
    internal async Task RunExplorerFileCommandAsync(SolutionExplorerPanel.ExplorerCommand command, SolutionTreeNode? node)
    {
        switch (command)
        {
            case SolutionExplorerPanel.ExplorerCommand.Cut when node is { CanRenameOrDelete: true }:
                _explorerClipboard = new ExplorerClipboard(node.Path, node.Kind == NodeKind.Folder, Cut: true);
                break;

            case SolutionExplorerPanel.ExplorerCommand.Copy when node is { CanRenameOrDelete: true }:
                _explorerClipboard = new ExplorerClipboard(node.Path, node.Kind == NodeKind.Folder, Cut: false);
                break;

            case SolutionExplorerPanel.ExplorerCommand.Paste when _explorerClipboard is { } clipboard:
                await PasteExplorerClipboardAsync(clipboard, DirectoryFor(node));
                break;

            case SolutionExplorerPanel.ExplorerCommand.DropOn
                when node is not null && _solutionExplorer?.DraggedNode is { CanRenameOrDelete: true } dragged
                     && DirectoryFor(node) is { Length: > 0 } folder:
                // Read from the panel before the first await: the panel clears
                // DraggedNode as soon as this command has started.
                await MoveEntryAsync(dragged.Path, dragged.Kind == NodeKind.Folder, folder);
                break;

            case SolutionExplorerPanel.ExplorerCommand.ExcludeFromProject
                when node is { CanRenameOrDelete: true, Kind: not NodeKind.Folder }:
                await ChangeProjectMembershipAsync(node.Path, include: false);
                break;

            case SolutionExplorerPanel.ExplorerCommand.IncludeInProject
                when node is { CanRenameOrDelete: true, Kind: not NodeKind.Folder }:
                await ChangeProjectMembershipAsync(node.Path, include: true);
                break;
        }
    }

    /// <summary>What Cut or Copy holds until a paste: the path, whether it is a folder, and whether it was cut.</summary>
    private sealed record ExplorerClipboard(string Path, bool IsDirectory, bool Cut);

    private ExplorerClipboard? _explorerClipboard;

    /// <summary>
    /// Pastes into <paramref name="targetDirectory"/>. A cut entry moves, and
    /// the clipboard empties once it has; a copied entry is copied under a
    /// free name, and the clipboard keeps it for the next paste.
    /// </summary>
    private async Task PasteExplorerClipboardAsync(ExplorerClipboard clipboard, string? targetDirectory)
    {
        if (targetDirectory is not { Length: > 0 }) return;

        // A source renamed or deleted since the Cut or Copy has nothing left to
        // paste. The clipboard is emptied with the message, so the next Paste
        // does not repeat it.
        if (!File.Exists(clipboard.Path) && !Directory.Exists(clipboard.Path))
        {
            _explorerClipboard = null;
            ViewModel.WriteOutput(Localizer.Get(StringKeys.ExplorerClipboardGone, Path.GetFileName(clipboard.Path)));
            return;
        }

        if (clipboard.IsDirectory && IsAtOrUnder(targetDirectory, clipboard.Path))
        {
            ViewModel.WriteOutput(Localizer.Get(clipboard.Cut
                ? StringKeys.ExplorerMoveIntoItself
                : StringKeys.ExplorerCopyIntoItself));
            return;
        }

        if (clipboard.Cut)
        {
            if (await MoveEntryAsync(clipboard.Path, clipboard.IsDirectory, targetDirectory))
                _explorerClipboard = null;
            return;
        }

        try
        {
            ExplorerFileOperations.CopyEntry(
                clipboard.Path, targetDirectory, Localizer.Get(StringKeys.ExplorerCopySuffix), clipboard.IsDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ViewModel.WriteOutput(Localizer.Get(StringKeys.ExplorerOperationFailed, ex.Message));
            return;
        }

        ViewModel.Explorer.Refresh();
    }

    /// <summary>
    /// Moves an entry into a folder of the tree, the way Cut and Paste or a
    /// drag does. Refuses a folder moved into itself or one of its own
    /// folders, and a move onto the folder it is already in.
    /// </summary>
    internal Task<bool> MoveEntryAsync(string path, bool isDirectory, string targetDirectory)
    {
        if (string.Equals(Path.GetFullPath(targetDirectory), Path.GetFullPath(Path.GetDirectoryName(path)!), PathComparison))
            return Task.FromResult(false);

        if (isDirectory && IsAtOrUnder(targetDirectory, path))
        {
            ViewModel.WriteOutput(Localizer.Get(StringKeys.ExplorerMoveIntoItself));
            return Task.FromResult(false);
        }

        return RelocateInExplorerAsync(path, isDirectory, targetDirectory, Path.GetFileName(path), isRename: false);
    }

    /// <summary>
    /// Takes a file out of the project, or puts it back, in the .vbproj that
    /// owns it, then reloads the workspace so the compiler sees the change
    /// and reads the tree again so the tree shows it. The file stays on disk.
    /// </summary>
    private async Task ChangeProjectMembershipAsync(string filePath, bool include)
    {
        if (ViewModel.Explorer.FindProjectForFile(filePath) is not { } project)
        {
            ViewModel.WriteOutput(Localizer.Get(StringKeys.ExplorerNotInProject, Path.GetFileName(filePath)));
            return;
        }

        try
        {
            if (!ProjectItemEditor.IsSdkStyle(File.ReadAllText(project)))
            {
                ViewModel.WriteOutput(Localizer.Get(StringKeys.ExplorerNotSdkProject));
                return;
            }

            var changed = include
                ? ProjectItemEditor.Include(project, filePath)
                : ProjectItemEditor.Exclude(project, filePath);

            // Include refuses an item the user wrote by hand: the file stays
            // greyed out, and the message says why. The menu offers Include
            // only on a file out of the project, so any refusal is that one.
            if (!changed && include)
            {
                ViewModel.WriteOutput(Localizer.Get(StringKeys.ExplorerHandWrittenItem, Path.GetFileName(filePath)));
                return;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ViewModel.WriteOutput(Localizer.Get(StringKeys.ExplorerOperationFailed, ex.Message));
            return;
        }

        await ViewModel.ReloadLanguageServiceAsync();

        ViewModel.Explorer.Refresh();
    }

    /// <summary>
    /// After a file rename, asks whether to rename the file's own class,
    /// module or structure to match — the way Visual Studio asks after
    /// "Form1.vb" becomes "Renamed.vb" — but only when one declared in the
    /// file is named like the file was, so renaming an unrelated file never
    /// asks anything.
    /// </summary>
    private async Task OfferClassRenameAsync(string oldFileName, string newPath, string newFileName)
    {
        if (!newPath.EndsWith(".vb", StringComparison.OrdinalIgnoreCase)
            || newPath.EndsWith(".Designer.vb", StringComparison.OrdinalIgnoreCase))
            return;

        var oldClassName = Path.GetFileNameWithoutExtension(oldFileName);
        if (oldClassName is not { Length: > 0 }) return;

        // The text Roslyn is currently working from: an open tab's own
        // buffer when there is one — ReloadLanguageServiceAsync just pushed
        // it back into the workspace — the file on disk otherwise.
        var openDocument = ViewModel.OpenDocuments.FirstOrDefault(
            d => string.Equals(d.FilePath, newPath, PathComparison));
        string source;
        try
        {
            source = openDocument?.Text ?? await File.ReadAllTextAsync(newPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        var position = await Task.Run(() => FormClassRenameLookup.FindDeclarationPosition(source, oldClassName));
        if (position is null) return;

        var confirmed = await ConfirmYesNoAsync(
            Localizer.Get(StringKeys.ExplorerRenameClassTitle),
            Localizer.Get(StringKeys.ExplorerRenameClassPrompt, oldClassName));
        if (!confirmed) return;

        var newClassName = Path.GetFileNameWithoutExtension(newFileName);

        var preview = await PreviewOffUiThreadAsync(
            () => ViewModel.PreviewRenameAsync(newPath, position.Value, newClassName));

        var dialog = new RefactoringPreviewDialog(preview);
        await dialog.ShowDialog(this);
        if (!dialog.Accepted) return;

        await ApplyExplorerClassRenameAsync(preview);
    }

    private async Task ApplyExplorerClassRenameAsync(Basalt.Workspace.Refactoring.RefactoringPreview preview)
    {
        if (!preview.CanApply)
        {
            ViewModel.WriteOutput(Localizer.Get(StringKeys.ExplorerOperationFailed, preview.Problem ?? preview.Title));
            return;
        }

        try
        {
            var outputs = new List<WinFormsResourcePublication.Output>();
            foreach (var change in preview.Changes)
            {
                var prepared = await VisualBasicSettingsOutput.PrepareTransformedAsync(
                    change.FilePath, _ => change.NewText);
                if (!string.Equals(prepared.OriginalText, change.OriginalText, StringComparison.Ordinal))
                {
                    ViewModel.WriteOutput(Localizer.Get(StringKeys.RenameChanged));
                    return;
                }

                outputs.Add(new WinFormsResourcePublication.Output(
                    prepared.CanonicalPath, prepared.Original, prepared.Updated));
            }

            var openDocuments = ViewModel.OpenDocuments
                .SelectMany(document => preview.Changes
                    .Where(change => PathIdentity.Same(document.FilePath, change.FilePath))
                    .Select(change => (Document: document, Change: change)))
                .ToArray();
            if (openDocuments.Any(entry => entry.Document.IsModified))
            {
                ViewModel.WriteOutput(Localizer.Get(StringKeys.RenameChanged));
                return;
            }

            await Task.Run(() => WinFormsResourcePublication.Publish(outputs));

            foreach (var (document, change) in openDocuments)
            {
                if (ViewModel.OpenDocuments.Contains(document) && document.Text == change.OriginalText)
                    document.RefreshCleanBuffer(change.NewText);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or System.Text.DecoderFallbackException or System.Text.EncoderFallbackException)
        {
            ViewModel.WriteOutput(Localizer.Get(StringKeys.ExplorerOperationFailed, exception.Message));
        }
    }

    /// <summary>
    /// Asks a Yes/No question — distinct from <see cref="ConfirmDeleteAsync"/>'s
    /// delete-flavoured wording, for a question that is not about deleting
    /// anything.
    /// </summary>
    private async Task<bool> ConfirmYesNoAsync(string title, string message)
    {
        var answered = false;

        var yes = new Button { Content = Localizer.Get(StringKeys.ButtonYes), IsDefault = true };
        var no = new Button { Content = Localizer.Get(StringKeys.ButtonNo), IsCancel = true };

        var dialog = new Window
        {
            Title = title,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false
        };

        yes.Click += (_, _) => { answered = true; dialog.Close(); };
        no.Click += (_, _) => dialog.Close();

        // Windows order: the primary action (Yes) leads, Cancel-flavoured No follows.
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(20),
            Spacing = 16,
            Children =
            {
                new TextBlock { Text = message, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                DialogButtons.Row(yes, no)
            }
        };

        await dialog.ShowDialog(this);

        return answered;
    }

    /// <summary>
    /// Deletes the selected file or folder after confirming, closes any open
    /// tab under it without a save prompt (there is nothing left on disk to
    /// save to), reopens the Roslyn workspace from disk so it sees the
    /// delete, and refreshes the tree.
    /// </summary>
    private async Task DeleteInExplorerAsync(SolutionTreeNode? node)
    {
        // Same defensive refusal as RenameInExplorerAsync, and for the same
        // node kinds.
        if (node is not { CanRenameOrDelete: true }) return;

        // Same defensive refusal as RenameInExplorerAsync while a debug
        // session is running, and for the same reason.
        if (_debug.IsRunning)
        {
            ViewModel.StatusMessage = Localizer.Get(StringKeys.ExplorerBlockedWhileDebugging);
            return;
        }

        var isDirectory = node.Kind == NodeKind.Folder;
        var path = node.Path;
        var name = Path.GetFileName(path);

        // Read before confirming: the confirmation itself needs to know
        // whether any affected tab has unsaved edits, since those are about
        // to be discarded along with the file and deserve their own warning
        // rather than the plain "this cannot be undone" delete carries when
        // there is nothing open to lose.
        var openDocuments = ViewModel.OpenDocuments
            .Where(d => IsAtOrUnder(d.FilePath, path)).ToList();
        var hasUnsavedChanges = openDocuments.Any(d => d.IsModified);

        var messageKey = (isDirectory, hasUnsavedChanges) switch
        {
            (true, true) => StringKeys.ExplorerDeleteFolderMessageUnsaved,
            (true, false) => StringKeys.ExplorerDeleteFolderMessage,
            (false, true) => StringKeys.ExplorerDeleteFileMessageUnsaved,
            (false, false) => StringKeys.ExplorerDeleteFileMessage
        };

        var confirmed = await ConfirmDeleteAsync(
            Localizer.Get(StringKeys.ExplorerDeleteTitle),
            Localizer.Get(messageKey, name));

        if (!confirmed) return;

        try
        {
            ExplorerFileOperations.Delete(path, isDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ViewModel.WriteOutput(Localizer.Get(StringKeys.ExplorerOperationFailed, ex.Message));
            return;
        }

        foreach (var document in openDocuments) ViewModel.CloseDocument(document);

        // Same reload as a rename, and for the same reason: see
        // RoslynLanguageService.ReloadAsync.
        await ViewModel.ReloadLanguageServiceAsync();

        ViewModel.Explorer.Refresh();
    }

    /// <summary>
    /// Moves a renamed, open document's breakpoint margin from its old path
    /// to its new one.
    ///
    /// Keyed by file path, and watched for by this exact path elsewhere
    /// (<see cref="MainWindow.ConnectDebugging"/>'s subscriptions read
    /// <c>editor.FilePath</c> live, but the dictionary entry does not move
    /// on its own). Without this a breakpoint set before the rename stops
    /// showing in the margin, which is still found by the old path. The
    /// breakpoints themselves move separately in
    /// <see cref="RenameInExplorerAsync"/>, for every file under the
    /// renamed path and not only the open ones, since a margin only exists
    /// for a file that happens to be open.
    /// </summary>
    private void RetargetMarginFor(string oldPath, string newPath)
    {
        if (_margins.Remove(oldPath, out var margin)) _margins[newPath] = margin;
    }

    /// <summary>Whether a path is the given folder itself, or sits anywhere under it.</summary>
    private static bool IsAtOrUnder(string path, string folder)
    {
        var full = Path.GetFullPath(path);
        var fullFolder = Path.GetFullPath(folder);

        if (string.Equals(full, fullFolder, PathComparison)) return true;

        return full.Length > fullFolder.Length
            && full.StartsWith(fullFolder, PathComparison)
            && full[fullFolder.Length] is '/' or '\\';
    }

    /// <summary>On Windows and macOS paths are case-insensitive, on Linux they are not.</summary>
    private static StringComparison PathComparison =>
        OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    /// <summary>Same comparison as <see cref="PathComparison"/>, as an <see cref="IEqualityComparer{T}"/>.</summary>
    private static StringComparer PathComparer =>
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    /// <summary>
    /// Asks the user to confirm a delete, with a button that says so rather
    /// than the generic confirmation's "Discard" — wrong verb for a file or
    /// folder that was never a pending change.
    /// </summary>
    private async Task<bool> ConfirmDeleteAsync(string title, string message, Window? owner = null)
    {
        var answered = false;

        var yes = new Button
        {
            Content = Localizer.Get(StringKeys.ExplorerDeleteConfirm),
            Classes = { "primary" },
            IsDefault = owner is null
        };
        var no = new Button
        {
            Content = Localizer.Get(StringKeys.ButtonCancel),
            IsDefault = owner is not null,
            IsCancel = true
        };

        var dialog = new Window
        {
            Title = title,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false
        };

        yes.Click += (_, _) => { answered = true; dialog.Close(); };
        no.Click += (_, _) => dialog.Close();

        // Windows order: the primary action (Delete) leads, Cancel follows.
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(20),
            Spacing = 16,
            Children =
            {
                new TextBlock { Text = message, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                DialogButtons.Row(yes, no)
            }
        };

        await dialog.ShowDialog(owner ?? this);

        return answered;
    }

    /// <summary>
    /// The folder a New File or New Folder command creates into: the node
    /// itself when it is already a folder, its containing folder otherwise
    /// (a project or source file is a node whose own path is a file), or
    /// the solution's folder when nothing is selected.
    /// </summary>
    private string? DirectoryFor(SolutionTreeNode? node)
    {
        if (node?.IsLinked == true) return null;

        if (node is null)
            return ViewModel.SolutionPath is { Length: > 0 } solution
                ? Path.GetDirectoryName(Path.GetFullPath(solution))
                : null;

        return node.Kind == NodeKind.Folder ? node.Path : Path.GetDirectoryName(node.Path);
    }

    /// <summary>What to tell the user about a name a filesystem check refused.</summary>
    private static string DescribeNameProblem(ExplorerFileOperations.NameProblem problem, string name) =>
        problem switch
        {
            ExplorerFileOperations.NameProblem.Empty => Localizer.Get(StringKeys.ExplorerNameEmpty),
            ExplorerFileOperations.NameProblem.InvalidCharacters =>
                Localizer.Get(StringKeys.ExplorerNameInvalid, name),
            ExplorerFileOperations.NameProblem.AlreadyExists =>
                Localizer.Get(StringKeys.ExplorerNameExists, name),
            _ => Localizer.Get(StringKeys.ExplorerOperationFailed, name)
        };
}
