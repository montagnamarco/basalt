using Basalt.Workspace;

namespace Basalt.Shell.ViewModels;

public partial class MainWindowViewModel
{
    private readonly SemaphoreSlim _languageServiceReloadGate = new(1, 1);
    internal Func<EditorDocumentViewModel, Task>? BeforeRestoringEditorBufferForTests { get; set; }

    private async Task OpenEditorProjectAsync(string path)
    {
        InvalidateProjectDiagnostics();
        await _languageServiceReloadGate.WaitAsync().ConfigureAwait(true);
        try
        {
            var configuration = Configuration;
            await Task.Run(() => _languageService.OpenSolutionAsync(path, configuration)).ConfigureAwait(true);
        }
        finally
        {
            _languageServiceReloadGate.Release();
        }
    }

    /// <summary>Changes the build selection and reevaluates the editor without saving its buffers.</summary>
    public async Task ChangeConfigurationAsync(string configuration)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configuration);
        if (Configuration == configuration) return;

        Configuration = configuration;
        InvalidateProjectDiagnostics();
        if (SolutionPath is null || _loadingSolution) return;

        await ReloadLanguageServiceAsync().ConfigureAwait(true);
    }

    /// <summary>Reloads evaluated project context and reapplies every open editor buffer in memory.</summary>
    /// <remarks>
    /// Reopening reads saved text for the whole solution. Restore all open
    /// buffers, including unrelated files, without applying workspace changes
    /// to disk or adding explicit Compile items for files already in SDK globs.
    /// </remarks>
    public async Task ReloadLanguageServiceAsync()
    {
        InvalidateProjectDiagnostics();
        await _languageServiceReloadGate.WaitAsync().ConfigureAwait(true);
        try
        {
            string configuration;
            do
            {
                configuration = Configuration;
                await Task.Run(() => _languageService.ReloadAsync(configuration)).ConfigureAwait(true);
                await ReapplyOpenBuffersAsync().ConfigureAwait(true);
                InvalidateProjectDiagnostics();
                await RefreshDiagnosticsOfAsync(OpenDocuments.ToList()).ConfigureAwait(true);

                // Selection can change while MSBuild runs or buffers are
                // restored. The completed request must reflect that selection.
            } while (configuration != Configuration);

            ReportEditorProjectWarnings();
        }
        finally
        {
            _languageServiceReloadGate.Release();
        }
    }

    private async Task ReapplyOpenBuffersAsync()
    {
        foreach (var document in OpenDocuments.ToList())
        {
            if (BeforeRestoringEditorBufferForTests is { } beforeRestore)
                await beforeRestore(document).ConfigureAwait(true);

            await RestoreCurrentEditorBufferAsync(document.FilePath).ConfigureAwait(true);
        }
    }

    private async Task RestoreCurrentEditorBufferAsync(string path)
    {
        while (true)
        {
            var document = OpenDocuments.FirstOrDefault(candidate => PathIdentity.Comparer.Equals(candidate.FilePath, path));
            if (document is null)
            {
                await ForgetDiscardedEditAsync(path).ConfigureAwait(true);
                if (!OpenDocuments.Any(candidate => PathIdentity.Comparer.Equals(candidate.FilePath, path))) return;

                continue;
            }

            var text = document.Text;
            await _languageService.UpdateDocumentAsync(path, text).ConfigureAwait(true);
            if (OpenDocuments.Contains(document)
                && PathIdentity.Comparer.Equals(document.FilePath, path)
                && document.Text == text) return;
        }
    }

    private void ReportEditorProjectWarnings()
    {
        foreach (var warning in _languageService.LoadWarnings)
            AppendOutput($"[warning] {warning}");
    }
}
