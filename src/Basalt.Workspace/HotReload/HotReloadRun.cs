using System.Collections.Immutable;
using System.Diagnostics;
using Basalt.Workspace.Immediate;
using Microsoft.CodeAnalysis;

namespace Basalt.Workspace.HotReload;

/// <summary>Why a run could not be given hot reload.</summary>
public enum HotReloadStartFailure
{
    /// <summary>The language service does not have the project, or could not compile it.</summary>
    ProjectNotLoaded,

    /// <summary>No installed runtime matches the one the program targets.</summary>
    NoRuntime,

    /// <summary>
    /// The session found the compilation unusable: it has errors the build did not, or it is not the one the build
    /// used. <see cref="HotReloadRun.DisabledReason"/> says which.
    /// </summary>
    Disabled,
}

/// <summary>The outcome of <see cref="HotReloadRun.PrepareAsync"/>: the run, or the reason there is none.</summary>
public sealed record HotReloadStart(HotReloadRun? Run, HotReloadStartFailure? Failure);

/// <summary>
/// The hot reload of one run of a project: its <see cref="HotReloadSession"/> and the way saved edits reach it
/// from the language service.
/// </summary>
/// <remarks>
/// <para>
/// A run starts in two steps. <see cref="PrepareAsync"/> does what the launch needs (the hook, the program's
/// bytes, the pipe) and nothing that compiles. After the launch, <see cref="InitializeAsync"/> compiles the project
/// from the solution as it was at launch and builds the baseline, so the program starts without waiting for Roslyn.
/// </para>
/// <para>
/// Every apply compiles the language service's current text of all the files it holds, open and unsaved ones
/// included, not only the file whose save started it. The build's compiler constants are applied to the project
/// each time (<see cref="HotReloadBuildDefines.Apply"/>).
/// </para>
/// <para>
/// The saves that start an apply are those of the startup project and of the projects it references, directly or
/// not: the session answers an edit to a referenced project with a request to restart. Only the latest save needs
/// to be applied, since each apply carries every older edit, so a save still waiting for its turn when a newer one
/// arrives is dropped.
/// </para>
/// </remarks>
public sealed class HotReloadRun : IAsyncDisposable
{
    /// <summary>
    /// How long a save waits for the language service to hold its text. The editor pushes the text a moment after
    /// the file is written; when it never comes, the service has newer text and that is what is applied.
    /// </summary>
    private static readonly TimeSpan SavedTextLimit = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan SavedTextPollInterval = TimeSpan.FromMilliseconds(20);

    /// <summary>The startup project and everything it references, as the solution had them.</summary>
    private sealed record ProjectSet(ProjectId Startup, ImmutableHashSet<ProjectId> All);

    private readonly RoslynLanguageService _languageService;
    private readonly HotReloadSession _session;
    private readonly string _projectPath;

    // Never disposed: applies that are still waiting read its token, and it holds no timer or handle to release.
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _applyTurn = new(1, 1);
    private readonly TaskCompletionSource _initialized = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile ProjectSet? _projects;
    private Solution? _launchSolution;
    private int _latestSave;

    private HotReloadRun(RoslynLanguageService languageService, HotReloadSession session, string projectPath)
    {
        _languageService = languageService;
        _session = session;
        _projectPath = projectPath;
    }

    /// <summary>The variables to add to the launched program's environment.</summary>
    public IReadOnlyDictionary<string, string> Environment => _session.Environment;

    /// <summary>Whether the program has connected and the pipe still stands.</summary>
    public bool IsConnected => _session.IsConnected;

    /// <summary>Why the session cannot apply anything, once it knows; null while it can.</summary>
    public HotReloadDisabledReason? DisabledReason => _session.DisabledReason;

    /// <summary>The path or text that <see cref="DisabledReason"/> is about.</summary>
    public string? DisabledDetail => _session.DisabledDetail;

    /// <summary>
    /// Prepares the hot reload of a build that has just succeeded: finds the runtime, reads the program as built and
    /// opens the pipe. Nothing here compiles, so a launch can wait for it.
    /// </summary>
    /// <exception cref="HotReloadUnavailableException">The build has no portable PDB, or the agent did not compile.</exception>
    public static async Task<HotReloadStart> PrepareAsync(
        RoslynLanguageService languageService,
        string projectPath,
        string builtAssemblyPath,
        CancellationToken ct)
    {
        var runtime = SharedFrameworkLocator.Find(SharedFrameworkLocator.MajorOf(builtAssemblyPath, projectPath));

        if (runtime is null) return new HotReloadStart(null, HotReloadStartFailure.NoRuntime);

        var session = await HotReloadSession.PrepareAsync(builtAssemblyPath, runtime, ct).ConfigureAwait(false);

        return new HotReloadStart(new HotReloadRun(languageService, session, projectPath), null);
    }

    /// <summary>
    /// Keeps the language service's solution as it is now, to build the baseline from. Called at the moment of the
    /// launch, with nothing awaited since the build: a solution is immutable, so what the program was started from
    /// stays what the baseline is made of while the user goes on typing.
    /// </summary>
    public void TakeLaunchSnapshot() => _launchSolution = _languageService.CurrentSolution;

    /// <summary>
    /// Builds the baseline from the snapshot of <see cref="TakeLaunchSnapshot"/>, which is the part that needs
    /// Roslyn and so follows the launch. Null when the run is ready to apply edits. Saves wait for this to finish.
    /// </summary>
    /// <exception cref="OperationCanceledException">The run ended first.</exception>
    public async Task<HotReloadStartFailure?> InitializeAsync()
    {
        var launchSolution = _launchSolution;

        try
        {
            if (launchSolution is null) return HotReloadStartFailure.ProjectNotLoaded;

            return await Task.Run(() => InitializeCoreAsync(launchSolution)).ConfigureAwait(false);
        }
        finally
        {
            _initialized.TrySetResult();
        }
    }

    private async Task<HotReloadStartFailure?> InitializeCoreAsync(Solution launchSolution)
    {
        var projects = ResolveProjects(launchSolution);
        var project = projects is null ? null : launchSolution.GetProject(projects.Startup);

        if (projects is null || project is null) return HotReloadStartFailure.ProjectNotLoaded;

        var withDefines = HotReloadBuildDefines.Apply(project, _session.BuildDefines);
        var compilation = await withDefines.GetCompilationAsync(_lifetime.Token).ConfigureAwait(false);

        if (compilation is null) return HotReloadStartFailure.ProjectNotLoaded;

        // What the generators made names no file; the session is told which trees those are.
        var generated = await withDefines.GetSourceGeneratedDocumentsAsync(_lifetime.Token).ConfigureAwait(false);
        var generatedPaths = generated.Select(document => document.FilePath).OfType<string>().ToList();

        _projects = projects;
        await _session.InitializeAsync(compilation, generatedPaths, _lifetime.Token).ConfigureAwait(false);

        return _session.DisabledReason is null ? null : HotReloadStartFailure.Disabled;
    }

    /// <summary>The startup project and the projects it depends on, once and for all the saves of the run.</summary>
    private ProjectSet? ResolveProjects(Solution solution)
    {
        var startup = solution.Projects.FirstOrDefault(project => project.FilePath is not null
            && PathIdentity.Same(project.FilePath, _projectPath));

        if (startup is null) return null;

        var referenced = solution.GetProjectDependencyGraph().GetProjectsThatThisProjectTransitivelyDependsOn(startup.Id);

        return new ProjectSet(startup.Id, [startup.Id, .. referenced]);
    }

    /// <summary>
    /// The projects of the run in <paramref name="solution"/>. When the language service has reloaded the solution
    /// the ids of the launch no longer exist, and they are found again by the project's path.
    /// </summary>
    private ProjectSet? ProjectsIn(Solution solution)
    {
        var known = _projects;

        if (known is not null && solution.GetProject(known.Startup) is not null) return known;

        var resolved = ResolveProjects(solution);
        _projects = resolved;

        return resolved;
    }

    /// <summary>
    /// Applies the language service's text of the project once it holds the text just saved. Null when the file
    /// belongs to no project of the run, when a newer save took over, or when the project is gone. The work, the
    /// path comparison included, runs on the thread pool; the caller may be the interface thread.
    /// </summary>
    /// <exception cref="OperationCanceledException">The run ended.</exception>
    public Task<HotReloadResult?> ApplySavedAsync(string filePath, string savedText) =>
        Task.Run(() => ApplySavedCoreAsync(filePath, savedText));

    private async Task<HotReloadResult?> ApplySavedCoreAsync(string filePath, string savedText)
    {
        await _initialized.Task.WaitAsync(_lifetime.Token).ConfigureAwait(false);

        var documentId = FindDocument(filePath);

        if (documentId is null) return null;

        // Numbered once the file is known to matter: a save of an unrelated file must not drop a pending apply.
        var saveNumber = Interlocked.Increment(ref _latestSave);

        await WaitForLanguageServiceTextAsync(documentId, savedText).ConfigureAwait(false);
        await _applyTurn.WaitAsync(_lifetime.Token).ConfigureAwait(false);

        try
        {
            if (Volatile.Read(ref _latestSave) != saveNumber) return null;

            var solution = _languageService.CurrentSolution;
            var projects = solution is null ? null : ProjectsIn(solution);
            var project = projects is null ? null : solution!.GetProject(projects.Startup);

            if (project is null) return null;

            var compilation = await CompileAsync(project, _lifetime.Token).ConfigureAwait(false);

            if (compilation is null) return null;

            return await _session.ApplyAsync(compilation, _lifetime.Token).ConfigureAwait(false);
        }
        finally
        {
            _applyTurn.Release();
        }
    }

    private DocumentId? FindDocument(string filePath)
    {
        var solution = _languageService.CurrentSolution;
        var projects = solution is null ? null : ProjectsIn(solution);

        if (projects is null) return null;

        var fullPath = Path.GetFullPath(filePath);

        foreach (var projectId in projects.All)
        {
            var document = solution!.GetProject(projectId)?.Documents.FirstOrDefault(candidate =>
                candidate.FilePath is not null
                && string.Equals(Path.GetFullPath(candidate.FilePath), fullPath, PathIdentity.Comparison));

            if (document is not null) return document.Id;
        }

        return null;
    }

    private async Task WaitForLanguageServiceTextAsync(DocumentId documentId, string savedText)
    {
        var waited = Stopwatch.StartNew();

        while (waited.Elapsed < SavedTextLimit)
        {
            if (await LanguageServiceHasTextAsync(documentId, savedText).ConfigureAwait(false)) return;

            await Task.Delay(SavedTextPollInterval, _lifetime.Token).ConfigureAwait(false);
        }
    }

    private async Task<bool> LanguageServiceHasTextAsync(DocumentId documentId, string savedText)
    {
        var document = _languageService.CurrentSolution?.GetDocument(documentId);

        if (document is null) return true;

        var text = await document.GetTextAsync(_lifetime.Token).ConfigureAwait(false);

        return string.Equals(text.ToString(), savedText, StringComparison.Ordinal);
    }

    /// <summary>The project compiled with the constants of the build, which the workspace loses on some systems.</summary>
    private Task<Compilation?> CompileAsync(Project project, CancellationToken ct) =>
        HotReloadBuildDefines.Apply(project, _session.BuildDefines).GetCompilationAsync(ct);

    public async ValueTask DisposeAsync()
    {
        _lifetime.Cancel();
        await _session.DisposeAsync().ConfigureAwait(false);
    }
}
