using Basalt.Extensibility;
using Basalt.Workspace;
using Basalt.Workspace.Ai;
using Basalt.Workspace.Languages;
using Basalt.Workspace.Projects;
using Basalt.Workspace.SourceControl;
using Basalt.Workspace.Testing;

namespace Basalt.Mcp.Workspace;

/// <summary>
/// The workspace behind the tools: one folder, the solution opened in it and
/// the same services the IDE uses.
///
/// On its own there is no editor: the files on disk are the truth, and they
/// change behind the server's back (the client edits with its own tools), so
/// the language service is brought up to date before each question about code.
/// Inside the IDE the services are the IDE's and unsaved text comes first.
/// </summary>
internal sealed class WorkspaceSession : IAiWorkspaceHost, IDisposable
{
    private static readonly string[] SourceExtensions = [".vb", ".cs"];

    /// <summary>Files whose content decides what a project contains.</summary>
    private static readonly string[] ProjectExtensions = [".vbproj", ".csproj", ".props", ".targets", ".sln", ".slnx"];

    private static readonly string[] TemplateExtensions = [".vbhtml", ".vbrazor", ".vbpage"];

    private readonly RoslynFormattingService? _formatting;

    /// <summary>
    /// The root as the solution was opened, which the IDE's language service
    /// knows its files by; <see cref="RootDirectory"/> has every link resolved.
    /// </summary>
    private readonly string _serviceRoot;

    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private WorkspaceSnapshot? _loaded;

    public WorkspaceSession(string rootDirectory, string? solutionPath)
    {
        Sandbox = new AiWorkspaceSandbox(rootDirectory);

        _serviceRoot = Sandbox.Root;
        _formatting = new RoslynFormattingService();

        var compatibility = new WindowsDesktopCompatibilitySession();
        Roslyn = new RoslynLanguageService { Compatibility = compatibility };
        BuildGate = new BuildGate();
        Builds = new MsBuildBuildService { Compatibility = compatibility };
        Tests = new DotnetTestService(BuildGate) { Compatibility = compatibility };
        Languages = LanguageCatalog.CreateDefault(Roslyn, _formatting);
        Git = new GitSourceControlService(Sandbox.Root) { ListsFilesOfNewFolders = true };
        History = new GitHistoryReader(Sandbox.Root);

        if (solutionPath is not null) SolutionPath = ResolveSolution(solutionPath);
    }

    /// <summary>A session inside the IDE, on the solution it has open.</summary>
    public WorkspaceSession(EditorServices services)
    {
        var solution = Path.GetFullPath(services.SolutionPath);
        _serviceRoot = Directory.Exists(solution) ? solution : Path.GetDirectoryName(solution)!;
        Sandbox = new AiWorkspaceSandbox(_serviceRoot);
        Editor = services.Editor;
        SolutionPath = PathIdentity.Canonical(solution);

        Roslyn = services.Roslyn;
        Languages = services.Languages;
        BuildGate = services.BuildGate;

        // Its own runners: the IDE's report to panels the user is reading.
        Builds = new MsBuildBuildService { Compatibility = services.Compatibility };
        Tests = new DotnetTestService(BuildGate) { Compatibility = services.Compatibility };
        Git = new GitSourceControlService(Sandbox.Root) { ListsFilesOfNewFolders = true };
        History = new GitHistoryReader(Sandbox.Root);
    }

    /// <summary>The IDE around the server, or null when it runs on its own.</summary>
    public IEditorHost? Editor { get; }

    public string RootDirectory => Sandbox.Root;

    public AiWorkspaceSandbox Sandbox { get; }

    public RoslynLanguageService Roslyn { get; }

    public LanguageRegistry Languages { get; }

    public MsBuildBuildService Builds { get; }

    public DotnetTestService Tests { get; }

    /// <summary>Builds, tests and runs share the obj folders, so they go one at a time.</summary>
    public BuildGate BuildGate { get; }

    public GitSourceControlService Git { get; }

    public GitHistoryReader History { get; }

    /// <summary>The solution or project chosen, before or after it has been loaded.</summary>
    public string? SolutionPath { get; private set; }

    public bool IsLoaded => Editor is not null || Volatile.Read(ref _loaded) is not null;

    /// <summary>Solutions and projects in the root, solutions first and the shallowest first.</summary>
    public IReadOnlyList<string> FindOpenable() =>
        [.. AiWorkspaceTools.EnumerateFiles(RootDirectory)
            .Where(SolutionFile.IsOpenable)
            .OrderBy(path => SolutionFile.IsSolutionFile(path) ? 0 : 1)
            .ThenBy(path => path.Count(character => character == Path.DirectorySeparatorChar))
            .ThenBy(path => path, StringComparer.Ordinal)];

    /// <summary>Loads another solution or project of the workspace.</summary>
    public async Task OpenAsync(string path, CancellationToken ct)
    {
        var solution = ResolveSolution(path);

        await _loadGate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            SolutionPath = solution;
            await LoadAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _loadGate.Release();
        }
    }

    /// <summary>
    /// Makes the language service agree with the files on disk: loads the
    /// solution the first time, reloads it when projects or the set of source
    /// files changed, and otherwise hands over the files whose text did.
    /// </summary>
    public async Task EnsureCurrentAsync(CancellationToken ct)
    {
        await _loadGate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            if (Editor is not null)
            {
                await FollowEditorAsync(Editor, ct).ConfigureAwait(false);
                return;
            }

            SolutionPath ??= DefaultSolution();

            var current = TakeSnapshot();

            if (_loaded is null || !_loaded.HasSameStructure(current))
            {
                await LoadAsync(ct).ConfigureAwait(false);
                return;
            }

            foreach (var path in _loaded.ChangedSources(current))
            {
                var text = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
                await Roslyn.UpdateDocumentAsync(path, text, ct).ConfigureAwait(false);
            }

            Volatile.Write(ref _loaded, current);
        }
        finally
        {
            _loadGate.Release();
        }
    }

    /// <summary>A file's text as the user sees it: the open editor's, else the disk's.</summary>
    public async Task<string> ReadTextAsync(string fullPath, CancellationToken ct)
    {
        var buffers = await SnapshotOpenBuffersAsync(ct).ConfigureAwait(false);

        return buffers.TryGetValue(fullPath, out var edited)
            ? edited
            : await File.ReadAllTextAsync(fullPath, ct).ConfigureAwait(false);
    }

    /// <summary>A path a service returned, relative to the root as callers name it.</summary>
    public string RelativeOf(string path) => Sandbox.Relative(PathIdentity.Canonical(path));

    /// <summary>A file as the language providers take it, with the language service up to date.</summary>
    public async Task<(LanguageDocument Document, ILanguageProvider Language)> OpenDocumentAsync(
        string path, CancellationToken ct)
    {
        var fullPath = Sandbox.Resolve(path);

        if (!File.Exists(fullPath)) throw new AiToolException($"'{path}' does not exist.");

        var language = Languages.ForFile(fullPath)
            ?? throw new AiToolException(
                $"There is no language service for '{Path.GetExtension(fullPath)}' files. "
              + $"Supported: {string.Join(", ", Languages.KnownExtensions)}.");

        await EnsureCurrentAsync(ct).ConfigureAwait(false);

        var text = await ReadTextAsync(fullPath, ct).ConfigureAwait(false);
        return (new LanguageDocument(ToServicePath(fullPath), text), language);
    }

    /// <summary>
    /// The project a tool works on: the one named, or the one the solution starts.
    /// </summary>
    public string ResolveProject(string? path)
    {
        if (path is not null)
        {
            var named = Sandbox.Resolve(path);

            return File.Exists(named) && SolutionFile.IsProjectFile(named)
                ? named
                : throw new AiToolException($"'{path}' is not an existing project file.");
        }

        SolutionPath ??= DefaultSolution();

        return ProjectCatalog.StartupProjectOf(SolutionPath)
            ?? throw new AiToolException("The solution has no project; name one with 'project'.");
    }

    /// <summary>What a build works on: a project or solution named, or the open solution.</summary>
    public string ResolveBuildTarget(string? path) =>
        path is null ? SolutionPath ??= DefaultSolution() : ResolveSolution(path);

    /// <summary>Whether a path the services returned may be shown: inside the root and not a secret.</summary>
    public bool IsVisible(string path)
    {
        try
        {
            _ = Sandbox.Resolve(path);
            return true;
        }
        catch (AiToolException)
        {
            return false;
        }
    }

    // What AiWorkspaceTools asks its host

    /// <summary>The open editors' text by path, spelled from the root; empty without an IDE.</summary>
    public async Task<IReadOnlyDictionary<string, string>> SnapshotOpenBuffersAsync(CancellationToken ct)
    {
        if (Editor is null) return new Dictionary<string, string>();

        var buffers = await Editor.SnapshotBuffersAsync(ct).ConfigureAwait(false);

        return buffers.ToDictionary(buffer => ToRootPath(buffer.Key), buffer => buffer.Value, PathIdentity.Comparer);
    }

    public async Task<IReadOnlyList<AiDiagnosticInfo>> GetDiagnosticsAsync(string? fullPath, CancellationToken ct)
    {
        await EnsureCurrentAsync(ct).ConfigureAwait(false);

        var paths = fullPath is null ? CheckedFiles() : [fullPath];
        var found = new List<AiDiagnosticInfo>();

        foreach (var path in paths)
        {
            ct.ThrowIfCancellationRequested();

            if (Languages.ForFile(path)?.Diagnostics is not { } provider)
            {
                if (fullPath is null) continue;
                throw new AiToolException($"'{Path.GetExtension(path)}' files are not checked; build the project instead.");
            }

            if (!File.Exists(path)) throw new AiToolException($"'{Sandbox.Relative(path)}' does not exist.");

            var text = await ReadTextAsync(path, ct).ConfigureAwait(false);
            var diagnostics = await provider
                .GetDiagnosticsAsync(new LanguageDocument(ToServicePath(path), text), ct)
                .ConfigureAwait(false);

            found.AddRange(diagnostics
                .Where(item => item.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning)
                .Select(item => new AiDiagnosticInfo(
                    item.Id, item.Message, item.Severity.ToString(), path,
                    item.Range.Start.Line, item.Range.Start.Column)));
        }

        // A project that did not load reports nothing, which reads as "no errors".
        var warnings = Roslyn.LoadWarnings
            .Select(warning => new AiDiagnosticInfo("LOAD", warning, "Warning", null, 0, 0));

        return [.. found.OrderBy(item => item.Severity == "Error" ? 0 : 1), .. warnings];
    }

    public async Task<IReadOnlyList<AiSymbolInfo>> FindSymbolsAsync(string name, CancellationToken ct)
    {
        await EnsureCurrentAsync(ct).ConfigureAwait(false);

        var found = await Roslyn.SearchSymbolDetailsAsync(name, ct).ConfigureAwait(false);

        return [.. found.Select(symbol => new AiSymbolInfo(
            symbol.Container is { Length: > 0 } container ? $"{container}.{symbol.Name}" : symbol.Name,
            symbol.Kind.ToString(),
            PathIdentity.Canonical(symbol.Location.FilePath),
            symbol.Location.Range.Start.Line,
            symbol.Location.Range.Start.Column))];
    }

    public void Dispose()
    {
        Tests.StopAll();
        _loadGate.Dispose();

        // The IDE's own services outlive this session.
        if (Editor is not null) return;

        Roslyn.Dispose();
        _formatting?.Dispose();
    }

    /// <summary>The solution's own source files, and the templates in its projects' folders.</summary>
    private IReadOnlyList<string> CheckedFiles()
    {
        if (Roslyn.CurrentSolution is not { } solution) return [];

        var projectFolders = solution.Projects
            .Select(project => Path.GetDirectoryName(project.FilePath))
            .OfType<string>()
            .Distinct(PathIdentity.Comparer)
            .Select(folder => ToRootPath(folder) + Path.DirectorySeparatorChar)
            .ToList();

        var documents = solution.Projects
            .SelectMany(project => project.Documents)
            .Select(document => document.FilePath)
            .OfType<string>()
            .Select(ToRootPath)
            .ToHashSet(PathIdentity.Comparer);

        // Walking the folder leaves out what the build generates under obj.
        return [.. AiWorkspaceTools.EnumerateFiles(RootDirectory)
            .Where(path => documents.Contains(path)
                || (HasExtension(path, TemplateExtensions)
                    && projectFolders.Any(folder => path.StartsWith(folder, PathIdentity.Comparison))))
            .Order(StringComparer.Ordinal)];
    }

    private string DefaultSolution()
    {
        var candidates = FindOpenable();
        if (candidates.Count == 0) throw new AiToolException("The workspace has no solution or project file.");

        var solutions = candidates.Where(SolutionFile.IsSolutionFile).ToList();
        var choices = solutions.Count > 0 ? solutions : candidates;
        var depth = Depth(choices[0]);

        // Several at the same level are a choice, and guessing answers
        // questions about the wrong program.
        if (choices.Count(path => Depth(path) == depth) > 1)
        {
            throw new AiToolException(
                "The workspace has several solutions or projects. Call open_solution with one of: "
              + string.Join(", ", choices.Take(20).Select(Sandbox.Relative)));
        }

        return choices[0];

        static int Depth(string path) => path.Count(character => character == Path.DirectorySeparatorChar);
    }

    private string ResolveSolution(string path)
    {
        var fullPath = Sandbox.Resolve(path);

        return File.Exists(fullPath) && SolutionFile.IsOpenable(fullPath)
            ? fullPath
            : throw new AiToolException($"'{path}' is not an existing solution or project file.");
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        Volatile.Write(ref _loaded, null);

        // Taken before loading: a file saved meanwhile then counts as changed.
        var snapshot = TakeSnapshot();
        await Roslyn.OpenSolutionAsync(SolutionPath!, ct).ConfigureAwait(false);
        Volatile.Write(ref _loaded, snapshot);
    }

    /// <summary>
    /// Gives the IDE's language service the editors' text, which it otherwise
    /// gets only after a typing pause, and the closed files changed on disk.
    /// Loading and reloading the solution stay the IDE's.
    /// </summary>
    private async Task FollowEditorAsync(IEditorHost editor, CancellationToken ct)
    {
        if (Roslyn.CurrentSolution is null)
            throw new AiToolException("Basalt is still loading the solution. Try again in a moment.");

        var buffers = await PushBuffersAsync(editor, ct).ConfigureAwait(false);

        var current = TakeSnapshot();
        var open = buffers.Keys.Select(PathIdentity.Canonical).ToHashSet(PathIdentity.Comparer);

        foreach (var path in (_loaded?.ChangedSources(current) ?? []).Where(path => !open.Contains(path)))
        {
            var text = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
            await Roslyn.UpdateDocumentAsync(ToServicePath(path), text, ct).ConfigureAwait(false);
        }

        Volatile.Write(ref _loaded, current);
    }

    /// <summary>
    /// After a tool, gives the language service the editors' text once more.
    /// The providers send it the text they were asked about, which the user
    /// may have typed past, and the IDE would show it as coloured and checked
    /// until the next keystroke.
    /// </summary>
    public async Task LeaveServiceCurrentAsync()
    {
        if (Editor is not { } editor) return;

        try
        {
            await PushBuffersAsync(editor, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error) when (error is AiToolException or ObjectDisposedException)
        {
            // Another solution is open, whose texts are not this session's to
            // send, or the window is closing.
        }
    }

    /// <summary>
    /// The user types while this runs, and the IDE sends the newer text on its
    /// own: this snapshot, arriving after it, would take the language service
    /// back. So the text is looked at again until what was sent is current.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, string>> PushBuffersAsync(IEditorHost editor, CancellationToken ct)
    {
        const int attempts = 5;
        var sent = new Dictionary<string, string>(StringComparer.Ordinal);

        for (var attempt = 0; attempt < attempts; attempt++)
        {
            var buffers = await editor.SnapshotBuffersAsync(ct).ConfigureAwait(false);

            var newer = buffers
                .Where(buffer => !sent.TryGetValue(buffer.Key, out var known) || known != buffer.Value)
                .ToList();

            if (newer.Count == 0) break;

            foreach (var (path, text) in newer)
            {
                await Roslyn.UpdateDocumentAsync(path, text, ct).ConfigureAwait(false);
                sent[path] = text;
            }
        }

        return sent;
    }

    /// <summary>A path of the workspace, spelled as the IDE has it open.</summary>
    public string ToServicePath(string path) => Rebase(path, Sandbox.Root, _serviceRoot);

    private string ToRootPath(string path) => Rebase(path, _serviceRoot, Sandbox.Root);

    private static string Rebase(string path, string from, string to) =>
        path.StartsWith(from + Path.DirectorySeparatorChar, PathIdentity.Comparison) ? to + path[from.Length..] : path;

    private WorkspaceSnapshot TakeSnapshot()
    {
        var sources = new Dictionary<string, DateTime>(PathIdentity.Comparer);
        var projects = new Dictionary<string, DateTime>(PathIdentity.Comparer);

        foreach (var path in AiWorkspaceTools.EnumerateFiles(RootDirectory))
        {
            if (HasExtension(path, SourceExtensions))
            {
                sources[path] = File.GetLastWriteTimeUtc(path);
                continue;
            }

            if (!HasExtension(path, ProjectExtensions)) continue;

            projects[path] = File.GetLastWriteTimeUtc(path);

            // A restore changes which references resolve without touching the project.
            var assets = Path.Combine(Path.GetDirectoryName(path)!, "obj", "project.assets.json");
            if (File.Exists(assets)) projects[assets] = File.GetLastWriteTimeUtc(assets);
        }

        return new WorkspaceSnapshot(sources, projects);
    }

    private static bool HasExtension(string path, string[] extensions) =>
        extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);
}
