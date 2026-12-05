namespace Basalt.Shell.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly Dictionary<
        (long Generation, string Path, bool InDesigner, string? ProjectPath, string? LinkedProjectFilePath), Task>
        _pendingExplorerOpens = [];

    /// <summary>Opens a form in its generated designer and other files in their usual view.</summary>
    public Task OpenExplorerNodeAsync(SolutionTreeNode node)
    {
        if (node.DesignerPath is not null || node.Kind == NodeKind.XamlFile)
            return OpenExplorerDesignerAsync(node);

        return OpenExplorerCodeAsync(node);
    }

    /// <summary>Opens the handwritten code behind a form.</summary>
    public async Task OpenExplorerCodeAsync(SolutionTreeNode node)
    {
        var contextChanged = node.IsLinked && node.Kind == NodeKind.SourceFile
            && node.OwningProjectPath is { } projectPath
            && _languageService.SelectLinkedDocumentProject(node.Path, projectPath);

        await OpenExplorerFileAsync(node.Path, inDesigner: false).ConfigureAwait(true);
        if (contextChanged && FindOpenDocument(node.Path, inDesigner: false) is { } document)
            await RefreshDiagnosticsAsync(document).ConfigureAwait(true);
    }

    internal string? LinkedEditorProjectName => ActiveDocument is { OpenInDesigner: false } document
        ? _languageService.LinkedDocumentProjectName(document.FilePath)
        : null;

    internal IReadOnlyList<string> LinkedEditorVariants(EditorDocumentViewModel document) =>
        document.OpenInDesigner ? [] : _languageService.LinkedDocumentVariants(document.FilePath);

    internal async Task SelectLinkedEditorVariantAsync(EditorDocumentViewModel document, string variant)
    {
        if (ActiveDocument != document || !LinkedEditorVariants(document).Contains(variant, StringComparer.Ordinal)
            || _languageService.EditorDocumentProjectPath(document.FilePath) is not { } projectPath
            || !_languageService.SelectLinkedDocumentProject(document.FilePath, projectPath, variant))
            return;

        ActivateDocument(document);
        await RefreshDiagnosticsAsync(document).ConfigureAwait(true);
    }

    /// <summary>Explicitly opens the design surface for a designable file.</summary>
    public Task OpenExplorerDesignerAsync(SolutionTreeNode node) =>
        OpenExplorerFileAsync(node.DesignerPath ?? node.Path, inDesigner: true, node.OwningProjectPath,
            node.Kind == NodeKind.XamlFile ? node.LinkedProjectFilePath : null);

    private Task OpenExplorerFileAsync(string path, bool inDesigner, string? projectPath = null,
        string? linkedProjectFilePath = null)
    {
        var designerProject = inDesigner ? projectPath : null;
        var key = (_documentOpenGeneration, path, inDesigner, designerProject, linkedProjectFilePath);
        lock (_pendingExplorerOpens)
        {
            if (_pendingExplorerOpens.TryGetValue(key, out var pending)) return pending;

            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingExplorerOpens.Add(key, completion.Task);
            _ = CompleteAsync();
            return completion.Task;

            async Task CompleteAsync()
            {
                try
                {
                    await OpenFileAsync(path, inDesigner, designerProject, linkedProjectFilePath).ConfigureAwait(true);
                    completion.SetResult();
                }
                catch (Exception exception)
                {
                    completion.SetException(exception);
                }
                finally
                {
                    lock (_pendingExplorerOpens) _pendingExplorerOpens.Remove(key);
                }
            }
        }
    }
}
