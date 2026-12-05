using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Basalt.Core.Model;
using Basalt.Core.Localization;
using Basalt.Core.Settings;
using Basalt.Core.Services;
using Basalt.Designer;
using Basalt.Designer.Model;
using Basalt.Workspace;
using Basalt.Workspace.Projects;
using Basalt.Workspace.Languages;
using LanguageRegistry = Basalt.Extensibility.LanguageRegistry;

namespace Basalt.Shell.ViewModels;

/// <summary>Coordinates explorer, editor, designer, build and diagnostics.</summary>
public sealed partial class MainWindowViewModel : ObservableObject, IDisposable
{
    private readonly RoslynLanguageService _languageService = new();
    private readonly MsBuildBuildService _buildService = new();
    private readonly ProcessRunService _runService = new();
    private readonly RoslynFormattingService _formattingService = new();

    /// <summary>
    /// The languages the IDE knows.
    ///
    /// Built here because it needs the shared Roslyn services: a solution is
    /// opened once and both code languages read from that one workspace.
    /// </summary>
    public LanguageRegistry Languages { get; }

    private GitSourceControlService? _git;

    [ObservableProperty] private EditorDocumentViewModel? _activeDocument;
    [ObservableProperty] private DesignerSession? _activeDesigner;
    [ObservableProperty] private string _statusMessage = Localizer.Get(StringKeys.StatusReady);
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWelcomeVisible))]
    private string? _solutionPath;

    /// <summary>Tabs open that are not files: Table Data and Query. The welcome screen would cover them.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWelcomeVisible))]
    private int _otherDocumentCount;

    /// <summary>
    /// The user asked for a panel without a solution (the Database Explorer, a terminal): the welcome screen
    /// steps aside until the next solution is opened or closed.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWelcomeVisible))]
    private bool _welcomeDismissed;

    partial void OnSolutionPathChanged(string? value) => WelcomeDismissed = false;
    [ObservableProperty] private string? _currentBranch;
    [ObservableProperty] private bool _isRunning;

    /// <summary>
    /// Counts the runs started through <see cref="RunBuiltProjectAsync"/>.
    ///
    /// "dotnet run" exits on a threadpool thread some time after Stop asks it
    /// to, and by then the user may already have started the next run. The
    /// generation that exited is attached to the handler at Start, so a late
    /// exit can be told apart from the one everybody currently cares about.
    /// </summary>
    private int _runGeneration;

    /// <summary>The generation Stop most recently asked to end, or none.</summary>
    private int _stoppedRunGeneration = -1;

    private long _documentOpenGeneration;
    internal string? EditorRecoveryDirectory { get; init; }

    public MainWindowViewModel()
    {
        Explorer = new SolutionExplorerViewModel();
        ShareCompatibilitySession();
        Languages = LanguageCatalog.CreateDefault(_languageService, _formattingService);

        _buildService.OutputReceived += (_, line) => AppendOutput(line);
        Diagnostics.CollectionChanged += (_, _) => OnPropertyChanged(nameof(ErrorSummary));
        OpenDocuments.CollectionChanged += (_, _) => OnPropertyChanged(nameof(IsWelcomeVisible));
        OpenDocuments.CollectionChanged += ForwardSavesOfOpenDocuments;
        _runService.OutputReceived += (_, line) => AppendOutput(line);
        _languageService.CodeStyleChanged += (_, _) => OnUiThread(CheckOpenDocumentsAgainForCodeStyle);
    }

    /// <summary>
    /// True while the welcome screen should cover the docking area.
    ///
    /// It hides as soon as a solution is open, not only when a document is:
    /// opening a solution fills the explorer and the panels behind it, and a
    /// welcome screen still on top would make the IDE look like nothing had
    /// loaded.
    /// </summary>
    /// <remarks>
    /// Nor while a database tab is open, or after the user asked for a panel: the screen covers the whole
    /// dock, and a database client used without a solution showed nothing at all.
    /// </remarks>
    public bool IsWelcomeVisible =>
        SolutionPath is null && OpenDocuments.Count == 0 && OtherDocumentCount == 0 && !WelcomeDismissed;

    /// <summary>Error and warning counts shown in the status bar.</summary>
    public string ErrorSummary
    {
        get
        {
            var errors = Diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error);
            var warnings = Diagnostics.Count(d => d.Severity == DiagnosticSeverity.Warning);
            return $"\u2297 {errors}   \u26A0 {warnings}";
        }
    }

    public SolutionExplorerViewModel Explorer { get; }
    public ObservableCollection<EditorDocumentViewModel> OpenDocuments { get; } = [];
    public ReplaceableCollection<IdeDiagnostic> Diagnostics { get; } = [];
    public ReplaceableCollection<string> BuildOutput { get; } = [];

    private string? _startupProject;
    private long _startupProjectGeneration;

    /// <summary>Project used to build and run.</summary>
    public string? StartupProject
    {
        get => _startupProject;
        internal set
        {
            if (string.Equals(_startupProject, value, StringComparison.Ordinal)) return;

            _startupProject = value;
            _startupProjectGeneration++;
            _builtOutput = null;
        }
    }

    /// <summary>
    /// Every project in the solution that can be run.
    ///
    /// A solution with a web project and a console tool has two, and which one
    /// runs is the user's choice rather than whichever was found first.
    /// </summary>
    public IReadOnlyList<string> RunnableProjects { get; private set; } = [];

    /// <summary>
    /// Chooses which project runs.
    ///
    /// Ignored when the path is not one of the solution's own: a stale setting
    /// from another solution should not leave the IDE unable to run anything.
    /// </summary>
    public void SetStartupProject(string projectPath)
    {
        if (!RunnableProjects.Contains(projectPath, StringComparer.Ordinal)) return;

        StartupProject = projectPath;
        OnPropertyChanged(nameof(StartupProject));
    }

    /// <summary>
    /// The long operations in progress, so the status bar can show one and
    /// offer to stop it.
    /// </summary>
    public OperationTracker Operations { get; } = new();

    /// <summary>
    /// Raised when a solution or a file has been opened, so it can be
    /// remembered.
    ///
    /// An event rather than a settings store held here: the window owns the
    /// store, and the model has no business writing to disk.
    /// </summary>
    public event EventHandler<(string Path, bool IsSolution)>? Opened;

    /// <summary>
    /// What was open, so it can be put back next time.
    /// </summary>
    /// <remarks>
    /// Captured rather than tracked as it changes: the state is only wanted
    /// at the moment a solution closes, and keeping it up to date on every
    /// tab would be work done for nothing.
    /// </remarks>
    public SolutionSession CaptureSession() => new()
    {
        SolutionPath = SolutionPath ?? "",
        StartupProjectPath = StartupProject,
        BuildConfiguration = Configuration,
        BuildPlatform = BuildPlatform,
        OpenFiles = [.. OpenDocuments.Where(d => !d.IsReadOnly).Select(d => d.FilePath)],
        OpenTabs = [.. OpenDocuments.Where(d => !d.IsReadOnly).Select(d => new OpenDocumentSession
        {
            Path = d.FilePath,
            InDesigner = d.OpenInDesigner,
            OwningProjectPath = d.OpenInDesigner
                ? d.OwningProjectPath
                : _languageService.SelectedLinkedDocumentProject(d.FilePath),
            LinkedEditorVariant = d.OpenInDesigner ? null : _languageService.SelectedLinkedDocumentContext(d.FilePath).Variant,
            LinkedXamlPath = AvaloniaPreviewMarkup.IsMarkupPath(d.FilePath)
                ? d.LinkedProjectFilePath
                : null
        }), .. ExtraOpenTabs?.Invoke() ?? []],
        ActiveFile = ActiveDocument is { IsReadOnly: false } active ? active.FilePath : null,
        ActiveInDesigner = ActiveDocument?.OpenInDesigner ?? false,
        InDesigner = [.. OpenDocuments.Where(d => d.OpenInDesigner).Select(d => d.FilePath)],
        ExpandedFolders = [.. ReadExpandedFolders?.Invoke() ?? []],
        ExpansionRecorded = ReadExpandedFolders?.Invoke() is not null,
        SelectedPath = Explorer.SelectedNode?.Path,
        PublishRids = [.. MakeExecutableChoice?.Rids ?? []],
        PublishOutputRoot = MakeExecutableChoice?.OutputRoot,
    };

    /// <summary>
    /// How the window lends its solution explorer to the session.
    /// </summary>
    /// <remarks>
    /// The tree is a control and lives in the window; what was open in it is
    /// part of the session and lives here. Two callbacks rather than a
    /// reference to the panel, so this stays testable without one.
    /// </remarks>
    /// <remarks>Null from the callback means there is no tree to read.</remarks>
    public Func<IReadOnlyList<string>?>? ReadExpandedFolders { get; set; }

    /// <summary>Opens the folders a session remembered.</summary>
    public Action<IReadOnlyList<string>>? WriteExpandedFolders { get; set; }

    /// <summary>
    /// Reopens what a solution had open when it was last closed.
    /// </summary>
    /// <remarks>
    /// A file that has gone since is skipped rather than reported: it was
    /// deleted or moved on purpose, and a dialog about it on every startup
    /// would be the IDE nagging about a decision already made.
    /// </remarks>
    public async Task RestoreSessionAsync(SolutionSession session)
    {
        var generation = _documentOpenGeneration;

        if (session.StartupProjectPath is { } startupProject)
            SetStartupProject(startupProject);

        RestoreMakeExecutableChoice(session);

        var tabs = session.OpenTabs.Count > 0
            ? session.OpenTabs
            : session.OpenFiles.Select(file => new OpenDocumentSession
            {
                Path = file,
                InDesigner = session.InDesigner.Contains(file)
            });

        foreach (var tab in tabs)
        {
            if (!File.Exists(tab.Path)) continue;

            var owningProject = tab.OwningProjectPath is { } savedProject
                ? Explorer.ResolveLinkedProject(tab.Path, savedProject, tab.InDesigner)
                : null;
            if (!tab.InDesigner && owningProject is null && tab.OwningProjectPath is { } editorProject
                && _languageService.EditorProjectContainsDocument(editorProject, tab.Path))
                owningProject = editorProject;

            string? linkedPath = null;
            if (tab.InDesigner && owningProject is not null && AvaloniaPreviewMarkup.IsMarkupPath(tab.Path))
                linkedPath = Explorer.ResolveLinkedXamlPath(owningProject, tab.Path, tab.LinkedXamlPath);

            try
            {
                if (!tab.InDesigner && owningProject is not null)
                    _languageService.SelectLinkedDocumentProject(tab.Path, owningProject,
                        PathIdentity.Comparer.Equals(owningProject, tab.OwningProjectPath) ? tab.LinkedEditorVariant : null);

                await OpenFileAsync(tab.Path, tab.InDesigner, tab.InDesigner ? owningProject : null, linkedPath)
                    .ConfigureAwait(true);
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException
                && !File.Exists(tab.Path))
            {
                // A file removed after the existence check is equivalent to a missing saved tab.
            }

            if (generation != _documentOpenGeneration) return;
        }

        // After the files, so the tree has been rebuilt for whatever they
        // brought with them.
        // Only a state the tree recorded: an empty list in an older session, or
        // one saved with no tree, would otherwise fold every project shut.
        if (session.ExpansionRecorded) WriteExpandedFolders?.Invoke(session.ExpandedFolders);
        if (session.SelectedPath is { Length: > 0 } selected)
            Explorer.SelectPathQuietly(selected);

        if (session.ActiveFile is not { Length: > 0 } active) return;

        var activeInDesigner = session.OpenTabs.Count > 0
            ? session.ActiveInDesigner
            : session.InDesigner.Contains(active);
        if (FindOpenDocument(active, activeInDesigner) is { } document)
            ActivateDocument(document);
    }

    /// <summary>
    /// Tabs the window shows that are not editor documents, such as a query saved to a file. They are recorded
    /// with the solution's session and opened again by <see cref="OpenFileAsync"/> the next time.
    /// </summary>
    public Func<IEnumerable<OpenDocumentSession>>? ExtraOpenTabs { get; set; }

    /// <summary>
    /// Asks about the query tabs with changes before a solution is left. False when the user cancelled, which keeps
    /// the solution open with its tabs. Set by the window; null where no query tab can exist.
    /// </summary>
    public Func<Task<bool>>? ConfirmClosingQueryTabs { get; set; }

    /// <summary>Closes the query tabs of the solution being left. Set by the window, which owns those tabs.</summary>
    public Action? CloseQueryTabs { get; set; }

    /// <summary>Records what the current solution has open, if any.</summary>
    public void RememberSession()
    {
        if (SolutionPath is not { Length: > 0 }) return;
        var session = CaptureSession();
        SolutionUserSessionStore.Write(session);

        if (LoadSettings is null || SaveSettings is null) return;

        var settings = LoadSettings();
        settings.Session.Remember(session);
        SaveSettings(settings);
    }

    /// <summary>
    /// Closes everything belonging to the solution being left.
    /// </summary>
    /// <remarks>
    /// Opening a second solution used to leave the first one's files in their
    /// tabs, where they belong to a project that is no longer loaded: their
    /// diagnostics are stale and going to a definition lands nowhere.
    /// </remarks>
    public void CloseAllDocuments()
    {
        _documentOpenGeneration++;

        foreach (var document in OpenDocuments.ToList())
        {
            ForgetDesignerSession(document);
            _ = document.RecoveryCheckpoint?.CloseAsync();
        }

        OpenDocuments.Clear();
        ActiveDesigner = null;
        ActiveDocument = null;

        // Query tabs belong to a solution's session like the code tabs do: a .sql tab of the solution left
        // would otherwise be recorded with the one opened next.
        CloseQueryTabs?.Invoke();
    }

    /// <summary>
    /// Where the remembered sessions are kept, when there is somewhere.
    /// </summary>
    /// <remarks>
    /// Set by the window, which owns the settings file. Null in a test that
    /// never asked for the behaviour, where opening a solution should not
    /// start writing to the user's settings.
    /// </remarks>
    public Func<IdeSettings>? LoadSettings { get; set; }

    /// <summary>Writes the settings back; set together with <see cref="LoadSettings"/>.</summary>
    public Action<IdeSettings>? SaveSettings { get; set; }

    public async Task OpenSolutionAsync(string path)
    {
        // Refused before anything is closed: a file that is not a solution or a project (an old Recent entry,
        // a path given on the command line) would otherwise close the solution in use, land in Recent as a
        // solution and only then fail to load.
        if (!SolutionFile.IsOpenable(path))
        {
            StatusMessage = Localizer.Get(StringKeys.StatusNotSolutionOrProject, Path.GetFileName(path));
            return;
        }

        // The query tabs with changes are asked about first: a cancel keeps the solution open, and its tabs with it.
        if (ConfirmClosingQueryTabs is { } confirm && !await confirm().ConfigureAwait(true)) return;

        // What the solution being left had open, before it is left: after the
        // documents are closed there is nothing to record.
        RememberSession();

        // And the documents themselves. Opening a second solution used to
        // leave the first one's files in their tabs, belonging to a project
        // no longer loaded.
        _solutionLoadGeneration++;
        _languageService.ClearLinkedDocumentProjects();
        CloseAllDocuments();
        ClearBuildContextDiagnostics();
        _projectBuildOutputs.Clear();
        _buildsWithoutDesignerOutput.Clear();
        _builtOutput = null;

        BeginBusy();
        _loadingSolution = true;
        StatusMessage = Localizer.Get(StringKeys.StatusOpening, Path.GetFileName(path));
        try
        {
            // Project discovery and restored documents need the same base path for relative assets.
            var fileSession = await Task.Run(() => SolutionUserSessionStore.Read(path)).ConfigureAwait(true);
            path = fileSession?.SolutionPath ?? path;

            // Read the project metadata off the interface thread. The explorer
            // then reuses the parsed solution file.
            var (catalog, buildConfigurations, projectBuildConfigurations) = await Task.Run(() =>
                (ProjectCatalog.Read(path),
                    SolutionFile.BuildConfigurationsOf(path),
                    SolutionFile.ProjectBuildConfigurationsOf(path))).ConfigureAwait(true);

            var remembered = fileSession ?? LoadSettings?.Invoke().Session.For(path);
            await SetSolutionConfigurationsAsync(path, buildConfigurations, remembered)
                .ConfigureAwait(true);
            _projectBuildConfigurations = projectBuildConfigurations;
            RunnableProjects = catalog.Runnable;
            StartupProject = catalog.Startup;
            SolutionPath = path;
            Explorer.Load(path);
            Opened?.Invoke(this, (path, true));

            await ReportLegacyWindowsFormsProjectsAsync(path).ConfigureAwait(true);

            // Also makes this the solution Windows desktop projects are
            // retargeted for (see Compatibility).
            await OpenEditorProjectAsync(path).ConfigureAwait(true);

            ReportEditorProjectWarnings();
            await ReportWindowsDesktopAvailabilityAsync(path).ConfigureAwait(true);

            await DetectRepositoryAsync(path).ConfigureAwait(true);

            // Back to whatever was open last time, which is what makes
            // reopening a project resuming rather than starting again.
            if (remembered is not null)
                await RestoreSessionAsync(remembered).ConfigureAwait(true);

            if (_languageService.CurrentConfiguration != Configuration || _languageService.CurrentPlatform != EditorBuildPlatform)
                await ReloadLanguageServiceAsync().ConfigureAwait(true);

            // Guarded: opening a solution runs in the background from the
            // moment the window loads, and nothing else waits for it. By the
            // time every await above finishes, a debug session can already
            // be running — "Opened X" would then land after, and overwrite,
            // whatever that session's own status (say, Solution Explorer's
            // "while debugging" refusal) had just told the user. Opened is
            // no longer news at that point either, so it is simply skipped
            // rather than raced against.
            if (IsDebuggingProbe?.Invoke() != true)
                StatusMessage = Localizer.Get(StringKeys.StatusOpened, Path.GetFileName(path));
        }
        catch (Exception ex)
        {
            StatusMessage = Localizer.Get(StringKeys.StatusOpenFailed, ex.Message);
            AppendOutput($"[error] {ex.Message}");
        }
        finally
        {
            _loadingSolution = false;
            EndBusy();
        }

        // The files restored or opened while loading had no project to be
        // checked against until now. Not awaited: the solution is open, and
        // the first check pays for the first compilation.
        _ = RefreshDiagnosticsOfAsync(OpenDocuments);
    }

    /// <summary>
    /// Offered each file before it opens as an editor tab. Returns true when the window opened it some other
    /// way, such as a .sql file as a query document. Set by the window.
    /// </summary>
    public Func<string, Task<bool>>? FileRouter { get; set; }

    /// <summary>Opens a file: .axaml files in the designer, everything else in the text editor.</summary>
    public Task OpenFileAsync(string path, bool inDesigner = false) => OpenFileAsync(path, inDesigner, null);

    private async Task OpenFileAsync(string path, bool inDesigner, string? owningProjectPath,
        string? linkedProjectFilePath = null)
    {
        var generation = _documentOpenGeneration;

        // A file the window opens another way (a .sql as a query document) is handed over, and this is done.
        if (!inDesigner && FileRouter is { } route && await route(path).ConfigureAwait(true)) return;
        if (generation != _documentOpenGeneration) return;

        var existing = FindOpenDocument(path, inDesigner);
        if (TryActivateExisting(existing)) return;

        var text = await File.ReadAllTextAsync(path).ConfigureAwait(true);
        if (generation != _documentOpenGeneration) return;

        // Another open can finish during the read, or the existing buffer can become dirty.
        existing = FindOpenDocument(path, inDesigner);
        if (TryActivateExisting(existing)) return;

        if (existing is not null) CloseDocument(existing);

        var document = new EditorDocumentViewModel(path, text, inDesigner,
            isReadOnly: _languageService.IsMetadataSource(path))
        {
            OwningProjectPath = owningProjectPath,
            LinkedProjectFilePath = linkedProjectFilePath,
            HasDiskBaseline = true
        };
        if (!document.IsReadOnly && EditorRecoveryDirectory is { } recoveryDirectory)
            AttachEditorRecovery(document, new EditorRecoveryCheckpoint(recoveryDirectory));

        OpenDocuments.Add(document);
        ActivateDocument(document);

        if (!document.IsReadOnly) Opened?.Invoke(this, (path, false));

        // While a solution loads, its end checks every open file at once.
        if (!_loadingSolution) _ = RefreshDiagnosticsOfAsync([document]);

        bool TryActivateExisting(EditorDocumentViewModel? candidate)
        {
            if (candidate is null) return false;
            if (candidate.IsEmbeddedDebugSource && File.Exists(path)) return false;

            var contextChanged = owningProjectPath is not null
                && (!PathIdentity.Comparer.Equals(candidate.OwningProjectPath, owningProjectPath)
                    || !PathIdentity.Comparer.Equals(candidate.LinkedProjectFilePath, linkedProjectFilePath));
            if (contextChanged && !candidate.IsModified) return false;

            ActivateDocument(candidate);
            if (contextChanged)
                StatusMessage = Localizer.Get(StringKeys.StatusDesignerContextBlocked, candidate.FileName);

            return true;
        }
    }

    private EditorDocumentViewModel? FindOpenDocument(string path, bool inDesigner) =>
        OpenDocuments.FirstOrDefault(document => document.OpenInDesigner == inDesigner
            && (PathIdentity.Comparer.Equals(document.FilePath, path) || PathIdentity.Same(document.FilePath, path)));

    /// <summary>
    /// Why a document could not be opened in the designer, when it could not.
    ///
    /// Kept so the view can say what is wrong instead of showing an empty
    /// surface: a broken XAML is repaired by editing it.
    /// </summary>
    public Dictionary<EditorDocumentViewModel, string> DesignerProblems { get; } = [];

    /// <summary>The parser's complaint, with the line it is on.</summary>
    private static string Describe(System.Xml.XmlException ex) =>
        ex.LineNumber > 0
            ? $"This file cannot be shown in the designer: {ex.Message} "
            + $"(line {ex.LineNumber}, column {ex.LinePosition})"
            : $"This file cannot be shown in the designer: {ex.Message}";

    /// <summary>
    /// Raised once both the active document and the design session have been
    /// updated.
    ///
    /// The view must rebuild its content here and not by reacting to the
    /// ActiveDocument change: that notification arrives while ActiveDesigner
    /// still holds the previous value, and the view would pick the wrong
    /// control.
    /// </summary>
    public event EventHandler? ActiveDocumentChanged;

    /// <summary>
    /// Raised whenever an open document is written to disk, by any path (see
    /// <see cref="EditorDocumentViewModel.Saved"/>); possibly off the interface thread.
    ///
    /// A file just saved can be a file git has not seen yet: without this,
    /// the Git Changes panel kept showing whatever it last read, blind to an
    /// edit the user had just written to disk, until some unrelated git
    /// command happened to refresh it.
    /// </summary>
    public event EventHandler? DocumentSaved;

    private readonly HashSet<EditorDocumentViewModel> _forwardingSaves = [];

    /// <summary>
    /// Follows the open documents by comparing with what is followed, not from the change's old and
    /// new items: Clear (closing a solution) reports a reset with no old items, and the closed
    /// documents would have gone on reporting their saves.
    /// </summary>
    private void ForwardSavesOfOpenDocuments(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        foreach (var closed in _forwardingSaves.Where(document => !OpenDocuments.Contains(document)).ToArray())
        {
            closed.Saved -= OnOpenDocumentSaved;
            _forwardingSaves.Remove(closed);
        }

        foreach (var opened in OpenDocuments.Where(_forwardingSaves.Add))
            opened.Saved += OnOpenDocumentSaved;
    }

    private void OnOpenDocumentSaved(object? sender, EventArgs e)
    {
        if (sender is EditorDocumentViewModel document)
            RefreshAvaloniaPreviewsAfterSave(document.FilePath);

        DocumentSaved?.Invoke(sender, e);
    }

    /// <summary>
    /// Active design sessions, one per document open in the designer.
    ///
    /// With dockable panels several designers can stay visible at the same
    /// time, even side by side: a single shared session would show the wrong
    /// content in all but one of them.
    /// </summary>
    private readonly Dictionary<EditorDocumentViewModel, DesignerSession> _designerSessions = [];

    /// <summary>
    /// The document text each live session in <see cref="_designerSessions"/>
    /// was last known to agree with.
    /// </summary>
    /// <remarks>
    /// A session built from text the user has since edited by hand (outside
    /// the designer) is a stale tree, and the next designer edit would write
    /// it back over what they typed: <see cref="DesignerSessionFor"/> rebuilds
    /// when the document's text no longer matches this stored value.
    ///
    /// The comparison used to recompute <c>session.Document.ToXaml()</c> and
    /// compare that against <c>document.Text</c> on every call. That is wrong
    /// at the one moment it matters: a hand-written file's formatting (spacing,
    /// attribute order, comments, line endings) almost never matches the
    /// serialiser's, so the very first comparison after opening such a file
    /// already called the brand-new session stale and rebuilt it with new
    /// <c>XElement</c> instances. Worse, <c>RefreshDesignerToolDocks</c>
    /// (MainWindow.DesignerToolDocks.cs) asks for the session twice — once
    /// synchronously, once deferred at <c>DispatcherPriority.Loaded</c> — and a
    /// rebuild between those two calls handed the Element Tree / Properties /
    /// Events docks a session that <see cref="ActiveDesigner"/> (set only once,
    /// in <see cref="ActivateDocument"/>) never saw: a tree click then selected
    /// an <c>XElement</c> nobody else was showing.
    ///
    /// Remembering the exact text a session last produced — its parse source
    /// right after creation, or whatever it already wrote back after an edit —
    /// and comparing the document's current text against that stored value,
    /// instead of recomputing a fresh serialisation, keeps the two in step for
    /// the document's whole lifetime: the stored value only goes stale when
    /// something outside the session changes the text directly (reopening the
    /// file as another encoding, a future external-reload or text-undo
    /// feature) — the one case a rebuild is genuinely needed, and then every
    /// caller in the same dispatcher turn sees the new session because the
    /// comparison, not a retry, is what decides.
    /// </remarks>
    private readonly Dictionary<EditorDocumentViewModel, string> _designerSessionText = [];
    private readonly Dictionary<EditorDocumentViewModel, IReadOnlyList<DesignerSession.SelectionIdentity>>
        _designerSelectionsPendingParse = [];

    internal bool IsCurrentDesignerSession(EditorDocumentViewModel document, DesignerSession session) =>
        _designerSessions.TryGetValue(document, out var currentSession)
        && ReferenceEquals(currentSession, session)
        && _designerSessionText.TryGetValue(document, out var synchronizedText)
        && synchronizedText == document.Text;

    /// <summary>Forgets a session and the text it was last known to agree with.</summary>
    private void ForgetDesignerSession(EditorDocumentViewModel document)
    {
        if (_designerSessions.Remove(document, out var session) && _avaloniaPreviews.Remove(session, out var preview))
        {
            preview.StopWatchingSources();
            session.ReleasePreviewContext();
            preview.Context?.Unload();
        }
        _designerSessionText.Remove(document);
        _designerSelectionsPendingParse.Remove(document);
    }

    /// <summary>
    /// Design session for the given document, created on first request.
    /// Returns null for documents opened in the text editor.
    /// </summary>
    public DesignerSession? DesignerSessionFor(EditorDocumentViewModel document)
    {
        if (!document.OpenInDesigner) return null;
        if (document.FilePath.EndsWith(".Designer.vb", StringComparison.OrdinalIgnoreCase)) return null;

        if (_designerSessions.TryGetValue(document, out var previousSession)
            && (!_designerSessionText.TryGetValue(document, out var lastSynced)
                || !string.Equals(document.Text, lastSynced, StringComparison.Ordinal)))
        {
            var selection = previousSession.CaptureSelection();
            ForgetDesignerSession(document);
            if (selection.Count > 0) _designerSelectionsPendingParse[document] = selection;
        }

        if (!_designerSessions.TryGetValue(document, out var session))
        {
            // The code-behind language follows that of the project containing
            // the file, not the .axaml extension.
            var language = DetectProjectLanguage(document.FilePath);
            var originalMarkup = document.Text;

            try
            {
                session = new DesignerSession(
                    XamlDocument.Parse(originalMarkup, document.FilePath), language);
                if (_designerSelectionsPendingParse.Remove(document, out var selection))
                    session.RestoreSelection(selection);
            }
            catch (System.Xml.XmlException ex)
            {
                // A .axaml that will not parse is the normal state of one
                // being written. Throwing here left the tab blank with no
                // hint of what was wrong; the caller shows the text instead.
                DesignerProblems[document] = Describe(ex);
                return null;
            }

            // Every designer edit written back into the document, so the tab
            // shows its dot and Save writes what was drawn. Without this the
            // XAML lived only in the session: controls were added, the
            // preview showed them, and closing the file threw them away with
            // nothing warning that anything was unsaved.
            //
            // The text just written is also what this session now agrees
            // with: remembered so the next DesignerSessionFor call compares
            // against it instead of re-serialising (see _designerSessionText).
            session.DocumentModified += (_, _) =>
            {
                if (!IsCurrentDesignerSession(document, session)) return;

                // At the start of the undo history the parsed source is exact,
                // including formatting the designer's serializer would normalize.
                var markup = session.History.CanUndo ? session.Document.ToXaml() : originalMarkup;

                // Text change listeners can request the live session synchronously.
                _designerSessionText[document] = markup;
                document.Text = markup;
            };

            _designerSessions[document] = session;
            RegisterAvaloniaPreview(session, document);
            _designerSessionText[document] = document.Text;
        }

        DesignerProblems.Remove(document);

        return session;
    }

    private void ActivateDocument(EditorDocumentViewModel document)
    {
        ActiveDesigner = DesignerSessionFor(document);

        // Last: updating the active tab notifies the view.
        ActiveDocument = document;
        ActiveDocumentChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Updates the active document and design session when the dock selects a document.
    /// </summary>
    public void ActivateFromTabSelection(EditorDocumentViewModel document) =>
        ActivateDocument(document);

    /// <summary>
    /// Tidies a run of text rather than the whole file.
    ///
    /// The formatting service could already do it; nothing exposed it, so the
    /// Format Selection command did nothing when chosen.
    /// </summary>
    public async Task<Basalt.Core.Services.FormattingResult> FormatRangeAsync(
        string text, SourceLanguage language, int start, int length)
    {
        var result = await ActiveFormatting.FormatRangeAsync(text, language, start, length).ConfigureAwait(true);
        if (FormattingGateForTests is { } gate) await gate().ConfigureAwait(true);
        return result;
    }

    /// <summary>
    /// Makes the language service forget an edit the user chose not to save.
    /// </summary>
    /// <remarks>
    /// Closing a tab with "Don't Save" leaves whatever the user last typed
    /// sitting in Roslyn's in-memory copy of the file: nothing about closing
    /// the tab tells the workspace the edit never happened. Reading the file
    /// back in, off the interface thread, is what keeps another file's
    /// diagnostics, completion and refactorings from answering against text
    /// that was never saved. A no-op when the file is gone (deleted from
    /// Solution Explorer, say): there is nothing on disk to read back.
    /// </remarks>
    public async Task ForgetDiscardedEditAsync(string filePath)
    {
        if (!File.Exists(filePath)) return;

        var diskText = await Task.Run(() => File.ReadAllText(filePath)).ConfigureAwait(true);

        // The read above is the only part of this that takes any real time,
        // and the user may have reopened the file while it ran: that tab
        // already pushed its own text into the language service, newer than
        // the disk snapshot read for the tab that just closed. Pushing the
        // old snapshot in now would overwrite it.
        if (OpenDocuments.Any(d => string.Equals(d.FilePath, filePath, StringComparison.Ordinal))) return;

        await _languageService.UpdateDocumentAsync(filePath, diskText).ConfigureAwait(true);
    }

    /// <summary>Closes the document being edited.</summary>
    public void CloseActiveDocument()
    {
        if (ActiveDocument is not { } document) return;

        CloseDocument(document);
    }

    /// <summary>
    /// Closes a document with no save prompt, active or not.
    ///
    /// Used when Solution Explorer deletes the file underneath an open tab:
    /// by then there is nothing left on disk to save unsaved text to, so
    /// asking would only offer a choice with no good answer.
    /// </summary>
    public void CloseDocument(EditorDocumentViewModel document)
    {
        ForgetDesignerSession(document);
        DesignerProblems.Remove(document);
        _ = document.RecoveryCheckpoint?.CloseAsync();

        var wasActive = ActiveDocument == document;

        OpenDocuments.Remove(document);

        if (!wasActive) return;

        // The last one closed leaves nothing active, and the welcome screen
        // comes back on its own.
        if (OpenDocuments.LastOrDefault() is { } next) ActivateDocument(next);
        else
        {
            ActiveDesigner = null;
            ActiveDocument = null;
        }
    }

    /// <summary>
    /// Deletes what the last build produced, for the solution: its file when one is open. Returns whether the clean
    /// succeeded.
    /// </summary>
    public Task<bool> CleanAsync() => CleanTargetAsync(wholeSolution: true);

    /// <summary>Deletes what the last build of the startup project produced. Returns whether the clean succeeded.</summary>
    public Task<bool> CleanStartupProjectAsync() => CleanTargetAsync(wholeSolution: false);

    /// <summary>
    /// Cleans the solution and then builds it once. A build is not started after a clean that failed: the output it
    /// would write is the one the failed clean could not delete.
    /// </summary>
    public Task RebuildAsync() => RebuildTargetAsync(wholeSolution: true);

    private async Task RebuildTargetAsync(bool wholeSolution)
    {
        var selection = CurrentBuildSelection(wholeSolution);
        if (!await CleanTargetAsync(wholeSolution).ConfigureAwait(true)) return;
        if (selection != CurrentBuildSelection(wholeSolution))
        {
            if (selection.Generation == _solutionLoadGeneration)
                StatusMessage = Localizer.Get(StringKeys.StatusBuildSelectionChanged);
            return;
        }

        await BuildProjectAsync(wholeSolution).ConfigureAwait(true);
    }

    private long _solutionLoadGeneration;
    private long _buildConfigurationGeneration;

    private (long Generation, long ConfigurationGeneration, long StartupProjectGeneration,
        string? Target, string Configuration, string? Platform)
        CurrentBuildSelection(bool wholeSolution)
    {
        if (wholeSolution && SolutionPath is { } path && SolutionFile.IsSolutionFile(path))
            return (_solutionLoadGeneration, _buildConfigurationGeneration, 0, path, Configuration, BuildPlatform);

        var (configuration, platform) = StartupBuildConfiguration();
        return (_solutionLoadGeneration, _buildConfigurationGeneration, _startupProjectGeneration,
            StartupProject, configuration, platform);
    }

    /// <summary>The process Clean or Rebuild last started, for the tests.</summary>
    internal System.Diagnostics.ProcessStartInfo? LastTargetStartInfo => _buildService.LastCleanStartInfo;

    private async Task<bool> CleanTargetAsync(bool wholeSolution)
    {
        // The same choice as a build: the solution file when a solution is open and the target is the solution's,
        // else the startup project. A solution without a startup project is still cleaned as a whole.
        var selection = CurrentBuildSelection(wholeSolution);
        var targetPath = selection.Target;
        if (targetPath is null)
        {
            StatusMessage = Localizer.Get(StringKeys.StatusNoProject);
            return false;
        }

        // Cleaning writes the output the build writes, so it waits for the build gate and is busy as a build is.
        BeginBusy();
        var operation = Operations.Start(Localizer.Get(StringKeys.StatusBuilding));
        IDisposable? gate = null;

        try
        {
            gate = await BuildGate.AcquireAsync(
                Localizer.Get(StringKeys.GateBuild),
                holder => StatusMessage = Localizer.Get(StringKeys.StatusWaitingForBuild, holder),
                operation.Token).ConfigureAwait(true);

            if (!CheckCleanSelection()) return false;

            var result = await _buildService.CleanAsync(targetPath, selection.Configuration, selection.Platform, operation.Token).ConfigureAwait(true);
            if (!CheckCleanSelection()) return false;

            var succeeded = result.Succeeded;
            if (succeeded)
                ForgetRemovedBuildOutputs();
            StatusMessage = succeeded
                ? Localizer.Get(StringKeys.StatusCleaned)
                : Localizer.Get(StringKeys.StatusCleanFailed);
            return succeeded;
        }
        catch (OperationCanceledException)
        {
            if (CheckCleanSelection())
                StatusMessage = Localizer.Get(StringKeys.StatusBuildStopped);
            return false;
        }
        finally
        {
            Operations.Finish(operation);
            gate?.Dispose();
            EndBusy();
        }

        bool CheckCleanSelection()
        {
            if (selection == CurrentBuildSelection(wholeSolution)) return true;

            if (selection.Generation == _solutionLoadGeneration)
                StatusMessage = Localizer.Get(StringKeys.StatusBuildSelectionChanged);
            return false;
        }
    }

    /// <summary>Works out what a quick action would change.</summary>
    public Task<Basalt.Workspace.Refactoring.RefactoringPreview> PreviewQuickActionAsync(
        string filePath, Basalt.Workspace.QuickAction action) =>
        _languageService.PreviewQuickActionAsync(filePath, action);

    /// <summary>Works out what renaming a symbol would change.</summary>
    /// <summary>What naming the selected expression as a constant would change.</summary>
    public Task<Basalt.Workspace.Refactoring.RefactoringPreview> PreviewExtractConstantAsync(
        string filePath, int start, int length, string name) =>
        _languageService.PreviewExtractConstantAsync(filePath, start, length, name);

    /// <summary>What putting a variable's value back into its uses would change.</summary>
    public Task<Basalt.Workspace.Refactoring.RefactoringPreview> PreviewInlineVariableAsync(
        string filePath, int position) =>
        _languageService.PreviewInlineVariableAsync(filePath, position);

    /// <summary>What converting an If to a Select Case, or back, would change.</summary>
    public Task<Basalt.Workspace.Refactoring.RefactoringPreview> PreviewConvertConditionalAsync(
        string filePath, int position) =>
        _languageService.PreviewConvertConditionalAsync(filePath, position);

    /// <summary>What generating a constructor from the type's fields would change.</summary>
    public Task<Basalt.Workspace.Refactoring.RefactoringPreview> PreviewGenerateConstructorAsync(
        string filePath, int position) =>
        _languageService.PreviewGenerateConstructorAsync(filePath, position);

    /// <summary>What generating a property in front of a field would change.</summary>
    public Task<Basalt.Workspace.Refactoring.RefactoringPreview> PreviewGeneratePropertyAsync(
        string filePath, int position) =>
        _languageService.PreviewGeneratePropertyAsync(filePath, position);

    /// <summary>What moving the type the caret is in to its own file would change.</summary>
    public Task<Basalt.Workspace.Refactoring.RefactoringPreview> PreviewMoveTypeToFileAsync(
        string filePath, int position) =>
        _languageService.PreviewMoveTypeToFileAsync(filePath, position);

    /// <summary>The parameters of the method the caret is in.</summary>
    public Task<IReadOnlyList<(string Name, string Type)>> GetParametersAsync(
        string filePath, int position) =>
        _languageService.GetParametersAsync(filePath, position);

    /// <summary>What changing a method's parameters, and its calls, would change.</summary>
    public Task<Basalt.Workspace.Refactoring.RefactoringPreview> PreviewChangeSignatureAsync(
        string filePath, int position, Basalt.Workspace.Refactoring.SignatureChange change) =>
        _languageService.PreviewChangeSignatureAsync(filePath, position, change);

    /// <summary>What tidying the file's imports would change.</summary>
    public Task<Basalt.Workspace.Refactoring.RefactoringPreview> PreviewTidyImportsAsync(
        string filePath) => _languageService.PreviewTidyImportsAsync(filePath);

    public Task<Basalt.Workspace.Refactoring.RefactoringPreview> PreviewAddImportAsync(
        string filePath, string typeName) =>
        _languageService.PreviewAddImportAsync(filePath, typeName);

    /// <summary>
    /// What moving the selected markup into a partial view would change.
    ///
    /// Not a Roslyn refactoring: a .vbhtml is not a document it holds, so
    /// this one is worked out from the template itself.
    /// </summary>
    public static Basalt.Workspace.Refactoring.RefactoringPreview PreviewExtractPartial(
        string filePath, string text, int start, int length, string name) =>
        new Basalt.Workspace.Refactoring.ExtractPartialRefactoring()
            .Preview(filePath, text, start, length, name);

    /// <summary>What lifting the selected statements into a method would change.</summary>
    public Task<Basalt.Workspace.Refactoring.RefactoringPreview> PreviewExtractMethodAsync(
        string filePath, int start, int length, string name) =>
        _languageService.PreviewExtractMethodAsync(filePath, start, length, name);

    /// <summary>What naming the selected expression would change.</summary>
    public Task<Basalt.Workspace.Refactoring.RefactoringPreview> PreviewExtractVariableAsync(
        string filePath, int start, int length, string name) =>
        _languageService.PreviewExtractVariableAsync(filePath, start, length, name);

    public Task<Basalt.Workspace.Refactoring.RefactoringPreview> PreviewRenameAsync(
        string filePath, int position, string newName) =>
        _languageService.PreviewRenameAsync(filePath, position, newName);

    /// <summary>Writes what a preview described.</summary>
    public static Task<bool> ApplyRefactoringAsync(
        Basalt.Workspace.Refactoring.RefactoringPreview preview) =>
        RoslynLanguageService.ApplyAsync(preview);

    /// <summary>
    /// Puts the editor's text into the workspace.
    ///
    /// The workspace holds the file as last saved; a refactoring worked out
    /// from that would move text the user has since changed.
    /// </summary>
    public async Task SyncActiveDocumentAsync()
    {
        if (ActiveDocument is not { } document) return;

        await _languageService
            .UpdateDocumentAsync(document.FilePath, document.Text)
            .ConfigureAwait(true);
    }

    /// <summary>
    /// The repository the solution is in, or null when there is none.
    ///
    /// Null is the normal case for a project not under source control, so
    /// callers show empty panels rather than treating it as an error.
    /// </summary>
    public ISourceControlService? Repository => _git;

    /// <summary>Raised when the repository's state may have changed.</summary>
    public event EventHandler? RepositoryChanged;

    /// <summary>
    /// Re-reads the branch, and tells the panels to refresh.
    ///
    /// Called after any operation that can move the repository on: a commit,
    /// a checkout, a merge.
    /// </summary>
    public async Task RefreshRepositoryAsync()
    {
        if (_git is null) return;

        try
        {
            CurrentBranch = await _git.GetCurrentBranchAsync().ConfigureAwait(true);
        }
        catch (InvalidOperationException ex)
        {
            AppendOutput($"[git] {ex.Message}");
        }

        RepositoryChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Looks for the repository again, as opening the solution does, after one
    /// was started in its folder: until then the Git panels kept saying the
    /// folder was not a repository, until the solution was reopened.
    /// </summary>
    public Task DetectRepositoryAgainAsync() =>
        SolutionPath is { } solution ? DetectRepositoryAsync(solution) : Task.CompletedTask;

    /// <summary>Whether the last look for a repository could not run git at all.</summary>
    public bool GitUnavailable { get; private set; }

    /// <summary>Detects whether the solution lives inside a git repository.</summary>
    /// <remarks>
    /// Forgets the previous solution's repository first, and reports either
    /// outcome: opening a solution with no repository after one with a
    /// repository left the Git panels showing the old one.
    /// </remarks>
    private async Task DetectRepositoryAsync(string solutionPath)
    {
        // Worked out first and assigned together at the end: cleared up front,
        // a repository solution showed as none while git was being asked.
        GitSourceControlService? found = null;
        string? branch = null;
        var unavailable = false;

        var directory = Path.GetDirectoryName(Path.GetFullPath(solutionPath));

        try
        {
            var git = directory is null ? null : new GitSourceControlService(directory);
            if (git is not null && await git.IsRepositoryAsync(directory!).ConfigureAwait(true))
            {
                branch = await git.GetCurrentBranchAsync().ConfigureAwait(true);
                found = git;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // git not installed (Process.Start throws Win32Exception): the IDE
            // stays fully usable without it, and the Git panels say why.
            found = null;
            unavailable = true;
        }

        _git = found;
        CurrentBranch = branch;
        GitUnavailable = unavailable;

        RepositoryChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Formats the active document in place.
    ///
    /// Applies to text documents only: in the designer the XAML is generated
    /// from the document tree, so its layout is not the author's to preserve.
    /// </summary>
    [RelayCommand]
    private async Task FormatDocumentAsync()
    {
        if (ActiveDocument is not { OpenInDesigner: false } document) return;

        await FormatDocumentAsync(document).ConfigureAwait(true);
    }

    /// <summary>Test seam: holds a format between the formatter's answer and its application.</summary>
    internal Func<Task>? FormattingGateForTests { get; set; }

    /// <summary>Formats a given document in place, active or not.</summary>
    internal async Task FormatDocumentAsync(EditorDocumentViewModel document)
    {
        if (!OpenDocuments.Contains(document) || document.OpenInDesigner || document.IsReadOnly)
            return;
        if (document.Language is not SourceLanguage.VisualBasic) return;

        // Formatting runs off the interface thread, so the user may type while
        // it works. Its result was computed from the text as it was then: writing
        // it back would erase what was typed. The result is discarded instead, and
        // Format on Save then saves the text the user has.
        var input = document.Text;
        var filePath = document.FilePath;
        var result = await _formattingService
            .ForFile(filePath)
            .FormatAsync(input, document.Language)
            .ConfigureAwait(true);

        if (FormattingGateForTests is { } gate) await gate().ConfigureAwait(true);

        if (!OpenDocuments.Contains(document) || !string.Equals(document.FilePath, filePath, StringComparison.Ordinal))
            return;
        if (!result.Changed || !string.Equals(document.Text, input, StringComparison.Ordinal)) return;

        document.Text = result.Text;
        StatusMessage = Localizer.Get(StringKeys.StatusFormatted, document.FileName);
    }

    /// <summary>Formats a document before saving, when the option is enabled.</summary>
    public bool FormatOnSave { get; set; } = true;

    [RelayCommand]
    private void Undo()
    {
        if (DesignerUndoRequested is { } undo) undo();
        else ActiveDesigner?.Undo();
    }

    [RelayCommand]
    private void Redo()
    {
        if (DesignerRedoRequested is { } redo) redo();
        else ActiveDesigner?.Redo();
    }

    /// <summary>Re-indents the caret's line, used by the editor while typing.</summary>
    public async Task<TypingFormattingResult> FormatLineAsync(
        string text, SourceLanguage language, int caret)
    {
        var result = await ActiveFormatting.FormatLineAsync(text, language, caret).ConfigureAwait(true);
        if (FormattingGateForTests is { } gate) await gate().ConfigureAwait(true);
        return result;
    }

    /// <summary>Whether typing this character should re-indent its line.</summary>
    public bool TriggersFormatting(char character, SourceLanguage language) =>
        _formattingService.TriggersFormatting(character, language);

    /// <summary>Whether typing this character finishes a word in this language.</summary>
    public bool CompletesWord(char character, SourceLanguage language) =>
        _formattingService.CompletesWord(character, language);

    /// <summary>Applies Visual Basic typing conventions to the caret's line.</summary>
    public Task<TypingFormattingResult> ApplyTypingConventionsAsync(
        string text, SourceLanguage language, int caret) =>
        ActiveFormatting.ApplyTypingConventionsAsync(text, language, caret);

    /// <summary>Completes conventions for a line the author has finished.</summary>
    public Task<TypingFormattingResult> CompleteLineAsync(
        string text, SourceLanguage language, int caret) =>
        ActiveFormatting.CompleteLineAsync(text, language, caret);

    /// <summary>
    /// Corrects identifier casing on a line against the symbols in the project,
    /// turning "console.readline" into "Console.ReadLine".
    ///
    /// Returns the text unchanged when the file belongs to no open project, or
    /// while the surrounding code does not resolve.
    /// </summary>
    public async Task<string> CorrectIdentifierCasingAsync(
        string filePath, string text, int line)
    {
        try
        {
            var changes = await _languageService
                .GetIdentifierCasingChangesAsync(filePath, text, line)
                .ConfigureAwait(true);

            if (changes.Count == 0) return text;

            return Microsoft.CodeAnalysis.Text.SourceText.From(text)
                .WithChanges(changes)
                .ToString();
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            // Half-typed code often fails to resolve; casing is not worth an error.
            return text;
        }
    }

    /// <summary>
    /// The edits that write the members a finished Implements or Inherits
    /// line obliges its type to have, none when nothing is missing.
    /// </summary>
    public async Task<IReadOnlyList<Microsoft.CodeAnalysis.Text.TextChange>> ImplementMembersAsync(
        string filePath, string text, int line)
    {
        try
        {
            return await _languageService.ImplementMembersAsync(filePath, text, line).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            // Half-typed code may not bind; the line then stays as typed.
            return [];
        }
    }

    /// <summary>
    /// Closing line for a block opened on the given line, or null when the line
    /// opens no block or the block is already closed.
    /// </summary>
    public async Task<string?> GetBlockClosingAsync(string text, SourceLanguage language, int line)
    {
        if (language != SourceLanguage.VisualBasic) return null;

        return await VisualBasicBlockCompleter.GetClosingFor(text, line).ConfigureAwait(true);
    }

    /// <summary>Indentation a new line at this position should start with.</summary>
    public Task<int> GetIndentationAsync(string text, SourceLanguage language, int position) =>
        ActiveFormatting.GetIndentationAsync(text, language, position);

    /// <summary>Where the user has been, for stepping back and forward.</summary>
    public NavigationHistory History { get; } = new();

    /// <summary>Declarations in a document, for the outline.</summary>
    public Task<IReadOnlyList<Extensibility.DocumentSymbol>> GetDocumentSymbolsAsync(
        string filePath, string text) =>
        WithUpdatedDocumentAsync(filePath, text,
            () => _languageService.GetDocumentSymbolsAsync(filePath));

    /// <summary>
    /// Where the symbol at a position is declared. A Razor view's model member
    /// goes to the .vb file declaring it, as the language that owns the file
    /// says; Visual Basic is answered by the compiler.
    /// </summary>
    public Task<(string FilePath, int Line, int Column)?> GoToDefinitionAsync(
        string filePath, string text, int position) =>
        RoutedProviderFor(filePath) is { } provider
            ? ProviderDefinitionAsync(provider, filePath, position, text)
            : Task.Run(() => _languageService.GoToDefinitionAsync(filePath, position, text));

    /// <summary>Everywhere the symbol at a position is used.</summary>
    public Task<IReadOnlyList<Extensibility.SourceLocation>> FindReferencesAsync(
        string filePath, string text, int position) =>
        WithUpdatedDocumentAsync(filePath, text,
            () => _languageService.FindReferencesAsync(filePath, position));

    /// <summary>Symbols across the solution matching a query.</summary>
    public Task<IReadOnlyList<Extensibility.SourceLocation>> SearchSymbolsAsync(string query) =>
        _languageService.SearchSymbolsAsync(query);

    /// <summary>
    /// The same search, with each symbol's name and kind, for a list that shows them.
    /// </summary>
    public Task<IReadOnlyList<RoslynLanguageService.FoundSymbol>> SearchSymbolDetailsAsync(string query) =>
        _languageService.SearchSymbolDetailsAsync(query);

    /// <summary>
    /// Pushes the editor's current text to the language service before asking
    /// it something.
    ///
    /// The workspace copy lags what the user is typing, and answering from it
    /// would point at positions that have since moved.
    /// </summary>
    private async Task<T> WithUpdatedDocumentAsync<T>(
        string filePath, string text, Func<Task<T>> ask)
    {
        await _languageService.UpdateDocumentAsync(filePath, text).ConfigureAwait(true);
        return await ask().ConfigureAwait(true);
    }

    /// <summary>
    /// Completions for the editor: Roslyn for Visual Basic, the file's own
    /// language for everything else.
    /// </summary>
    public Task<IReadOnlyList<CompletionItem>> GetCompletionsAsync(
        string filePath, int offset, string? currentText = null, char? typed = null) =>
        RoutedProviderFor(filePath) is { } provider
            ? ProviderCompletionsAsync(provider, filePath, offset, currentText ?? TextOf(filePath))
            : _languageService.GetCompletionsAsync(filePath, offset, currentText, typed: typed);

    /// <summary>Whether typing a character opens the list there, as Roslyn decides.</summary>
    public Task<bool> ShouldTriggerCompletionAsync(string filePath, int offset, string currentText, char typed) =>
        _languageService.ShouldTriggerCompletionAsync(filePath, offset, currentText, typed);

    public Task<string?> GetQuickInfoAsync(string filePath, int offset) =>
        _languageService.GetQuickInfoAsync(filePath, offset);

    /// <summary>
    /// What the symbol at a position is, in the shape every language fills.
    ///
    /// Asked of the language that owns the file rather than of Roslyn, so a
    /// language with no compilation still has something to say.
    /// </summary>
    public async Task<Basalt.Extensibility.SymbolDescription?> DescribeSymbolAsync(
        string filePath, int offset, string currentText)
    {
        if (DescriberFor(filePath) is { } describer)
            return await describer
                .DescribeAsync(
                    new Basalt.Extensibility.LanguageDocument(filePath, currentText), offset)
                .ConfigureAwait(true);

        // A language with no describer of its own (Razor) answers hover through
        // its navigation provider, as the other routed questions do.
        return RoutedProviderFor(filePath) is { } provider
            ? await ProviderQuickInfoAsync(provider, filePath, offset, currentText).ConfigureAwait(true)
            : null;
    }

    /// <summary>What the call being written at a position expects.</summary>
    public async Task<Basalt.Extensibility.SymbolDescriptionSet?> DescribeCallAsync(
        string filePath, int offset, string currentText)
    {
        if (DescriberFor(filePath) is not { } describer) return null;

        return await describer
            .DescribeCallAsync(
                new Basalt.Extensibility.LanguageDocument(filePath, currentText), offset)
            .ConfigureAwait(true);
    }

    private Basalt.Extensibility.ISymbolDescriptionProvider? DescriberFor(string filePath) =>
        Languages.ForFile(filePath)?.Descriptions;

    /// <summary>
    /// What the call being written expects.
    ///
    /// The language service could answer and the editor never asked: typing
    /// an open bracket showed nothing, and the parameters had to be looked up
    /// somewhere else.
    /// </summary>
    public Task<Basalt.Extensibility.SignatureHelp?> GetSignatureHelpAsync(
        string filePath, int offset, string currentText) =>
        _languageService.GetSignatureHelpAsync(filePath, offset, currentText);

    /// <summary>
    /// Recomputes the problems of one document. A Razor view's problems come
    /// from the Razor provider, already placed on the template; Visual Basic
    /// keeps the compiler path it always had.
    /// </summary>
    /// <param name="document">The document to check.</param>
    /// <param name="cancellation">Ends the analysis when a newer code style made it pointless.</param>
    public async Task RefreshDiagnosticsAsync(EditorDocumentViewModel document, CancellationToken cancellation = default)
    {
        // A closed document is not checked: pushing its text into the
        // workspace would bring back an edit the user discarded.
        if (!OpenDocuments.Contains(document) || !IsChecked(document.FilePath)) return;

        // A check that finishes after the text changed describes text that is
        // gone: a slower, older one (the first, which builds the compilation)
        // used to overwrite a newer one's result. The newer check reports.
        // The same goes for a check that started under an older code style:
        // the style change started its own check of this document.
        var text = document.Text;
        var filePath = document.FilePath;
        var codeStyleGeneration = _codeStyleGeneration;
        var projectGeneration = Volatile.Read(ref _projectEvaluationGeneration);
        var linkedContext = _languageService.SelectedLinkedDocumentContext(filePath);

        if (RoutedProviderFor(filePath) is { } provider)
        {
            var found = await ProviderDiagnosticsAsync(provider, filePath, text)
                .ConfigureAwait(true);

            if (IsCurrent(document, filePath, text, codeStyleGeneration, projectGeneration))
                ReplaceDiagnosticsOf(filePath, found);
            return;
        }

        await _languageService.UpdateDocumentAsync(filePath, text, cancellation).ConfigureAwait(true);
        var diagnostics = await _languageService.GetDiagnosticsAsync(filePath, cancellation).ConfigureAwait(true);

        if (DiagnosticsComputedForTests is { } hold) await hold(document).ConfigureAwait(true);

        if (linkedContext == _languageService.SelectedLinkedDocumentContext(filePath)
            && IsCurrent(document, filePath, text, codeStyleGeneration, projectGeneration))
            ReplaceDiagnosticsOf(filePath, diagnostics);
    }

    private bool IsCurrent(
        EditorDocumentViewModel document, string checkedPath, string checkedText,
        int codeStyleGeneration, int projectGeneration) =>
        document.Text == checkedText
        && document.FilePath == checkedPath
        && codeStyleGeneration == _codeStyleGeneration
        && projectGeneration == Volatile.Read(ref _projectEvaluationGeneration)
        && OpenDocuments.Contains(document);

    /// <summary>
    /// Replaces the diagnostics of one file and keeps those of every other, as
    /// the last build produced them, announcing the change once.
    /// </summary>
    internal void ReplaceDiagnosticsOf(string filePath, IEnumerable<IdeDiagnostic> diagnostics)
    {
        var kept = Diagnostics
            .Where(d => !string.Equals(d.FilePath, filePath, StringComparison.Ordinal))
            .Concat(diagnostics);

        Diagnostics.ReplaceAll(kept);
    }

    /// <summary>
    /// Writes a line to the output panel.
    ///
    /// Public so the debugger can report what the program being debugged
    /// prints, which belongs in the same place as build and run output.
    /// </summary>
    public void WriteOutput(string line) => AppendOutput(line);

    /// <summary>
    /// Puts the IDE back to "nothing running", wherever the news came from.
    ///
    /// Process.Exited is raised on a threadpool thread some time after the
    /// process actually dies, so this ignores two kinds of late news: a
    /// generation Stop already reported as stopped, and a generation that is
    /// no longer the one running — either one would overwrite "Application
    /// stopped", or a status a newer run has since set, with a stale exit
    /// code that nobody asked about.
    /// </summary>
    private void OnRunExited(int code, int generation) => OnUiThread(() =>
    {
        EndHotReloadOf(generation);

        if (generation != _runGeneration || generation == _stoppedRunGeneration) return;

        IsRunning = false;
        StatusMessage = Localizer.Get(StringKeys.StatusRunExited, code);
        AppendOutput(Localizer.Get(StringKeys.StatusApplicationExited, code));
    });

    /// <summary>Reports a finished run, as the process does. For tests.</summary>
    internal void ReportRunExitedForTests(int code) => OnRunExited(code, _runGeneration);

    /// <summary>
    /// Reports a finished run tagged with a specific generation, so a test
    /// can simulate the exit of a run that is no longer the current one
    /// arriving after a newer run has already started.
    /// </summary>
    internal void ReportRunExitedForTests(int code, int generation) => OnRunExited(code, generation);

    /// <summary>Says a program is running, for tests that need it to stop.</summary>
    internal void SetRunningForTests(bool running) => IsRunning = running;

    /// <summary>The "dotnet" arguments the last run launched with. For tests.</summary>
    internal IReadOnlyList<string> LastLaunchArgumentsForTests => _runService.LastArguments;

    /// <summary>
    /// Runs something on the interface thread.
    /// </summary>
    /// <remarks>
    /// Anything that reaches this view model from a process, a build or a
    /// debugger arrives on a thread of its own, and everything listening to
    /// it is a control. Posted rather than waited for: the thread that
    /// reported has other work, and blocking it to let the interface catch
    /// up is how a deadlock starts.
    /// </remarks>
    private static void OnUiThread(Action work)
    {
        if (Dispatcher.UIThread.CheckAccess()) work();
        else Dispatcher.UIThread.Post(work);
    }

    private const int MaxOutputLines = 5000;
    private readonly List<string> _pendingOutput = [];
    private bool _outputDrainScheduled;

    private void AppendOutput(string line)
    {
        // Onto the UI thread first: MSBuild reports each line from a worker,
        // and adding to the collection from there raises CollectionChanged on
        // that thread — where the panel handling it touches controls and
        // Avalonia throws. It brought the whole application down mid-build.
        //
        // The lines of a burst are queued and added together, so a build that
        // prints thousands of lines raises a handful of events, not thousands.
        if (!Dispatcher.UIThread.CheckAccess())
        {
            lock (_pendingOutput)
            {
                _pendingOutput.Add(line);
                if (_outputDrainScheduled) return;
                _outputDrainScheduled = true;
            }

            Dispatcher.UIThread.Post(DrainOutput);
            return;
        }

        // Anything queued from a worker came first.
        DrainOutput();
        BuildOutput.AddRange([line], MaxOutputLines);
    }

    private void DrainOutput()
    {
        string[] lines;
        lock (_pendingOutput)
        {
            lines = [.. _pendingOutput];
            _pendingOutput.Clear();
            _outputDrainScheduled = false;
        }

        // The cap keeps unbounded output from eating memory during long builds.
        BuildOutput.AddRange(lines, MaxOutputLines);
    }

    /// <summary>
    /// Infers the code-behind language from the project containing the file,
    /// walking up the folders to the first project file.
    /// </summary>
    private static SourceLanguage DetectProjectLanguage(string filePath)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(filePath));

        while (directory is not null)
        {
            if (Directory.EnumerateFiles(directory, "*.vbproj").Any()) return SourceLanguage.VisualBasic;
            directory = Path.GetDirectoryName(directory);
        }

        // Nothing recognisable above the file: Visual Basic, which is the
        // only language Basalt has, rather than a guess it cannot honour.
        return SourceLanguage.VisualBasic;
    }

    public void Dispose()
    {
        EndHotReload();

        foreach (var (session, registration) in _avaloniaPreviews)
        {
            registration.StopWatchingSources();
            session.ReleasePreviewContext();
            registration.Context?.Unload();
        }
        _avaloniaPreviews.Clear();

        _languageService.Dispose();
        _runService.Dispose();
        _formattingService.Dispose();
    }
}
