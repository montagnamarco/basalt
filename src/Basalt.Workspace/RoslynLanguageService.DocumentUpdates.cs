using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Basalt.Workspace;

public sealed partial class RoslynLanguageService
{
    /// <inheritdoc />
    public async Task UpdateDocumentAsync(string filePath, string text, CancellationToken ct = default)
    {
        // Acquire before dispatch so worker scheduling cannot reorder edits
        // submitted consecutively by the editor on the interface thread.
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        bool applied;
        try
        {
            applied = await Task.Run(() => UpdateLinkedDocumentsAsync(filePath, text, ct), ct)
                .ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        if (applied) DocumentTextChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task<bool> UpdateLinkedDocumentsAsync(string filePath, string text, CancellationToken cancellationToken)
    {
        if (_workspace is null || Current is not { } solution) return false;

        var documentIds = FindDocumentIds(solution, filePath).ToArray();
        var newText = SourceText.From(text);
        var applied = false;
        foreach (var documentId in documentIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = await solution.GetDocument(documentId)!
                .GetTextAsync(cancellationToken).ConfigureAwait(false);
            if (current.ContentEquals(newText)) continue;

            solution = solution.WithDocumentText(documentId, newText, PreservationMode.PreserveIdentity);
            applied = true;
        }

        // A physical file can have a different document in each project.
        // Publish all linked contexts together, only after cancellation checks;
        // applying the solution to MSBuildWorkspace would also save the file.
        cancellationToken.ThrowIfCancellationRequested();
        if (applied) _edited = solution;
        return applied;
    }

    private static IEnumerable<DocumentId> FindDocumentIds(Solution solution, string filePath)
    {
        var fullPath = Path.GetFullPath(filePath);
        return solution.Projects
            .SelectMany(project => project.Documents)
            .Where(document => document.FilePath is not null
                && string.Equals(Path.GetFullPath(document.FilePath), fullPath, PathComparison))
            .Select(document => document.Id);
    }
}
