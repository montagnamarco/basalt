using Avalonia.Threading;
using AvaloniaEdit;
using Basalt.Mcp.Workspace;
using Basalt.Shell.Controls;
using Basalt.Shell.ViewModels;
using Basalt.Workspace;
using Basalt.Workspace.Ai;

namespace Basalt.Shell.Agents;

/// <summary>
/// What an external agent sees of the running IDE, and how its changes reach
/// the user: on the assistant's own card, through its own accept path.
///
/// Called from the server's threads. Everything here reads or changes the
/// interface, so it crosses to its thread, and the answer comes back off it:
/// the compiler work that follows must not run there.
/// </summary>
internal sealed class McpEditorHost(
    MainWindowViewModel viewModel,
    AiChatPanel panel,
    string solutionPath,
    Func<TextEditor?> currentEditor,
    Func<string, int, int, Task> open,
    Action showReview) : IEditorHost
{
    public Task<IReadOnlyDictionary<string, string>> SnapshotBuffersAsync(CancellationToken ct) =>
        OnInterfaceThreadAsync(() =>
        {
            var buffers = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var document in TextDocuments()) buffers[document.FilePath] = document.Text;

            return Task.FromResult<IReadOnlyDictionary<string, string>>(buffers);
        }, ct);

    public Task<EditorState> GetStateAsync(CancellationToken ct) =>
        OnInterfaceThreadAsync(() => Task.FromResult(ReadState()), ct);

    public Task ShowAsync(string fullPath, int line, int column, CancellationToken ct) =>
        OnInterfaceThreadAsync(async () =>
        {
            await open(fullPath, line, column);
            return true;
        }, ct);

    public async Task ReviewAsync(AiChangeSet changes, CancellationToken ct)
    {
        await OnInterfaceThreadAsync(async () =>
        {
            await ReviewOnInterfaceThreadAsync(changes, ct);
            return true;

            // Not cut short by the token: a file being applied is finished first.
        }, CancellationToken.None).ConfigureAwait(false);

        ct.ThrowIfCancellationRequested();
    }

    private EditorState ReadState()
    {
        var active = viewModel.ActiveDocument;
        // With the designer's tabs, whose next save writes their file too.
        var documents = viewModel.OpenDocuments.Where(document => !document.IsReadOnly).ToList();
        var openFiles = documents.Select(document => document.FilePath).Distinct().ToList();
        var unsaved = documents.Where(document => document.IsModified).Select(document => document.FilePath).ToList();

        if (active is null || active.OpenInDesigner || currentEditor() is not { } editor)
            return new EditorState(active?.FilePath, 1, 1, "", 0, 0, openFiles, unsaved);

        var selection = editor.TextArea.Selection;
        var start = editor.Document.GetLocation(editor.SelectionStart);
        var end = editor.Document.GetLocation(editor.SelectionStart + editor.SelectionLength);

        return new EditorState(
            active.FilePath, editor.TextArea.Caret.Line, editor.TextArea.Caret.Column,
            selection.IsEmpty ? "" : editor.SelectedText, start.Line, end.Line,
            openFiles, unsaved);
    }

    private async Task ReviewOnInterfaceThreadAsync(AiChangeSet changes, CancellationToken ct)
    {
        // A file the user was already editing stays theirs to save; the
        // others are saved once accepted, because the agent builds and reads
        // the files on disk.
        var editedByUser = viewModel.OpenDocuments
            .Where(document => document.IsModified)
            .ToHashSet();

        var decided = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        void CheckDecided(object? sender, EventArgs e)
        {
            if (changes.Files.All(file => file.State is not (AiChangeState.Pending or AiChangeState.Applying)))
                decided.TrySetResult();
        }

        // Clearing the conversation takes the card away, and with it the only way to answer.
        void RejectPending(object? sender, EventArgs e)
        {
            foreach (var file in changes.Pending) changes.MarkRejected(file);
        }

        changes.Changed += CheckDecided;
        panel.Cleared += RejectPending;

        try
        {
            panel.AppendChanges(changes);
            showReview();

            using var cancelled = ct.Register(
                () => Dispatcher.UIThread.Post(() => RejectPending(null, EventArgs.Empty)));

            CheckDecided(null, EventArgs.Empty);
            await decided.Task.ConfigureAwait(true);
        }
        finally
        {
            changes.Changed -= CheckDecided;
            panel.Cleared -= RejectPending;
        }

        foreach (var file in changes.Files.Where(file => file.State == AiChangeState.Accepted))
        {
            var candidates = TextDocuments().Select(document => (Document: document, document.FilePath)).ToList();

            // Comparing the paths follows links on disk, which is not for the interface thread.
            var document = await Task.Run(() => candidates
                .FirstOrDefault(candidate => PathIdentity.Same(candidate.FilePath, file.FilePath))
                .Document);

            // One that cannot be saved stays modified in its tab, and the agent is told it is not saved.
            if (document is not null && !editedByUser.Contains(document)) await SaveAsync(document);
        }
    }

    private async Task SaveAsync(EditorDocumentViewModel document)
    {
        try
        {
            await viewModel.SaveDocumentWithStatusAsync(document);
        }
        catch (Exception error)
        {
            viewModel.WriteOutput($"[agent] {document.FileName}: {error.Message}");
        }
    }

    private IEnumerable<EditorDocumentViewModel> TextDocuments() =>
        viewModel.OpenDocuments.Where(document => document is { OpenInDesigner: false, IsReadOnly: false });

    private async Task<T> OnInterfaceThreadAsync<T>(Func<Task<T>> work, CancellationToken ct)
    {
        // Awaiting the dispatcher's own operation could go on on its thread.
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                // The services behind the server follow the window to its next
                // solution, while the agent still works on this one.
                if (!string.Equals(viewModel.SolutionPath, solutionPath, StringComparison.Ordinal))
                    throw new AiToolException("Basalt has another solution open now. Start the agent again from its menu.");

                result.TrySetResult(await work());
            }
            catch (Exception error)
            {
                result.TrySetException(error);
            }
        });

        return await result.Task.WaitAsync(ct).ConfigureAwait(false);
    }
}
