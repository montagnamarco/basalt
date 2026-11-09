using Basalt.Core.Localization;
using Microsoft.CodeAnalysis;

namespace Basalt.Workspace.Refactoring;

internal static class PhysicalFileChanges
{
    internal static async Task<IReadOnlyList<FileChangePreview>> DescribeAsync(
        Solution original, Solution updated, CancellationToken cancellationToken = default)
    {
        var changedPaths = await FindChangedPhysicalPathsAsync(original, updated, cancellationToken).ConfigureAwait(false);
        var changes = new List<FileChangePreview>();
        foreach (var before in original.Projects.SelectMany(project => project.Documents))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (before.FilePath is not { Length: > 0 } path
                || !changedPaths.Contains(PathIdentity.Canonical(path))) continue;

            var originalText = await before.GetTextAsync(cancellationToken).ConfigureAwait(false);
            var after = updated.GetDocument(before.Id);
            var newText = after is null
                ? originalText
                : await after.GetTextAsync(cancellationToken).ConfigureAwait(false);

            // An unchanged or scoped-out linked document still owns the same
            // physical file. Its snapshot must agree before any edit is offered.
            changes.Add(new FileChangePreview(path, originalText.ToString(), newText.ToString()));
        }

        return changes;
    }

    private static async Task<HashSet<string>> FindChangedPhysicalPathsAsync(
        Solution original, Solution updated, CancellationToken cancellationToken)
    {
        var changedPaths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var projectChange in updated.GetChanges(original).GetProjectChanges())
        {
            foreach (var documentId in projectChange.GetChangedDocuments())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var before = original.GetDocument(documentId);
                var after = updated.GetDocument(documentId);
                if (before?.FilePath is not { Length: > 0 } path || after is null) continue;

                var originalText = await before.GetTextAsync(cancellationToken).ConfigureAwait(false);
                var newText = await after.GetTextAsync(cancellationToken).ConfigureAwait(false);
                if (originalText.ContentEquals(newText)) continue;

                changedPaths.Add(PathIdentity.Canonical(path));
            }
        }

        return changedPaths;
    }

    internal static RefactoringPreview CreatePreview(string title, IReadOnlyList<FileChangePreview> changes)
    {
        // Canonical paths already resolve aliases and on-disk spelling. Keep
        // ordinal equality so case-sensitive macOS directories retain both files.
        var changesByPath = new Dictionary<string, FileChangePreview>(StringComparer.Ordinal);
        var physicalChanges = new List<FileChangePreview>();
        foreach (var change in changes)
        {
            var path = PathIdentity.Canonical(change.FilePath);
            if (!changesByPath.TryGetValue(path, out var existing))
            {
                changesByPath.Add(path, change);
                physicalChanges.Add(change);
                continue;
            }

            // Several Roslyn document IDs can name one file. Selecting just
            // one differing proposal would silently lose another context's edit.
            if (existing.OriginalText != change.OriginalText || existing.NewText != change.NewText)
            {
                return RefactoringPreview.Refused(title,
                    Localizer.Get(StringKeys.RefactoringConflictingLinkedEdits, change.FilePath));
            }
        }

        return new RefactoringPreview(title, physicalChanges);
    }
}
