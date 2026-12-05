using Basalt.Core.Settings;
using Basalt.Workspace;
using Basalt.Workspace.Projects;

namespace Basalt.Shell.ViewModels;

public partial class MainWindowViewModel
{
    public IReadOnlyList<string> BuildConfigurations { get; private set; } = ["Debug", "Release"];
    private IReadOnlyList<(string Configuration, string Platform)> _solutionConfigurations = [];
    private IReadOnlyDictionary<string, IReadOnlyDictionary<string, (string Configuration, string Platform)>>
        _projectBuildConfigurations = new Dictionary<string, IReadOnlyDictionary<string, (string, string)>>();
    private string? _preferredBuildPlatform;

    public IReadOnlyList<string> BuildPlatforms => _solutionConfigurations
        .Where(option => option.Configuration.Equals(Configuration, StringComparison.OrdinalIgnoreCase))
        .Select(option => option.Platform)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray();

    public string? BuildPlatform
    {
        get
        {
            var platforms = BuildPlatforms;
            return platforms.FirstOrDefault(platform => platform.Equals(_preferredBuildPlatform, StringComparison.OrdinalIgnoreCase))
                ?? platforms.FirstOrDefault(platform => platform.Equals("Any CPU", StringComparison.OrdinalIgnoreCase))
                ?? platforms.FirstOrDefault();
        }
    }

    public async Task SelectBuildPlatformAsync(string platform)
    {
        if (!BuildPlatforms.Contains(platform, StringComparer.OrdinalIgnoreCase) || BuildPlatform == platform) return;

        _preferredBuildPlatform = platform;
        InvalidateConfigurationBuildOutputs();
        ClearBuildContextDiagnostics();
        InvalidateProjectDiagnostics();
        if (SolutionPath is not null && !_loadingSolution)
            await ReloadLanguageServiceAsync().ConfigureAwait(true);
    }

    private (string Configuration, string? Platform) StartupBuildConfiguration()
    {
        var platform = BuildPlatform ?? "Any CPU";
        if (StartupProject is { } project
            && _projectBuildConfigurations.TryGetValue(project, out var configurations)
            && configurations.TryGetValue($"{Configuration}|{platform}", out var mapped))
            return mapped;

        return (Configuration, null);
    }

    private async Task SetSolutionConfigurationsAsync(string path,
        IReadOnlyList<(string Configuration, string Platform)> configurations, SolutionSession? remembered)
    {
        _solutionConfigurations = configurations;
        _preferredBuildPlatform = remembered?.BuildPlatform;
        BuildConfigurations = configurations.Count > 0
            ? configurations.Select(option => option.Configuration).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
            : ["Debug", "Release"];
        var selected = BuildConfigurations.FirstOrDefault(option =>
            option.Equals(remembered?.BuildConfiguration, StringComparison.OrdinalIgnoreCase));
        selected ??= BuildConfigurations.FirstOrDefault(option =>
            option.Equals(Configuration, StringComparison.OrdinalIgnoreCase));
        if (selected is null && !SolutionFile.IsSolutionFile(path)) return;

        await ChangeConfigurationAsync(selected ?? BuildConfigurations[0]).ConfigureAwait(true);
    }

    private string? EditorBuildPlatform =>
        BuildPlatform is { } platform && !platform.Equals("Any CPU", StringComparison.OrdinalIgnoreCase)
            ? platform
            : null;

    private readonly SemaphoreSlim _languageServiceReloadGate = new(1, 1);
    internal Func<EditorDocumentViewModel, Task>? BeforeRestoringEditorBufferForTests { get; set; }

    private async Task OpenEditorProjectAsync(string path)
    {
        InvalidateProjectDiagnostics();
        await _languageServiceReloadGate.WaitAsync().ConfigureAwait(true);
        try
        {
            var configuration = Configuration;
            var platform = EditorBuildPlatform;
            await Task.Run(() => _languageService.OpenSolutionAsync(path, configuration, platform, CancellationToken.None)).ConfigureAwait(true);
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
        InvalidateConfigurationBuildOutputs();
        ClearBuildContextDiagnostics();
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
            (string Configuration, string? Platform) selection;
            do
            {
                selection = (Configuration, EditorBuildPlatform);
                await Task.Run(() => _languageService.ReloadAsync(selection.Configuration, selection.Platform, CancellationToken.None))
                    .ConfigureAwait(true);
                await ReapplyOpenBuffersAsync().ConfigureAwait(true);
                InvalidateProjectDiagnostics();
                await RefreshDiagnosticsOfAsync(OpenDocuments.ToList()).ConfigureAwait(true);

                // Selection can change while MSBuild runs or buffers are
                // restored. The completed request must reflect that selection.
            } while (selection != (Configuration, EditorBuildPlatform));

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
        var warnings = _languageService.ReferenceWarnings;
        if (warnings.Count > 0 || Diagnostics.Any(diagnostic => diagnostic.Id == RoslynLanguageService.MissingReferencesDiagnosticId))
            Diagnostics.ReplaceAll(Diagnostics.Where(diagnostic => diagnostic.Id != RoslynLanguageService.MissingReferencesDiagnosticId)
                .Concat(warnings));

        foreach (var warning in _languageService.LoadWarnings)
            AppendOutput($"[warning] {warning}");
    }
}
