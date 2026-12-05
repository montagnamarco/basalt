using Basalt.Core.Localization;
using Basalt.Core.Model;

namespace Basalt.Shell.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly HashSet<IdeDiagnostic> _restoreDiagnostics = new(ReferenceEqualityComparer.Instance);

    public async Task RestorePackagesAsync()
    {
        var selection = CurrentBuildSelection(wholeSolution: true);
        var target = selection.Target;
        if (target is null)
        {
            StatusMessage = Localizer.Get(StringKeys.StatusNoProject);
            return;
        }

        var restoring = Localizer.Get(StringKeys.StatusRestoringPackages);
        string? waitingMessage = null;
        BeginBusy();
        var operation = Operations.Start(restoring);
        try
        {
            using var gate = await BuildGate.AcquireAsync(Localizer.Get(StringKeys.GateBuild),
                holder =>
                {
                    waitingMessage = Localizer.Get(StringKeys.StatusWaitingForBuild, holder);
                    StatusMessage = waitingMessage;
                },
                operation.Token).ConfigureAwait(true);
            if (!SelectionIsCurrent()) return;

            StatusMessage = restoring;
            var result = await _buildService.RestoreAsync(target, selection.Configuration, selection.Platform, operation.Token).ConfigureAwait(true);
            if (!SelectionIsCurrent()) return;

            ReplaceRestoreDiagnostics(result.Diagnostics);
            if (result.Succeeded)
                await ReloadLanguageServiceAsync().ConfigureAwait(true);
            if (!SelectionIsCurrent()) return;

            StatusMessage = Localizer.Get(result.Succeeded
                ? StringKeys.StatusPackagesRestored
                : StringKeys.StatusPackageRestoreFailed);
        }
        catch (OperationCanceledException) when (operation.Token.IsCancellationRequested)
        {
            if (SelectionIsCurrent())
                StatusMessage = Localizer.Get(StringKeys.StatusPackageRestoreStopped);
        }
        finally
        {
            if (!SelectionIsCurrent() && ReferenceEquals(Operations.Current, operation)
                && (StatusMessage == restoring || StatusMessage == waitingMessage))
                StatusMessage = Localizer.Get(StringKeys.StatusPackageRestoreSelectionChanged);

            Operations.Finish(operation);
            EndBusy();
        }

        bool SelectionIsCurrent() =>
            selection == CurrentBuildSelection(wholeSolution: true);
    }

    private void ReplaceRestoreDiagnostics(IReadOnlyList<IdeDiagnostic> diagnostics)
    {
        if (_restoreDiagnostics.Count == 0 && diagnostics.Count == 0) return;

        var kept = Diagnostics.Where(diagnostic => !_restoreDiagnostics.Contains(diagnostic)).ToArray();
        _restoreDiagnostics.Clear();
        _restoreDiagnostics.UnionWith(diagnostics.Except(kept));
        Diagnostics.ReplaceAll(kept.Concat(_restoreDiagnostics));
    }
}
