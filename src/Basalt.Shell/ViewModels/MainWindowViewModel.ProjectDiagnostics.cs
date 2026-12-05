using Basalt.Workspace;

namespace Basalt.Shell.ViewModels;

public sealed partial class MainWindowViewModel
{
    private int _projectEvaluationGeneration;

    private void ClearBuildContextDiagnostics()
    {
        Diagnostics.Clear();
        _restoreDiagnostics.Clear();
    }

    private void InvalidateProjectDiagnostics()
    {
        Interlocked.Increment(ref _projectEvaluationGeneration);
        var checkedPaths = OpenDocuments
            .Where(document => !document.OpenInDesigner && !document.IsReadOnly && IsChecked(document.FilePath))
            .Select(document => document.FilePath)
            .ToHashSet(PathIdentity.Comparer);
        if (checkedPaths.Count == 0) return;

        // Build results for other files remain the last build's evidence.
        // Live problems for open source files belong to the project evaluation.
        Diagnostics.ReplaceAll(Diagnostics.Where(diagnostic =>
            diagnostic.FilePath is null || !checkedPaths.Contains(diagnostic.FilePath)));
    }
}
