using Avalonia;
using Avalonia.Controls;
using Dock.Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Dock.Model.Core;
using Basalt.Core.Features;
using Basalt.Core.Localization;
using Basalt.Core.Model;
using Basalt.Core.Commands;
using Basalt.Core.Services;
using Basalt.Extensibility.Interpretation;
using Basalt.Core.Settings;
using Basalt.Designer;
using Basalt.Extensibility;
using Basalt.Designer.Toolbox;
using Basalt.Shell.Controls;
using Basalt.Shell.Docking;
using Basalt.Shell.ViewModels;
using TestResult = Basalt.Core.Services.TestResult;
using Basalt.Workspace.Ai;
using Basalt.Workspace.Testing;

namespace Basalt.Shell;

public partial class MainWindow : Window
{
    /// <summary>
    /// What the window shows.
    /// </summary>
    /// <remarks>
    /// Held directly rather than read back out of DataContext. Reading it
    /// asks Avalonia for a control property, which throws outright when the
    /// caller is on another thread — and a handler for a view model event can
    /// be. That is how the IDE came down whenever a run ended: the property
    /// was raised from a threadpool thread, and the handler died reading this.
    ///
    /// The raise is marshalled now, and this makes the getter safe whether it
    /// is or not.
    /// </remarks>
    private MainWindowViewModel ViewModel => _viewModel;

    private readonly MainWindowViewModel _viewModel;

    private readonly IdeDockFactory _factory = new();

    /// <summary>Already-built contents, one per panel or document.</summary>
    private readonly Dictionary<IDockable, Control> _contents = [];

    /// <summary>Open dockable documents, indexed by ViewModel.</summary>
    private readonly Dictionary<EditorDocumentViewModel, IdeDocument> _documents = [];

    private SearchPanel? _search;
    private OutlinePanel? _outline;
    private ReferencesPanel? _references;
    private CallStackPanel? _callStack;
    private VariablesPanel? _variables;
    private BreakpointsPanel? _breakpoints;
    private WatchPanel? _watch;
    private GitChangesPanel? _gitChanges;
    private GitHistoryPanel? _gitHistory;
    private BranchPanel? _branches;
    private DiffView? _diff;
    private TestExplorerPanel? _tests;

    /// <summary>
    /// From the moment a run of the tests is asked for until its results are
    /// shown. The runner's own process is not a reliable signal: it starts
    /// only after the build gate is won, and the toolbar is greyed out in the
    /// meantime.
    /// </summary>
    private bool _testRunInProgress;

    private AiChatPanel? _assistant;

    /// <summary>The conversation with the assistant, which outlives one question.</summary>
    private AiAssistantController? _assistantController;

    /// <summary>The vendor and model the assistant panel last described.</summary>
    private (string Vendor, string Model)? _shownAssistant;

    /// <summary>Where the assistants' API keys are kept.</summary>
    private readonly IApiKeyStore _apiKeys;

    /// <summary>What the assistant talks through when a test replaces it; null in the IDE.</summary>
    private readonly AiAssistantServices? _aiServices;

    /// <summary>
    /// Every command the IDE offers, and the keys assigned to them.
    ///
    /// One registry behind the menus, the toolbar, the keyboard and the
    /// palette, so none of them can disagree about what a key does.
    /// </summary>
    private CommandRegistry _commands = LoadCommands(new SettingsStore().Load());

    /// <summary>The first half of a chord waiting for its second key; see <see cref="ShortcutChords"/>.</summary>
    private readonly ShortcutChords _chords = new();

    /// <summary>The status bar text before a chord began to wait, and the text the chord showed; null when none waits.</summary>
    private (string Before, string Waiting)? _chordStatus;

    /// <summary>
    /// Builds the registry from what the user chose.
    ///
    /// The scheme decides the defaults; what the user assigned by hand is
    /// applied on top, so a later change to the defaults still reaches them.
    /// </summary>
    private static CommandRegistry LoadCommands(IdeSettings settings)
    {
        var keyboard = settings.Keyboard;

        var scheme = Enum.TryParse<KeyboardScheme>(keyboard.Scheme, out var chosen)
            ? chosen
            : KeyboardScheme.Basalt;

        var registry = IdeCommands.CreateRegistry(scheme);

        registry.ApplyCustomisations(keyboard.Shortcuts.ToDictionary(
            pair => pair.Key,
            pair => pair.Value.Length == 0 ? null : pair.Value,
            StringComparer.Ordinal));

        return registry;
    }

    /// <summary>Finds and runs the tests of the solution.</summary>
    private DotnetTestService _testService = null!;

    /// <summary>
    /// The debugging session, which outlives any one open file: a breakpoint
    /// set and then closed must still stop when the program runs.
    /// </summary>
    // Marshalling on: the adapter answers on a reader thread of its own, and
    // every subscriber here is a control. Set by the window because only a
    // running window has a dispatcher that is actually pumped.
    private readonly DebugSession _debug = new() { MarshalToInterface = true };

    /// <summary>Breakpoint margins of the open editors, indexed by file.</summary>
    private readonly Dictionary<string, BreakpointMargin> _margins = new(StringComparer.Ordinal);

    /// <summary>Where the user's settings are kept between sessions.</summary>
    private readonly SettingsStore _settingsStore = new();

    /// <summary>The languages the IDE knows, which contribute their own settings.</summary>
    private LanguageRegistry Languages => ViewModel.Languages;
    private SolutionExplorerPanel? _solutionExplorer;
    private ToolboxPanel? _toolbox;
    private PropertyPanel? _properties;
    private ElementTreePanel? _elementTree;
    private EventsPanel? _events;

    /// <summary>The surface the pointer was last over, for toolbox drops.</summary>
    private DesignSurface? _activeSurface;

    public MainWindow() : this(null) { }

    /// <summary>
    /// Builds the window, opening the given solution at startup.
    /// The path comes from the command-line arguments, so the IDE can be
    /// launched directly on a project.
    /// </summary>
    public MainWindow(string? solutionToOpen) : this(solutionToOpen, null) { }

    /// <summary>
    /// What this build offers the user. Chosen by the caller, so a test can
    /// show the legacy Basic dialects without any static switch.
    /// </summary>
    public IdeFeatures Features { get; }

    /// <summary>
    /// The window with its assistant's key store and backend chosen by the
    /// caller. Tests pass an in-memory store and a fake backend, so nothing
    /// reaches the OS keychain or a model provider. The features default to
    /// <see cref="IdeFeatures.Default"/>, which is what a user sees.
    /// </summary>
    internal MainWindow(string? solutionToOpen, AiAssistantServices? assistant, IdeFeatures? features = null)
    {
        Features = features ?? IdeFeatures.Default;
        _aiServices = assistant;
        _apiKeys = assistant?.Keys ?? new ApiKeyStore();

        InitializeComponent();

        // ApplySettings (below) only runs once the Settings window pushes a
        // live change; nothing else ever read the saved theme, so a window
        // opened with Dark already on disk still started in App.axaml's
        // hard-coded Light until the user reopened Settings and touched the
        // chooser. Applied before BuildLayout so every panel it builds
        // resolves its DynamicResource brushes against the right variant
        // from its first layout pass rather than flashing from light to dark.
        //
        // Guarded on a settings file actually existing: nothing was ever
        // saved on a first run, and DockThemeChromeTests (among others) sets
        // Application.RequestedThemeVariant directly before building a window
        // to render one theme's chrome without a settings file at all - this
        // must not stomp that back to Light.
        if (File.Exists(_settingsStore.FilePath))
            ApplyTheme(_settingsStore.Load().Appearance.Theme);

        var viewModel = new MainWindowViewModel(Features);
        _viewModel = viewModel;

        // The window owns the settings file, so it is what lends the view
        // model a way to remember what was open.
        viewModel.LoadSettings = () => _settingsStore.Load();
        viewModel.SaveSettings = settings => _settingsStore.Save(settings);

        // Read here as well as on every change in Settings: a window opened on
        // a file that says "don't format on save" must not format on save.
        viewModel.FormatOnSave = _settingsStore.Load().Editor.FormatOnSave;

        // The tree is a control here; what was unfolded in it belongs to the
        // session, which the view model keeps.
        viewModel.ReadExpandedFolders = () => _solutionExplorer?.ExpandedFolders();
        viewModel.WriteExpandedFolders = folders => _solutionExplorer?.ExpandFolders(folders);

        viewModel.ActiveDocumentChanged += (_, _) => ShowActiveDocument();

        // Stop is lit only while something is running, and a run that ended
        // on its own left it lit with nothing to stop.
        viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainWindowViewModel.IsRunning))
                ShowDebugState();

            // The Build menu names the startup project. Opening a solution sets the project after the solution path
            // is raised, so the menu is installed again on the next turn of the dispatcher, when both are set.
            if (e.PropertyName is nameof(MainWindowViewModel.StartupProject) or nameof(MainWindowViewModel.SolutionPath))
                Dispatcher.UIThread.Post(() => InstallMenu(viewModel));
        };

        DataContext = viewModel;
        InitializeDocumentViewLifetime();
        InitializeProgramTerminals();
        ApplySavedExceptionBreaks();
        InitializeSaveChanges();
        InitializeWindowTitle();

        InstallMenu(viewModel);
        ShowRecentOnWelcome();
        ShowWelcomeDescriptions();
        BuildLayout(viewModel);

        if (solutionToOpen is not null)
            Loaded += (_, _) => Guarded.Run(
                () => viewModel.OpenSolutionAsync(solutionToOpen),
                ViewModel.WriteOutput, "ide");





    }

    /// <summary>Creates the dockable layout and wires up the panel contents.</summary>
    private void BuildLayout(MainWindowViewModel viewModel)
    {
        _factory.TerminalWorkingDirectory = Directory.GetCurrentDirectory();

        // Remembered so the next session can start where this one left off.
        viewModel.Opened += (_, opened) => Remember(opened.Path, opened.IsSolution);

        _solutionExplorer = new SolutionExplorerPanel(viewModel);

        // Finding the open file in the tree by hand means scrolling a project
        // the size of a real one.
        _solutionExplorer.SyncRequested += (_, _) =>
        {
            if (viewModel.ActiveDocument is { } active)
                _solutionExplorer.Reveal(active.FilePath);
        };
        _solutionExplorer.FileOpened += (_, node) => Guarded.Run(
            () => viewModel.OpenExplorerNodeAsync(node),
            ViewModel.WriteOutput, "ide");

        _toolbox = new ToolboxPanel();
        _toolbox.ControlChosen += (_, item) =>
        {
            // Beside whatever is selected, which is what the user just put
            // there. The pointer position was used before, but by the time a
            // toolbox entry is double-clicked the pointer has left the
            // surface and that reading is stale: adding a second control
            // aimed it at wherever the mouse happened to cross last, which
            // is why a second button would not go into a StackPanel.
            //
            // InsertFromToolbox walks up from whatever it is given until
            // something can hold a child, so naming the selection is enough:
            // a Button selected inside a StackPanel sends the new control to
            // the panel.
            var designer = ViewModel.ActiveDesigner;

            var container = designer?.Selection
                ?? _activeSurface?.ContainerAt(_activeSurface.LastPointerPosition);

            designer?.InsertFromToolbox(item, container);
            _properties?.Show(designer);
        };

        // The tree reaches what the surface cannot click: a container its own
        // children cover completely.
        _elementTree = new ElementTreePanel();

        _elementTree.ElementSelected += (_, element) =>
        {
            var designer = ViewModel.ActiveDesigner;
            if (designer is null) return;

            designer.Select(element);

            _activeSurface?.Refresh();
            _properties?.Show(designer);
        };

        // Dragged onto a container it goes inside it; onto a plain control
        // it joins that control's parent, which is what "put it next to this
        // one" means and is what the gesture looks like.
        _elementTree.ElementMoved += (_, move) =>
        {
            if (ViewModel.ActiveDesigner is not { } designer) return;

            var into = DesignerSession.CanHoldChildren(move.Onto) ? move.Onto : move.Onto.Parent;

            if (into is null) return;

            designer.Reparent(move.Moved, into, 0, 0, 0, 0);

            _activeSurface?.Refresh();
            _properties?.Show(designer);
            _elementTree?.Show(designer);
            _events?.Show(designer);
        };

        _contents[_factory.ElementTree] = _elementTree;

        // The events of whatever is selected, and a way to wire the ones a
        // double click on the surface does not reach. Hosted inside the
        // Properties panel itself, the way Visual Studio's own Properties
        // window hosts Events — there is no separate dockable for it.
        _events = new EventsPanel();

        _events.HandlerRequested += (_, name) =>
        {
            if (ViewModel.ActiveDesigner is not { } designer) return;

            Guarded.Run(
                () => AttachHandlerAsync(designer, name),
                ViewModel.WriteOutput, "designer");
        };

        BuildDatabaseClient();

        _properties = new PropertyPanel { EventsContent = _events };

        _contents[_factory.SolutionExplorer] = _solutionExplorer;
        _contents[_factory.Toolbox] = _toolbox;
        _contents[_factory.Properties] = _properties;
        InitializeDesignerToolDocks();
        _contents[_factory.Problems] = new ProblemsPanel(viewModel, OpenDiagnostic);
        _contents[_factory.Output] = new OutputPanel(viewModel);
        _contents[_factory.Immediate] = new ImmediatePanel(viewModel, _debug);

        _search = new SearchPanel
        {
            EditorFor = path => CodeEditorFor(path) is { } code ? InnerEditor(code) : null,
            OpenFilePaths = () => viewModel.OpenDocuments.Where(d => !d.OpenInDesigner).Select(d => d.FilePath)
        };
        if (viewModel.LoadSettings?.Invoke() is { } startupSettings) _search.ApplySettings(startupSettings);
        _search.HitActivated += (_, hit) => Guarded.Run(
            () => OpenHitAsync(hit),
            ViewModel.WriteOutput, "ide");
        _contents[_factory.Search] = _search;

        _outline = new OutlinePanel();
        _outline.SymbolActivated += (_, symbol) => JumpWithinDocument(symbol.Range.Start.Line);
        _contents[_factory.Outline] = _outline;

        _references = new ReferencesPanel();
        _references.ReferenceActivated += (_, location) => Guarded.Run(
            () => OpenLocationAsync(location),
            ViewModel.WriteOutput, "ide");
        _contents[_factory.References] = _references;

        BuildDebugPanels();
        BuildGitPanels();
        BuildTestPanel();
        BuildAssistantPanel();
        BuildObjectBrowserPanel();
        BuildToolbar();
        ConnectContextMenus();

        // Tunnelling, so the debugging keys win over the editor's own handling
        // of F-keys before it consumes them.
        AddHandler(KeyDownEvent, OnKeyboardShortcut, RoutingStrategies.Tunnel);

        // A chord does not outlast the window: a key pressed after coming back is not the second half of one begun before.
        Deactivated += (_, _) => CancelChord();

        // A press anywhere is a change of attention, so it abandons a chord waiting for its second key too.
        AddHandler(PointerPressedEvent, (_, _) => CancelChord(), RoutingStrategies.Tunnel, handledEventsToo: true);

        viewModel.ActiveDocumentChanged += (_, _) => Guarded.Run(
            () => RefreshOutlineAsync(),
            ViewModel.WriteOutput, "ide");

        viewModel.ActiveDocumentChanged += (_, _) => Guarded.Run(
            async () =>
            {
                if (viewModel.ActiveDocument is { } document)
                    await RefreshEncodingAsync(document.FilePath);
            },
            ViewModel.WriteOutput, "ide");

        var layout = _factory.CreateLayout();
        _factory.InitLayout(layout);

        Docking.Factory = _factory;
        Docking.Layout = layout;

        // Dock asks the view for the content of each dockable: here we
        // return the controls built in code, terminals included.
        Docking.DataTemplates.Add(new FuncDataTemplate<IDockable>(
            (dockable, _) => dockable is null ? null : ContentFor(dockable)));

        AttachDocumentTabMenus();

        ViewModel.Operations.Changed += (_, _) =>
            Dispatcher.UIThread.Post(ShowRunningOperation);

        // Last, so a plugin adding a command or a control has the toolbox and
        // the registry already there to add it to.
        LoadPlugins();
    }

    /// <summary>
    /// Shows what is running, with a way to stop it.
    ///
    /// Hidden when nothing is: a stop button with nothing to stop is one the
    /// user has to work out the meaning of.
    /// </summary>
    private void ShowRunningOperation()
    {
        if (ViewModel.Operations.Current is { } operation)
        {
            CancelOperationLabel.Text = $"{operation.Description}  ✕";
            CancelOperationButton.IsVisible = true;
            return;
        }

        CancelOperationButton.IsVisible = false;
    }

    /// <summary>Stops whatever is running.</summary>
    private void OnCancelOperation(object? sender, RoutedEventArgs e)
    {
        ViewModel.Operations.CancelCurrent();

        CancelOperationLabel.Text = Localizer.Get(StringKeys.OperationStopping);
    }

    /// <summary>
    /// Gives each document tab its menu as it appears.
    ///
    /// Attached when the tab is realised rather than declared in a style,
    /// because each menu closes over the document it belongs to, and a style
    /// setter has no way to say which document a tab is showing.
    ///
    /// Driven by the open documents changing rather than by the dock being
    /// loaded: loading happens once, before anything is open, so a sweep
    /// there would find no tabs at all.
    /// </summary>
    private void AttachDocumentTabMenus() =>
        // On every layout pass of the dock rather than on an event from the
        // tab. Measured, because two likelier approaches do not work: a tab's
        // Loaded does not bubble (only the window's own arrives), and a sweep
        // posted when a document is opened runs while the dock has not built
        // the tab yet. LayoutUpdated fires after it has.
        Docking.LayoutUpdated += (_, _) => GiveTabsTheirMenus();

    /// <summary>Puts a menu on every document tab that has none yet.</summary>
    private void GiveTabsTheirMenus()
    {
        foreach (var tab in Docking.GetVisualDescendants().OfType<DocumentTabStripItem>())
        {
            Basalt.Shell.Docking.DocumentTabContentGuard.Apply(tab);
            GiveTabItsMenu(tab);
        }
    }

    /// <summary>
    /// Puts a menu on one tab.
    ///
    /// Each menu closes over the document its tab is showing, so a tab that
    /// comes to show a different one is given a new menu rather than keeping
    /// one that would close the wrong document.
    /// </summary>
    private void GiveTabItsMenu(DocumentTabStripItem tab)
    {
        if (tab.DataContext is not Basalt.Shell.Docking.IdeDocument document) return;

        if (tab.ContextMenu is { Tag: Basalt.Shell.Docking.IdeDocument already }
            && ReferenceEquals(already, document))
        {
            return;
        }

        var menu = Basalt.Shell.Docking.DocumentTabMenu.Build(document, OnDocumentTabCommand);

        menu.Tag = document;

        tab.ContextMenu = menu;
    }

    /// <summary>
    /// Carries out what was asked for on a document tab.
    ///
    /// The closing commands go to the dock, which already knows how to close
    /// others and to the right; the rest are ours.
    /// </summary>
    private async void OnDocumentTabCommand(
        object? sender, (Basalt.Shell.Docking.IdeDocument Document, Basalt.Shell.Docking.DocumentTabCommand Command) asked)
    {
        var (document, command) = asked;

        if (Basalt.Shell.Docking.DocumentTabMenu.Close(_factory, document, command))
        {
            // A tab that closed leaves the others where they were, so the
            // ones that appear in its place still need their menus.
            Dispatcher.UIThread.Post(GiveTabsTheirMenus, DispatcherPriority.Loaded);
            RefreshDesignerToolDocks();
            Dispatcher.UIThread.Post(RefreshDesignerToolDocks, DispatcherPriority.Loaded);
            return;
        }

        var path = document.Document.FilePath;

        switch (command)
        {
            case Basalt.Shell.Docking.DocumentTabCommand.CopyPath:
                await CopyToClipboardAsync(path);
                ViewModel.WriteOutput($"[editor] {Localizer.Get(StringKeys.EditorCopied, path)}");
                break;

            case Basalt.Shell.Docking.DocumentTabCommand.OpenContainingFolder:
                RevealInFileManager(path);
                break;
        }
    }

    /// <summary>
    /// Returns the control associated with a panel or document, creating it on
    /// first use. Reuse preserves state, caret position and history.
    /// </summary>
    private Control? ContentFor(IDockable dockable)
    {
        if (_headed.TryGetValue(dockable, out var already)) return already;

        if (!_contents.TryGetValue(dockable, out var content))
        {
            content = dockable switch
            {
                TerminalTool terminal => NewTerminal(terminal),
                IdeDocument ideDocument => CreateDocumentView(ideDocument.Document),
                _ => null
            };

            if (content is not null) _contents[dockable] = content;
        }

        if (content is null) return null;

        // A document is named by its own tab and Dock's title bar names a
        // panel; the header only adds the panel's row of actions.
        var headed = dockable is IdeTool tool
            ? new PanelHeader(tool.Title ?? "", content, ToolsOf(content))
            : content;

        _headed[dockable] = headed;
        if (dockable is IdeDocument) RefreshDesignerToolDocks();

        return headed;
    }

    /// <summary>
    /// Starts a repository in the solution's folder.
    ///
    /// The commonest moment to want one is just after making a solution, and
    /// until now that meant leaving for a terminal.
    /// </summary>
    private async Task StartRepositoryAsync()
    {
        if (ViewModel.SolutionPath is not { } solution)
        {
            ViewModel.StatusMessage = Localizer.Get(StringKeys.StatusNoProject);
            return;
        }

        var folder = Path.GetDirectoryName(Path.GetFullPath(solution));

        if (folder is null) return;

        var started = await Basalt.Workspace.GitSourceControlService
            .InitializeAsync(folder, "First commit");

        ViewModel.StatusMessage = Localizer.Get(started
            ? StringKeys.StatusRepositoryCreated
            : StringKeys.StatusRepositoryExists);

        if (!started) return;

        await ViewModel.DetectRepositoryAgainAsync();
        await RefreshGitAsync();
    }

    /// <summary>
    /// The buttons a panel wants in its header, when it has any.
    /// </summary>
    private static Control? ToolsOf(Control content) => content switch
    {
        SolutionExplorerPanel explorer => explorer.Tools,
        _ => null
    };

    /// <summary>
    /// The panels as Dock sees them: the control plus the header above it.
    ///
    /// Kept apart from <c>_contents</c>, which holds the panels themselves and
    /// is what the rest of the window looks things up in.
    /// </summary>
    private readonly Dictionary<IDockable, Control> _headed = [];

    /// <summary>
    /// The drawing of a .axaml, or an explanation when it cannot be drawn.
    /// </summary>
    private Control DesignSurfaceFor(EditorDocumentViewModel document)
    {
        if (WinFormsDesignerView.IsDesignerPath(document.FilePath))
        {
            var forms = new WinFormsDesignerView(document, OpenWinFormsCodeAsync, FindWinFormsCode, GetWinFormsCodeAsync,
                ViewModel.PreviewWinFormsRenameAsync, dockTools: true, createCode: CreateWinFormsCodeAsync,
                subscribeToBuilds: ViewModel.SubscribeToSuccessfulBuilds, writeOutput: ViewModel.WriteOutput);
            forms.PropertiesPanelRequested += () => ShowTool(_factory.Properties);
            return forms;
        }
        var session = ViewModel.DesignerSessionFor(document);

        // A file the designer cannot read: show why. The markup is a click
        // away in the other half, which is where it gets repaired.
        if (session is null) return BrokenDesignerView(document);

        var surface = new DesignSurface
        {
            Session = session,

            // A form opened from a .frm gets the designer Visual Basic 6 had:
            // the dotted grid, the grey surface and the small filled handles
            // are most of why one is recognisable at a glance, and someone
            // opening a twenty-year-old form is expecting to recognise it.
            Look = document.FilePath is { } path
                && path.EndsWith(".frm", StringComparison.OrdinalIgnoreCase)
                    ? DesignerLook.VisualBasic6
                    : DesignerLook.Modern,
        };

        surface.MenuCommand += (_, command) => RunDesignerMenu(session, surface, command);

        surface.DesignedSizeChanged += (_, size) => ShowDesignedSize(size);

        surface.HandlerRequested += (_, _) => Guarded.Run(
            () => AttachHandlerAsync(session),
            ViewModel.WriteOutput, "designer");

        surface.SelectionChanged += (_, _) =>
        {
            _properties?.Show(session);
            _elementTree?.Follow(session.Selection);
            _events?.Show(session);
        };

        // Rebuilt whenever the markup changes: a control added or moved is a
        // different shape, and a tree showing the old one points at nodes no
        // longer in the file.
        session.DocumentModified += (_, _) => _elementTree?.Show(session);

        // Remembered so the toolbox knows where to put a new control: the
        // panel and the surface are built separately, and without this a
        // control dropped into a nested panel landed in the root instead.
        surface.PointerEntered += (_, _) => _activeSurface = surface;

        _activeSurface ??= surface;

        return surface;
    }

    /// <summary>
    /// What is shown when a .axaml will not parse: the reason, and the text.
    ///
    /// The text especially — a broken XAML is repaired by editing it, and an
    /// empty surface leaves nothing to edit.
    /// </summary>
    private Control BrokenDesignerView(EditorDocumentViewModel document)
    {
        var reason = ViewModel.DesignerProblems.TryGetValue(document, out var problem)
            ? problem
            : Localizer.Get(StringKeys.DesignerCannotShow);

        var banner = new Border
        {
            Background = new Avalonia.Media.SolidColorBrush(
                Avalonia.Media.Color.FromArgb(0x22, 0xD9, 0x53, 0x1E)),
            Padding = new Thickness(12, 8),
            Child = new StackPanel
            {
                Orientation = Avalonia.Layout.Orientation.Horizontal,
                Spacing = 8,
                Children =
                {
                    new IconView { Kind = IconKind.Warning, IconSize = 14 },
                    new TextBlock
                    {
                        Text = reason,
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap
                    }
                }
            }
        };

        var editor = TextEditorFor(document);

        DockPanel.SetDock(banner, Avalonia.Controls.Dock.Top);

        return new DockPanel { Children = { banner, editor } };
    }

    private Control CreateDocumentView(EditorDocumentViewModel document)
    {
        if (Path.GetExtension(document.FilePath).Equals(".resx", StringComparison.OrdinalIgnoreCase))
            return new ResourceEditor(document, () => TextEditorFor(document));

        if (document.OpenInDesigner)
        {
            // Both halves of the same file in one tab, with a way to change
            // which is showing: the markup used to be reachable only by
            // closing the file and opening it again from another menu entry.
            var host = new DesignerHost(
                document,
                () => DesignSurfaceFor(document),
                () => TextEditorFor(document));
            host.ViewChanged += (_, _) => RefreshDesignerToolDocks();
            return host;
        }

        return TextEditorFor(document);
    }

    /// <summary>
    /// A code editor for a document, wired to the shell.
    ///
    /// Shared with the fallback shown when the designer cannot read a file:
    /// that one needs a real editor, not a read-only copy of the text.
    /// </summary>
    private CodeEditor TextEditorFor(EditorDocumentViewModel document)
    {
        var editor = new CodeEditor(document, ViewModel) { SuggestionProvider = InlineSuggestions };
        WireSmartTags(editor);

        // The settings the user already chose apply to this editor too, not
        // only to the ones open when they chose them.
        editor.ApplySettings(_settingsStore.Load());

        editor.CaretMoved += (_, _) => ShowCaretPosition();

        // Also once the editor is in the tree: without this the status bar
        // stays blank until the caret happens to move, which reads as the
        // fields not working. Posted rather than run at once, because at the
        // moment of attaching the inner text editor is not yet realised and
        // CurrentEditor finds nothing.
        editor.AttachedToVisualTree += (_, _) =>
            Dispatcher.UIThread.Post(
                () =>
                {
                    ShowCaretPosition();

                    // And the caret goes into the editor. Without this an
                    // opened file could be read and not typed into until it
                    // was clicked: keystrokes went nowhere, so the completion
                    // list never opened and no tooltip ever appeared.
                    editor.FocusText();
                },
                DispatcherPriority.Loaded);

        editor.EditorMenu.CommandChosen += (_, command) => Guarded.Run(
            () => RunEditorCommandAsync(command, editor),
            ViewModel.WriteOutput, "ide");

        ConnectDebugging(editor);
        _ = ShowGitChangesInMarginAsync(editor);

        return editor;
    }

    /// <summary>
    /// Connects an editor to the debugging session.
    ///
    /// The margin reports clicks into the session, which owns the breakpoints,
    /// and the session's existing breakpoints for this file are drawn straight
    /// away: reopening a file must show the breakpoints already set in it.
    /// </summary>
    private void ConnectDebugging(CodeEditor editor)
    {
        // Read from editor.FilePath at the moment each closure runs rather
        // than capturing it once here: a rename in Solution Explorer
        // retargets the document this editor shows (EditorDocumentViewModel
        // .Retarget), and editor.FilePath follows it. A path captured into a
        // local here would not — it would go on reporting clicks against the
        // name the file had when the tab was opened, long after that name
        // stopped existing on disk. See RetargetDebuggingFor in
        // MainWindow.ExplorerCommands.cs for the other half: moving what is
        // already keyed by the old path.
        _margins[editor.FilePath] = editor.BreakpointMargin;

        editor.BreakpointMargin.Toggled += (_, line) => Guarded.Run(
            () => _debug.ToggleBreakpointAsync(editor.FilePath, line),
            ViewModel.WriteOutput, "ide");

        editor.BreakpointMargin.ConditionRequested += (_, line) => Guarded.Run(
            () => EditBreakpointConditionAsync(editor.FilePath, line),
            ViewModel.WriteOutput, "ide");

        editor.BreakpointMargin.RunToLineRequested += (_, line) => Guarded.Run(
            () => RunToLineAsync(editor.FilePath, line),
            ViewModel.WriteOutput, "ide");

        RefreshBreakpointDisplay(editor.FilePath);

        // Hovering a variable while stopped reads its value, the same way
        // the Locals panel below does.
        ConnectDebugHover(editor);

        // While stopped in this file, mark the line execution is on.
        if (_debug.CurrentFrame is { } frame &&
            string.Equals(frame.FilePath, editor.FilePath, StringComparison.Ordinal))
        {
            editor.BreakpointMargin.ShowCurrentLine(frame.Line);
        }
    }

    /// <summary>Opens or brings to the front the active document in the central area.</summary>
    private void ShowActiveDocument()
    {
        if (ActingDocument is not { } document)
        {
            RefreshDesignerToolDocks();
            return;
        }
        if (_factory.DocumentArea is not { } area) return;

        if (!_documents.TryGetValue(document, out var dockable))
        {
            dockable = new IdeDocument(document);
            _documents[document] = dockable;
            _factory.AddDockable(area, dockable);
        }

        _factory.SetActiveDockable(dockable);
        _factory.SetFocusedDockable(area, dockable);

        // And the caret into the text. Dock focuses the panel; the editor
        // inside it stays unfocused, so switching back to a tab left the
        // keyboard pointing at nothing.
        Dispatcher.UIThread.Post(
            () => CurrentCodeEditor()?.FocusText(), DispatcherPriority.Loaded);

        // The tab for this document has just been asked for; its menu is put
        // on once the tab itself has been realised.
        Dispatcher.UIThread.Post(GiveTabsTheirMenus, DispatcherPriority.Loaded);
        RefreshDesignerToolDocks();
        Dispatcher.UIThread.Post(RefreshDesignerToolDocks, DispatcherPriority.Loaded);

        if (document.OpenInDesigner)
        {
            var designer = ViewModel.DesignerSessionFor(document);

            _properties?.Show(designer);
            _elementTree?.Show(designer);
            _events?.Show(designer);
        }
    }

    /// <summary>Opens a search result and puts the caret on the hit.</summary>
    private async Task OpenHitAsync(Basalt.Workspace.Search.SearchHit hit)
    {
        if (!File.Exists(hit.FilePath)) return;

        await ViewModel.OpenFileAsync(hit.FilePath);

        // The editor is created by the document change, so moving the caret is
        // queued until after that has happened. The opened file is the active
        // document by then, so CurrentEditor() resolves to its editor rather
        // than whichever document happened to be first in the tab list.
        // A single posted move was dropped whenever the editor was not realised
        // yet, which left the caret on line 1: the helper retries until it is.
        if (ViewModel.ActiveDocument is not { } target) return;

        GoToLineWhenReady(target, hit.Line, hit.Column, landed: () =>
        {
            CurrentEditor()?.Select(hit.Offset, hit.Length);
        });
    }

    /// <summary>Rebuilds the outline for the document now in front.</summary>
    private async Task RefreshOutlineAsync()
    {
        if (_outline is null) return;

        if (ViewModel.ActiveDocument is not { OpenInDesigner: false } document)
        {
            _outline.Clear();
            return;
        }

        var symbols = await ViewModel
            .GetDocumentSymbolsAsync(document.FilePath, document.Text)
            .ConfigureAwait(true);

        _outline.Show(symbols);
    }

    /// <summary>Jumps to where the symbol under the caret is declared.</summary>
    private async Task GoToDefinitionAsync()
    {
        if (CurrentEditor() is not { } editor) return;
        if (ActingDocument is not { } document) return;

        RecordCurrentPosition();

        var target = await ViewModel
            .GoToDefinitionAsync(document.FilePath, editor.Text, editor.CaretOffset)
            .ConfigureAwait(true);

        if (target is not { } found)
        {
            ViewModel.StatusMessage = Localizer.Get(StringKeys.StatusNoDefinition);
            return;
        }

        await JumpToAsync(found.FilePath, found.Line, found.Column);
    }

    /// <summary>
    /// Marks the lines of a file that differ from the last commit.
    ///
    /// Silent when the file is not in a repository, which is the normal case
    /// for a project not under source control.
    /// </summary>
    private async Task ShowGitChangesInMarginAsync(CodeEditor editor)
    {
        if (ViewModel.Repository is not { } git) return;

        try
        {
            var diff = await git.GetDiffAsync(editor.FilePath, staged: false).ConfigureAwait(true);

            editor.GitChangeMargin.Show(GitChangeMargin.FromDiff(diff));
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            // A file outside the repository simply has nothing to mark.
        }
    }

    /// <summary>Builds the debugging panels and connects them to the session.</summary>
    private void BuildDebugPanels()
    {
        _callStack = new CallStackPanel();

        _callStack.FrameSelected += (_, index) => Guarded.Run(
            async () =>
            {
                // Looking at a caller changes which frame the variables and watch
                // expressions are read from.
                _debug.SelectedFrame = index;

                // The stop this choice belongs to: if the program moves on while the stack is read, the line
                // marked would be one it has left.
                var stop = _debug.CurrentFrame;
                var frames = await _debug.GetCallStackAsync().ConfigureAwait(true);

                if (index >= 0 && index < frames.Count)
                    await ShowFrameAsync(frames[index], () => ReferenceEquals(_debug.CurrentFrame, stop) && _debug.SelectedFrame == index);

                await RefreshDebugValuesAsync();
            },
            ViewModel.WriteOutput, "ide");

        _contents[_factory.CallStack] = _callStack;

        _variables = new VariablesPanel();
        _contents[_factory.Variables] = _variables;

        _watch = new WatchPanel();
        _watch.Changed += (_, _) => Guarded.Run(
            () => RefreshWatchAsync(),
            ViewModel.WriteOutput, "ide");

        // Built like CallStack and Variables just above, but it used to stop
        // here: never added to _contents nor to the dock factory's layout, so
        // nothing ever showed its content and no menu entry could reach it.
        _contents[_factory.Watch] = _watch;

        _breakpoints = new BreakpointsPanel();

        _breakpoints.Toggled += (_, breakpoint) => Guarded.Run(
            () => _debug
            .SetBreakpointEnabledAsync(breakpoint.FilePath, breakpoint.Line, breakpoint.Enabled),
            ViewModel.WriteOutput, "ide");

        _breakpoints.Activated += (_, breakpoint) => Guarded.Run(
            () => OpenAtAsync(breakpoint.FilePath, breakpoint.Line, 1),
            ViewModel.WriteOutput, "ide");

        _breakpoints.ConditionRequested += (_, breakpoint) => Guarded.Run(
            () => EditBreakpointConditionAsync(breakpoint.FilePath, breakpoint.Line),
            ViewModel.WriteOutput, "ide");

        _breakpoints.RemoveRequested += (_, breakpoint) => Guarded.Run(
            () => _debug.ToggleBreakpointAsync(breakpoint.FilePath, breakpoint.Line),
            ViewModel.WriteOutput, "ide");

        _contents[_factory.Breakpoints] = _breakpoints;

        // Guarded: this used to be "async void", so anything thrown while
        // showing the frame — a file that moved, an adapter that answered
        // badly — reached the runtime and took the application down.
        _debug.Paused += (_, frame) => Guarded.Run(
            async () =>
            {
                ShowDebugState();
                await OnDebuggerPausedAsync(frame);
            },
            ViewModel.WriteOutput, "debug");

        _debug.Resumed += (_, _) =>
        {
            OnDebuggerResumed();
            ShowDebugState();

        };

        // Continue, not a step: a console program debugged in its terminal is what the user talks to next, so its
        // tab comes back in front with the keyboard, as Visual Studio brings its console window forward. A step
        // stops again at once, and bringing the terminal forward for it would make the panels flicker.
        _debug.Continuing += (_, _) =>
        {
            if (_debuggedProgram is { } program) ShowProgramTab(program);
        };

        _debug.Exited += (_, code) =>
        {
            // The program is gone: its finished tab must not be brought forward by a later session.
            _debuggedProgram = null;

            OnDebuggerResumed();

            // Which is the whole of what a run without breakpoints has to
            // say: without it a program that started and ended looks the
            // same as one that never started.
            ViewModel.WriteOutput($"[debug] {Localizer.Get(StringKeys.DebugExited, _debugTarget ?? Localizer.Get(StringKeys.DebugTheProgram), code)}");

            _debugTarget = null;
            ShowDebugState();
            _factory.ExitDebugLayout();
        };

        // A program with a window or a web host never stops on its own, so
        // "running" is the last thing that will ever be said about it. Until
        // this was heard the banner stayed on "starting" for a program that
        // had in fact started perfectly well.
        _debug.Started += (_, _) =>
        {
            ShowDebugState();
            _factory.EnterDebugLayout();

            // A console program debugged in its terminal keeps that tab in front: the debug layout would cover
            // the prompt it is waiting at. Not when it is already stopped (the report of its start can come
            // after the first stop), where the Call Stack is what the user needs.
            if (_debuggedProgram is { } program && !_debug.IsPaused) ShowProgramTab(program);
        };

        _debug.BreakpointsChanged += (_, file) => RefreshBreakpointDisplay(file);
        _debug.OutputReceived += (_, text) => ViewModel.WriteOutput(text);

        _debug.Failed += (_, message) =>
        {
            // A failure is the case where nothing visible happens otherwise:
            // the message is worth nothing in a panel behind another one.
            ViewModel.WriteOutput("[debug] " + message);
            ShowTool(_factory.Output);

            _debugTarget = null;
            ShowDebugState();
        };

        _debug.InputRequested += OnInputRequested;
    }

    /// <summary>
    /// Answers a program that is asking for a line to be typed.
    ///
    /// An interpreted program has no console of its own, so INPUT comes here.
    /// The interpreter is waiting inside a statement on a background thread,
    /// so the dialog is shown on the interface thread and waited for: letting
    /// the program carry on with nothing typed would be a wrong answer rather
    /// than a slow one.
    /// </summary>
    private void OnInputRequested(object? sender, InputRequest request)
    {
        // Waiting like this is safe only because the interpreter runs its
        // program under Task.Run, so this never arrives on the interface
        // thread; waiting on that thread for itself would deadlock.
        if (Dispatcher.UIThread.CheckAccess())
        {
            ViewModel.WriteOutput(
                "[debug] " + Localizer.Get(StringKeys.DebugInputOnInterfaceThread));

            request.Response = "";
            return;
        }

        request.Response = Dispatcher.UIThread.InvokeAsync(
            async () => await AskForTextAsync(Localizer.Get(StringKeys.InputTitle), request.Prompt, ""),
            DispatcherPriority.Normal).GetAwaiter().GetResult();
    }

    /// <summary>Shows where execution stopped, and what is in scope there.</summary>
    private async Task OnDebuggerPausedAsync(StackFrame frame)
    {
        // Said once, where the program's own output is: the banner shows it only while stopped here.
        if (_debug.StoppedException is { } exception)
        {
            ViewModel.WriteOutput(Localizer.Get(
                _debug.StoppedOnThrow ? StringKeys.DebugOutputExceptionThrown : StringKeys.DebugOutputException, exception));
        }

        var frames = await _debug.GetCallStackAsync().ConfigureAwait(true);

        // A newer stop arrived while this one's stack was read (F10 then F11 in quick succession): showing this
        // one now would mark the line the program has already left.
        if (!ReferenceEquals(_debug.CurrentFrame, frame)) return;

        // Stopped where there is no source (Break All inside Thread.Sleep, a library call): the first frame of
        // the program's own is shown, as Visual Studio does, with its line and its variables. The innermost
        // showed nothing, neither a line nor a local.
        var shown = frame.FilePath is null ? FirstFrameWithSource(frames) : 0;
        _debug.SelectedFrame = shown;

        await ShowFrameAsync(shown < frames.Count ? frames[shown] : frame, () => ReferenceEquals(_debug.CurrentFrame, frame));

        if (!ReferenceEquals(_debug.CurrentFrame, frame)) return;

        _callStack?.Show(frames, shown);

        await RefreshDebugValuesAsync();

        // Not when the session ended while the stop was being read (Stop pressed meanwhile): the debug layout
        // has been taken down, and the Call Stack would come back over a session that is over.
        if (_debug.IsPaused && _factory.BottomArea is not null)
        {
            // The debug layout first, which counts the panels it opens so the end of the session closes them.
            // It is opened when the program is reported started, but after an attach that report can come after
            // the first stop: the Call Stack opened here was then taken for one the user had opened, and stayed.
            _factory.EnterDebugLayout();
            _factory.ShowTool(_factory.CallStack, _factory.BottomArea);
        }
    }

    /// <summary>The first frame with a source file, or the innermost when none has one.</summary>
    private static int FirstFrameWithSource(IReadOnlyList<StackFrame> frames)
    {
        for (var i = 0; i < frames.Count; i++)
        {
            if (frames[i].FilePath is not null && frames[i].Line > 0) return i;
        }

        return 0;
    }

    /// <summary>Opens the file execution stopped in and marks the line.</summary>
    /// <param name="stillWanted">
    /// Asked again after the file is opened: a newer stop may have been shown meanwhile (F10 then F11 in quick
    /// succession), and marking this frame's line then would point at a line the program has left.
    /// </param>
    private async Task ShowFrameAsync(StackFrame frame, Func<bool>? stillWanted = null)
    {
        if (frame.FilePath is null || frame.Line <= 0) return;

        await OpenAtAsync(frame.FilePath, frame.Line, 1);

        if (stillWanted is not null && !stillWanted()) return;

        if (_margins.TryGetValue(frame.FilePath, out var margin))
            margin.ShowCurrentLine(frame.Line);
    }

    private async Task RefreshDebugValuesAsync()
    {
        if (_variables is not null)
        {
            var locals = await _debug.GetLocalsAsync().ConfigureAwait(true);

            _variables.Show([.. locals.Select(ToNode)]);
        }

        await RefreshWatchAsync();
    }

    /// <summary>
    /// Wraps a variable so its children are fetched only when opened.
    ///
    /// Walking an object graph eagerly would mean fetching the reachable heap
    /// to show one frame.
    /// </summary>
    private VariableNode ToNode(VariableValue value) =>
        new(value, value.Reference, async node =>
        {
            // The node's own handle: asking for reference 0 returned nothing,
            // so no array or object ever opened.
            var children = await _debug.ExpandAsync(node.Reference).ConfigureAwait(true);
            return (IReadOnlyList<VariableNode>)[.. children.Select(ToNode)];
        });

    private async Task RefreshWatchAsync()
    {
        if (_watch is null) return;

        if (!_debug.IsPaused)
        {
            _watch.ClearValues();
            return;
        }

        await _watch.RefreshAsync(expression => _debug.EvaluateAsync(expression));
    }

    /// <summary>Clears everything that only means something while stopped.</summary>
    private void OnDebuggerResumed()
    {
        _callStack?.Clear();
        _variables?.Clear();
        _watch?.ClearValues();

        foreach (var margin in _margins.Values) margin.ShowCurrentLine(0);
    }

    /// <summary>Redraws the breakpoints of a file, in the margin and the list.</summary>
    private void RefreshBreakpointDisplay(string filePath)
    {
        if (_margins.TryGetValue(filePath, out var margin))
        {
            var breakpoints = _debug.BreakpointsIn(filePath);

            margin.Show(
                [.. breakpoints.Select(b => b.Line)],
                [.. breakpoints.Where(b => !b.Enabled).Select(b => b.Line)]);
        }

        _breakpoints?.Show(_debug.AllBreakpoints);
    }

    /// <summary>
    /// The debugging keys, which Visual Basic users already know.
    ///
    /// These live here rather than in the XAML bindings because they act on
    /// the debugging session, which belongs to the window and not to the
    /// view model.
    /// </summary>
    /// <summary>The language of a file, as the status bar names it.</summary>
    private string DescribeLanguage(string filePath) =>
        Path.GetExtension(filePath).ToLowerInvariant() switch
        {
            ".vb" => "Visual Basic",
            ".cs" => "C#",
            ".vbhtml" => "Razor (VB)",
            ".cshtml" or ".razor" => "Razor (C#)",
            ".bas" or ".qb" when Features.LegacyBasic => "QuickBASIC",
            ".html" or ".htm" => "HTML",
            ".css" => "CSS",
            ".js" => "JavaScript",
            ".json" => "JSON",
            ".xml" or ".vbproj" or ".csproj" => "XML",
            ".axaml" or ".xaml" => "XAML",
            _ => "Text"
        };

    /// <summary>
    /// Shows what the debugger is doing, everywhere it is shown.
    ///
    /// A debugging session changes what half the window means — which
    /// buttons do anything, which panels are worth looking at — so the
    /// places that say so are refreshed together rather than each from its
    /// own event: the status label, the banner under the toolbar, and the
    /// greying of the step buttons drifted apart when they were separate.
    /// </summary>
    private void ShowDebugState(string? detail = null)
    {
        DebugStateLabel.Text = _debug switch
        {
            { IsPaused: true } => "Paused",
            { IsRunning: true } => "Running",
            _ => ""
        };

        ShowDebugBanner(detail);

        // The step buttons do nothing unless the program is stopped, and a
        // button that does nothing should look like it.
        _toolbar?.RefreshAvailability();
    }

    /// <summary>
    /// Draws the strip that says a session is in progress.
    ///
    /// Hidden outright when nothing is being debugged: a banner that is
    /// always there stops being read exactly when it starts mattering.
    /// </summary>
    private void ShowDebugBanner(string? detail)
    {
        if (!_debug.IsRunning)
        {
            DebugBanner.IsVisible = false;

            // Emptied as well as hidden: left as it was, the next session
            // opens showing the name of the last one until its own is known.
            DebugBannerText.Text = "";
            DebugBannerDetail.Text = "";

            return;
        }

        DebugBanner.IsVisible = true;

        var exception = _debug.StoppedException;

        DebugBannerText.Text = !_debug.IsPaused ? Localizer.Get(StringKeys.DebugBannerRunning)
            : exception is not null ? Localizer.Get(_debug.StoppedOnThrow ? StringKeys.DebugBannerExceptionThrown : StringKeys.DebugBannerException)
            : Localizer.Get(StringKeys.DebugBannerPaused);

        // Where it stopped, which is the one thing worth reading at a glance;
        // while running there is nothing truer to say than what is running.
        // Stopped on an exception, what was thrown comes first: the place alone does not say why.
        DebugBannerDetail.Text = detail ?? (_debug.CurrentFrame is { } frame
            ? (exception is not null ? exception + " — " : "")
              + $"{frame.Method}"
              + (frame.FilePath is { } file
                  ? $" — {Path.GetFileName(file)}:{frame.Line}"
                  : "")
            : _debugTarget ?? "");
    }

    /// <summary>What is being debugged, for the banner to name.</summary>
    private string? _debugTarget;

    /// <summary>Stops debugging from the banner's own button.</summary>
    private void OnDebugBannerStop(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        Guarded.Run(StopDebuggingAsync, ViewModel.WriteOutput, "debug");

    /// <summary>
    /// Offers the fixes for the problem at the caret.
    ///
    /// The same review step as a rename: a fix that adds an import changes the
    /// file just as surely, and the user should see what it will do.
    /// </summary>
    private Task ShowQuickActionsAsync() => CurrentCodeEditor() is { } editor
        ? editor.ShowSmartTagsAsync() : Task.CompletedTask;

    /// <summary>
    /// Sorts the file's imports and drops the ones nothing uses.
    ///
    /// Shown first like the others: an import that looks unused can be one
    /// this does not see through, so the user gets to look.
    /// </summary>
    /// <summary>
    /// Offers the @Imports that would make the name under the caret resolve.
    ///
    /// The part the author cannot do without going to look: which namespace
    /// declares the type.
    /// </summary>
    private async Task AddImportAsync()
    {
        if (ActingDocument is not { } document) return;
        if (CurrentEditor() is not { } editor) return;

        await ViewModel.SyncActiveDocumentAsync();

        var name = WordAt(editor.Text, editor.CaretOffset);

        if (name.Length == 0)
        {
            ViewModel.WriteOutput("[editor] " + Localizer.Get(StringKeys.EditorNoNameUnderCaret));
            return;
        }

        await ApplyRefactoringWithPreviewAsync(
            await ViewModel.PreviewAddImportAsync(document.FilePath, name));
    }

    /// <summary>
    /// Moves the selected markup into a partial view of its own.
    ///
    /// Only for templates: there is no partial to extract into from a .vb.
    /// </summary>
    private async Task ExtractPartialAsync()
    {
        if (ActingDocument is not { } document) return;
        if (CurrentEditor() is not { } editor) return;

        if (!document.FilePath.EndsWith(".vbhtml", StringComparison.OrdinalIgnoreCase))
        {
            ViewModel.WriteOutput("[editor] " + Localizer.Get(StringKeys.EditorPartialOnlyFromTemplate));
            return;
        }

        if (editor.SelectionLength <= 0)
        {
            ViewModel.WriteOutput("[editor] " + Localizer.Get(StringKeys.EditorSelectMarkupFirst));
            return;
        }

        var start = editor.SelectionStart;
        var length = editor.SelectionLength;
        var text = editor.Text;

        var name = await AskForTextAsync(
            Localizer.Get(StringKeys.RefactorExtractPartialTitle), Localizer.Get(StringKeys.RefactorExtractPartialPrompt), Localizer.Get(StringKeys.RefactorExtractPartialName));

        if (name is not { Length: > 0 }) return;

        await ApplyRefactoringWithPreviewAsync(MainWindowViewModel.PreviewExtractPartial(
            document.FilePath, text, start, length, name));
    }

    private async Task TidyImportsAsync()
    {
        if (ActingDocument is not { } document) return;

        await ViewModel.SyncActiveDocumentAsync();

        await ApplyRefactoringWithPreviewAsync(
            await ViewModel.PreviewTidyImportsAsync(document.FilePath));
    }

    /// <summary>
    /// Names the selected expression as a constant.
    ///
    /// The same shape as extracting a variable, and the same preview: the
    /// difference is one word of the declaration and that an expression not
    /// known at compile time is refused.
    /// </summary>
    private async Task ExtractConstantAsync()
    {
        if (CurrentEditor() is not { } editor) return;
        if (ActingDocument is not { } document) return;

        if (editor.SelectionLength <= 0)
        {
            ViewModel.WriteOutput($"[editor] {Localizer.Get(StringKeys.EditorSelectExpressionFirst)}");
            return;
        }

        var start = editor.SelectionStart;
        var length = editor.SelectionLength;

        await ViewModel.SyncActiveDocumentAsync();

        var name = await AskForTextAsync(Localizer.Get(StringKeys.RefactorExtractConstantTitle), Localizer.Get(StringKeys.RefactorExtractConstantPrompt), Localizer.Get(StringKeys.RefactorExtractConstantName));

        if (name is not { Length: > 0 }) return;

        var preview = await ViewModel.PreviewExtractConstantAsync(
            document.FilePath, start, length, name);

        await ApplyRefactoringWithPreviewAsync(preview);
    }

    /// <summary>
    /// Puts a variable's value back where it was used.
    ///
    /// From the caret rather than a selection: the variable is wherever the
    /// caret is, which is how the same command works elsewhere.
    /// </summary>
    private async Task InlineVariableAsync()
    {
        if (CurrentEditor() is not { } editor) return;
        if (ActingDocument is not { } document) return;

        var position = editor.CaretOffset;

        await ViewModel.SyncActiveDocumentAsync();

        var preview = await ViewModel.PreviewInlineVariableAsync(document.FilePath, position);

        await ApplyRefactoringWithPreviewAsync(preview);
    }

    /// <summary>
    /// Turns the If the caret is in into a Select Case, or back.
    ///
    /// Which way round follows what the caret is in, so it is one command
    /// rather than two the user has to choose between.
    /// </summary>
    private async Task ConvertConditionalAsync()
    {
        if (CurrentEditor() is not { } editor) return;
        if (ActingDocument is not { } document) return;

        var position = editor.CaretOffset;

        await ViewModel.SyncActiveDocumentAsync();

        var preview = await ViewModel.PreviewConvertConditionalAsync(
            document.FilePath, position);

        await ApplyRefactoringWithPreviewAsync(preview);
    }

    /// <summary>Writes a constructor taking the fields of the type the caret is in.</summary>
    private async Task GenerateConstructorAsync()
    {
        if (CurrentEditor() is not { } editor) return;
        if (ActingDocument is not { } document) return;

        var position = editor.CaretOffset;

        await ViewModel.SyncActiveDocumentAsync();

        await ApplyRefactoringWithPreviewAsync(
            await ViewModel.PreviewGenerateConstructorAsync(document.FilePath, position));
    }

    /// <summary>Writes a property in front of the field the caret is on.</summary>
    private async Task GeneratePropertyAsync()
    {
        if (CurrentEditor() is not { } editor) return;
        if (ActingDocument is not { } document) return;

        var position = editor.CaretOffset;

        await ViewModel.SyncActiveDocumentAsync();

        await ApplyRefactoringWithPreviewAsync(
            await ViewModel.PreviewGeneratePropertyAsync(document.FilePath, position));
    }

    /// <summary>
    /// Moves the type the caret is in into a file named after it.
    ///
    /// Two files change, and the preview shows both before either is written.
    /// </summary>
    private async Task MoveTypeToFileAsync()
    {
        if (CurrentEditor() is not { } editor) return;
        if (ActingDocument is not { } document) return;

        var position = editor.CaretOffset;

        await ViewModel.SyncActiveDocumentAsync();

        await ApplyRefactoringWithPreviewAsync(
            await ViewModel.PreviewMoveTypeToFileAsync(document.FilePath, position));
    }

    /// <summary>
    /// Changes a method's parameters, and every call to it.
    ///
    /// The parameters are moved and dropped in a list rather than retyped:
    /// typing a signature again invites a typo the preview would then apply
    /// faithfully.
    /// </summary>
    private async Task ChangeSignatureAsync()
    {
        if (CurrentEditor() is not { } editor) return;
        if (ActingDocument is not { } document) return;

        var position = editor.CaretOffset;

        await ViewModel.SyncActiveDocumentAsync();

        var parameters = await ViewModel.GetParametersAsync(document.FilePath, position);

        if (parameters.Count == 0)
        {
            ViewModel.WriteOutput(
                "[editor] " + Localizer.Get(StringKeys.EditorNeedsSubOrFunction));
            return;
        }

        var dialog = new ChangeSignatureDialog(parameters);

        await dialog.ShowDialog(this);

        if (dialog.Result is not { } change) return;

        await ApplyRefactoringWithPreviewAsync(
            await ViewModel.PreviewChangeSignatureAsync(document.FilePath, position, change));
    }

    /// <summary>
    /// Shows the Visual Basic a template turns into.
    ///
    /// Razor's own tooling exposes this, and for the same reason: when a
    /// position maps wrongly, or an error lands on a line nobody wrote, the
    /// generated code is the only place the answer is. Without it a mapping
    /// bug is a mystery.
    /// </summary>
    private async Task ShowGeneratedCodeAsync()
    {
        if (ActingDocument is not { } document) return;

        if (!document.FilePath.EndsWith(".vbhtml", StringComparison.OrdinalIgnoreCase))
        {
            ViewModel.WriteOutput(
                $"[editor] {Localizer.Get(StringKeys.EditorOnlyVbHtmlGenerated)}");
            return;
        }

        await ViewModel.SyncActiveDocumentAsync();

        var parsed = Basalt.Razor.Vb.VbHtmlParser.Parse(document.Text);

        var generated = Basalt.Razor.Vb.VbHtmlCodeWriter.WriteWithMap(
            parsed,
            Path.GetFileNameWithoutExtension(document.FilePath),
            "Views",
            document.FilePath);

        // Written beside the template rather than into a scratch folder, so
        // it opens in the editor like any other file and can be read with the
        // template next to it.
        var path = document.FilePath + ".generated.vb";

        try
        {
            await File.WriteAllTextAsync(path, generated.Code);

            await ViewModel.OpenFileAsync(path);

            ViewModel.WriteOutput(
                $"[editor] {Localizer.Get(StringKeys.EditorMappedRegions, generated.Map.Mappings.Count, generated.Map.Mappings.Count == 1 ? "" : "s")}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ViewModel.WriteOutput($"[editor] {ex.Message}");
        }
    }

    /// <summary>
    /// Shows a refactoring, applies it if accepted, and reloads what changed.
    ///
    /// The tail every refactoring shares, so a new one is the preview and
    /// nothing else.
    /// </summary>
    /// <summary>
    /// Shows a preview, writes it if the user accepts, and puts the result on
    /// screen.
    ///
    /// Every refactoring ends here. Written once because the last step is the
    /// one easy to forget, and forgetting it means the file changes while the
    /// editor goes on showing the old text.
    /// </summary>
    private async Task ApplyRefactoringWithPreviewAsync(
        Basalt.Workspace.Refactoring.RefactoringPreview preview)
    {
        if (!preview.CanApply)
        {
            ViewModel.WriteOutput($"[editor] {preview.Problem}");
            return;
        }

        if (_smartTagRefactoringCurrent is { } current)
        {
            await ApplySmartTagPreviewAsync(preview, current);
            return;
        }

        var dialog = new RefactoringPreviewDialog(preview);

        await dialog.ShowDialog(this);

        if (!dialog.Accepted) return;

        if (!await MainWindowViewModel.ApplyRefactoringAsync(preview))
        {
            ViewModel.WriteOutput($"[editor] {Localizer.Get(StringKeys.EditorChangeNotWritten)}");
            return;
        }

        await ReloadOpenDocumentsAsync(preview.Changes.Select(c => c.FilePath));
    }

    /// <summary>
    /// Lifts the selected statements into a method of their own.
    ///
    /// The signature comes from what the statements read and write, so the
    /// preview is also where the user checks that it came out as intended.
    /// </summary>
    private async Task ExtractMethodAsync()
    {
        if (CurrentEditor() is not { } editor) return;
        if (ActingDocument is not { } document) return;

        if (editor.SelectionLength <= 0)
        {
            ViewModel.WriteOutput($"[editor] {Localizer.Get(StringKeys.EditorSelectStatementsFirst)}");
            return;
        }

        var start = editor.SelectionStart;
        var length = editor.SelectionLength;

        await ViewModel.SyncActiveDocumentAsync();

        var name = await AskForTextAsync(Localizer.Get(StringKeys.RefactorExtractMethodTitle), Localizer.Get(StringKeys.RefactorExtractMethodPrompt), Localizer.Get(StringKeys.RefactorExtractMethodName));

        if (name is not { Length: > 0 }) return;

        var preview = await PreviewOffUiThreadAsync(
            () => ViewModel.PreviewExtractMethodAsync(document.FilePath, start, length, name));

        await ApplyRefactoringWithPreviewAsync(preview);
    }

    /// <summary>
    /// Gives the selected expression a name.
    ///
    /// Shown before it is applied like the other refactorings, though this one
    /// touches a single file: the preview is where the user sees that the
    /// selection was read as the expression they meant.
    /// </summary>
    private async Task ExtractVariableAsync()
    {
        if (CurrentEditor() is not { } editor) return;
        if (ActingDocument is not { } document) return;

        if (editor.SelectionLength <= 0)
        {
            ViewModel.WriteOutput($"[editor] {Localizer.Get(StringKeys.EditorSelectExpressionFirst)}");
            return;
        }

        var start = editor.SelectionStart;
        var length = editor.SelectionLength;

        await ViewModel.SyncActiveDocumentAsync();

        var name = await AskForTextAsync(Localizer.Get(StringKeys.RefactorExtractVariableTitle), Localizer.Get(StringKeys.RefactorExtractVariablePrompt), Localizer.Get(StringKeys.RefactorExtractVariableName));

        if (name is not { Length: > 0 }) return;

        var preview = await PreviewOffUiThreadAsync(
            () => ViewModel.PreviewExtractVariableAsync(document.FilePath, start, length, name));

        await ApplyRefactoringWithPreviewAsync(preview);
    }

    /// <summary>
    /// Renames the symbol under the caret, everywhere it is used.
    ///
    /// The change is shown before it is made: a rename can touch a dozen
    /// files, and undoing it afterwards means undoing each one.
    /// </summary>
    private async Task RenameSymbolAsync()
    {
        if (CurrentEditor() is not { } editor) return;
        if (ActingDocument is not { } document) return;

        var currentName = WordAt(editor.Text, editor.CaretOffset);

        if (currentName.Length == 0)
        {
            ViewModel.WriteOutput("[rename] " + Localizer.Get(StringKeys.RenameCaretOnNameFirst));
            return;
        }

        var newName = await AskForTextAsync(Localizer.Get(StringKeys.RefactorRenameTitle), Localizer.Get(StringKeys.RefactorRenamePrompt, currentName), currentName);

        if (newName is not { Length: > 0 } || newName == currentName) return;

        // The workspace has the file as it was last saved; the editor may be
        // ahead of it, and renaming from a stale copy would move the wrong
        // text.
        await ViewModel.SyncActiveDocumentAsync();

        var renameOffset = editor.CaretOffset;
        var preview = await PreviewOffUiThreadAsync(
            () => ViewModel.PreviewRenameAsync(document.FilePath, renameOffset, newName));

        if (_smartTagRefactoringCurrent is { } current)
        {
            await ApplySmartTagPreviewAsync(preview, current);
            return;
        }

        var dialog = new RefactoringPreviewDialog(preview);

        await dialog.ShowDialog(this);

        if (!dialog.Accepted) return;

        if (!await MainWindowViewModel.ApplyRefactoringAsync(preview))
        {
            ViewModel.WriteOutput("[rename] " + Localizer.Get(StringKeys.RenameNotWritten));
            return;
        }

        await ReloadOpenDocumentsAsync(preview.Changes.Select(c => c.FilePath));
    }

    /// <summary>
    /// Reads changed files back into the editors showing them.
    ///
    /// Without this the user sees the old text and saving would undo the
    /// refactoring.
    /// </summary>
    private async Task ReloadOpenDocumentsAsync(IEnumerable<string> paths)
    {
        foreach (var path in paths)
        {
            var open = ViewModel.OpenDocuments.FirstOrDefault(
                d => string.Equals(d.FilePath, path, StringComparison.Ordinal));

            if (open is null) continue;

            try
            {
                open.Text = await File.ReadAllTextAsync(path);
                open.MarkSaved();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ViewModel.WriteOutput($"[rename] {ex.Message}");
            }
        }
    }

    /// <summary>Asks for a line of text, returning null if the user gave up.</summary>
    private async Task<string?> AskForTextAsync(string title, string prompt, string initial)
    {
        var box = new TextBox { Text = initial };

        var answered = false;

        var ok = new Button { Content = Localizer.Get(StringKeys.ButtonOk), IsDefault = true };
        var cancel = new Button { Content = Localizer.Get(StringKeys.ButtonCancel), IsCancel = true };

        var dialog = new Window
        {
            Title = title,
            Width = 340,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false
        };

        ok.Click += (_, _) => { answered = true; dialog.Close(); };
        cancel.Click += (_, _) => dialog.Close();

        // Windows order: the primary action (OK) leads, Cancel follows.
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(16),
            Spacing = 12,
            Children =
            {
                new TextBlock { Text = prompt, FontSize = 12 },
                box,
                DialogButtons.Row(ok, cancel)
            }
        };

        // Focused, not only selected: the answer is typed straight away (F2,
        // then the new name), and without the focus the keys reached nothing.
        // Selected on every focus, not once: opened from the command palette,
        // the box lost the focus for a moment while the palette closed, a text
        // box drops its selection when it loses the focus, and "2" typed into
        // "3" made "23".
        box.GotFocus += (_, _) => box.SelectAll();
        dialog.Opened += (_, _) => box.Focus();

        await dialog.ShowDialog(this);

        return answered ? (box.Text ?? "").Trim() : null;
    }

    /// <summary>Opens the branch list.</summary>
    private void OnStatusBranch(object? sender, RoutedEventArgs e) =>
        ShowTool(_factory.GitBranches);

    /// <summary>Opens the problems panel.</summary>
    private void OnStatusErrors(object? sender, RoutedEventArgs e) =>
        ShowTool(_factory.Problems);

    /// <summary>Asks for a line and goes there.</summary>
    private async void OnStatusGoToLine(object? sender, RoutedEventArgs e)
    {
        if (CurrentEditor() is not { } editor) return;

        var line = await AskForNumberAsync(
            Localizer.Get(StringKeys.GoToLineTitle), Localizer.Get(StringKeys.GoToLinePrompt), editor.TextArea.Caret.Line);

        if (line is { } wanted) GoToLine(Math.Clamp(wanted, 1, editor.Document.LineCount));
    }

    /// <summary>
    /// Switches between tabs and spaces, and their width.
    ///
    /// The setting is the one the editor already has, so this is a shortcut to
    /// the settings rather than a second place the answer is kept.
    /// </summary>
    private async void OnStatusIndentation(object? sender, RoutedEventArgs e)
    {
        if (CurrentEditor() is null) return;

        var settings = _settingsStore.Load();

        var chosen = await AskForChoiceAsync(Localizer.Get(StringKeys.IndentTitle), Localizer.Get(StringKeys.IndentUse),
        [
            IndentLabel(true, 2), IndentLabel(true, 4), IndentLabel(true, 8), IndentLabel(false, 4), IndentLabel(false, 8)
        ]);

        if (chosen is not { Length: > 0 }) return;

        var parts = chosen.Split(':', StringSplitOptions.TrimEntries);

        settings.Editor.ConvertTabsToSpaces = parts[0] == Localizer.Get(StringKeys.IndentSpaces);
        settings.Editor.IndentationSize = int.TryParse(parts[1], out var width) ? width : 4;

        _settingsStore.Save(settings);
        ApplySettings(settings);
        ShowCaretPosition();
    }

    /// <summary>
    /// The indentation choice as the palette and the status bar show it, for
    /// example "Spaces: 4". The word comes from the resources, and the palette
    /// reads the same word back, so a translated interface stays consistent.
    /// </summary>
    private static string IndentLabel(bool spaces, int width) =>
        Localizer.Get(StringKeys.IndentLabel,
            Localizer.Get(spaces ? StringKeys.IndentSpaces : StringKeys.IndentTabs), width);

    /// <summary>Converts the document's line endings.</summary>
    private async void OnStatusLineEnding(object? sender, RoutedEventArgs e)
    {
        if (CurrentEditor() is not { } editor) return;

        var chosen = await AskForChoiceAsync(
            Localizer.Get(StringKeys.LineEndingTitle), Localizer.Get(StringKeys.LineEndingPrompt), ["LF", "CRLF"]);

        if (chosen is not { Length: > 0 }) return;

        var ending = chosen == "CRLF" ? "\r\n" : "\n";

        // Normalised first, so a file with both does not end up with three
        // kinds of line ending.
        var text = editor.Text.Replace("\r\n", "\n");

        if (ending == "\r\n") text = text.Replace("\n", "\r\n");

        var caret = editor.CaretOffset;

        editor.Document.Replace(0, editor.Document.TextLength, text);
        editor.CaretOffset = Math.Clamp(caret, 0, editor.Document.TextLength);

        ShowCaretPosition();
    }

    /// <summary>Asks for a number, returning null if the user gave up.</summary>
    private async Task<int?> AskForNumberAsync(string title, string prompt, int initial)
    {
        var box = new TextBox { Text = initial.ToString() };

        var answered = false;

        var ok = new Button { Content = Localizer.Get(StringKeys.DialogGo), IsDefault = true };
        var cancel = new Button { Content = Localizer.Get(StringKeys.ButtonCancel), IsCancel = true };

        var dialog = new Window
        {
            Title = title,
            Width = 280,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false
        };

        ok.Click += (_, _) => { answered = true; dialog.Close(); };
        cancel.Click += (_, _) => dialog.Close();

        // Windows order: the primary action (Go) leads, Cancel follows.
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(16),
            Spacing = 12,
            Children =
            {
                new TextBlock { Text = prompt, FontSize = 12 },
                box,
                DialogButtons.Row(ok, cancel)
            }
        };

        // Focused, not only selected: the answer is typed straight away (F2,
        // then the new name), and without the focus the keys reached nothing.
        // Selected on every focus, not once: opened from the command palette,
        // the box lost the focus for a moment while the palette closed, a text
        // box drops its selection when it loses the focus, and "2" typed into
        // "3" made "23".
        box.GotFocus += (_, _) => box.SelectAll();
        dialog.Opened += (_, _) => box.Focus();

        await dialog.ShowDialog(this);

        return answered && int.TryParse(box.Text, out var value) ? value : null;
    }

    /// <summary>Asks the user to pick one of a few options.</summary>
    private async Task<string?> AskForChoiceAsync(
        string title, string prompt, IReadOnlyList<string> options)
    {
        var list = new ListBox { ItemsSource = options, SelectedIndex = 0, Height = 140 };

        var answered = false;

        var ok = new Button { Content = Localizer.Get(StringKeys.ButtonOk), IsDefault = true };
        var cancel = new Button { Content = Localizer.Get(StringKeys.ButtonCancel), IsCancel = true };

        var dialog = new Window
        {
            Title = title,
            Width = 260,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false
        };

        ok.Click += (_, _) => { answered = true; dialog.Close(); };
        cancel.Click += (_, _) => dialog.Close();

        list.DoubleTapped += (_, _) => { answered = true; dialog.Close(); };

        // Windows order: the primary action (OK) leads, Cancel follows.
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(16),
            Spacing = 12,
            Children =
            {
                new TextBlock { Text = prompt, FontSize = 12 },
                list,
                DialogButtons.Row(ok, cancel)
            }
        };

        await dialog.ShowDialog(this);

        return answered ? list.SelectedItem as string : null;
    }

    /// <summary>
    /// Runs whatever the pressed keys are bound to.
    ///
    /// Every shortcut goes through the registry rather than being matched
    /// here: keys written into this method would keep firing after the user
    /// reassigned them, which is the whole point of making them configurable.
    /// </summary>
    private async void OnKeyboardShortcut(object? sender, KeyEventArgs e)
    {
        // Esc closes an open find bar before any command bound to Esc runs.
        if (EditorFindBar.ClaimsEscape(e))
        {
            // Esc closes the find bar, and it also abandons a chord waiting in the editor.
            CancelChord();
            return;
        }

        try
        {
            e.Handled = await TryRunShortcutAsync(e);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            // An event handler cannot be awaited, so a failure is reported
            // rather than left to bring the application down.
            ViewModel.WriteOutput($"[command] {ex.Message}");
        }
    }

    /// <summary>
    /// Starts debugging, building first.
    ///
    /// While already stopped this continues instead, which is what F5 does in
    /// Visual Basic and what the key is muscle memory for.
    /// </summary>
    private async Task StartOrContinueDebuggingAsync()
    {
        if (_debug.IsPaused)
        {
            await _debug.ContinueAsync();
            return;
        }

        if (_debug.IsRunning) return;

        // A test run holds the build and its output: starting the program over it would build under the tests.
        if (_testRunInProgress)
        {
            ViewModel.WriteOutput($"[debug] {Localizer.Get(StringKeys.DebugTestRunInProgress)}");
            return;
        }

        // Pressing Start used to build in silence and, when anything went
        // wrong, write one line into a panel that was not on top: from the
        // outside nothing happened at all. Everything a session says goes to
        // Output, so Output is brought to the front before anything is said.
        ShowTool(_factory.Output);

        // A QuickBASIC program is debugged by interpreting its source, so
        // there is nothing to build first: the file itself is what runs.
        if (Features.LegacyBasic
            && ViewModel.ActiveDocument is { FilePath: var path }
            && Path.GetExtension(path).Equals(".bas", StringComparison.OrdinalIgnoreCase))
        {
            // Saved first: the interpreter reads the file from disk, and
            // debugging text the user has since changed would step through a
            // different program than the one on screen.
            await ViewModel.ActiveDocument.SaveAsync();

            _debugTarget = Path.GetFileName(path);
            ViewModel.WriteOutput($"[debug] {Localizer.Get(StringKeys.DebugStarting, _debugTarget)}");
            ShowStartingBanner();

            await _debug.StartAsync(path, Path.GetDirectoryName(path));
            ShowDebugState();
            return;
        }

        // Before anything builds: with the program already running from an
        // earlier F5 (no debug adapter installed) a build would only fail on
        // the locked output, or clear the Problems list for nothing.
        if (ViewModel.ReportIfAlreadyRunning())
        {
            ViewModel.WriteOutput($"[debug] {ViewModel.StatusMessage}");
            return;
        }

        // Said before the build, not after: a build takes seconds, and until
        // it ends this is the only sign that the key was even received.
        ViewModel.WriteOutput($"[debug] {Localizer.Get(StringKeys.DebugBuilding)}");
        ShowStartingBanner();

        var startupProject = ViewModel.StartupProject;
        var configuration = ViewModel.Configuration;

        // BuildForDebuggingAsync already checks the launch target is still
        // the one asked for before returning an assembly; a second check
        // here would be the same race checked twice.
        var assembly = await ViewModel.BuildForDebuggingAsync();

        if (assembly is null)
        {
            // Saying "no assembly" when the build failed names the symptom and
            // hides the cause. The errors are already in the Problems panel,
            // so the message points there and brings it to the front.
            _debugTarget = null;
            ShowDebugState();
            ReportWhyThereIsNothingToDebug();
            return;
        }

        _debugTarget = Path.GetFileName(assembly);
        if (await ViewModel.RunWithoutDebuggerIfUnavailableAsync(startupProject!, configuration))
        {
            _debugTarget = null;
            ShowDebugState();
            return;
        }
        ViewModel.WriteOutput($"[debug] {Localizer.Get(StringKeys.DebugStarting, _debugTarget)}");
        ShowStartingBanner();

        // A console program runs in a Terminal tab, so what it reads can be typed; anything else is launched
        // by the debugger as before.
        var launch = await ReadLaunchOptionsAsync(startupProject!);

        if (!await TryDebugInTerminalAsync(startupProject!, assembly, launch))
            await _debug.StartAsync(assembly, launch);

        // StartAsync reports a failure through Failed rather than throwing,
        // so the banner is settled from what actually came up, not from
        // having asked: a missing debugger leaves nothing running.
        ShowDebugState();
    }

    /// <summary>
    /// Shows the banner before anything is running.
    ///
    /// Building and launching take long enough to look like nothing
    /// happening, and the banner is the only part of the window that can say
    /// otherwise while there is still no session to read state from.
    /// </summary>
    private void ShowStartingBanner()
    {
        DebugBanner.IsVisible = true;
        DebugBannerText.Text = Localizer.Get(StringKeys.DebugBannerStarting);
        DebugBannerDetail.Text = _debugTarget ?? "";
    }

    /// <summary>
    /// Explains why a debugging session could not start.
    ///
    /// Three different reasons look the same from here — no project, a build
    /// that failed, a build that succeeded and produced nothing — and only
    /// one of them is about an assembly.
    /// </summary>
    private void ReportWhyThereIsNothingToDebug()
    {
        if (ViewModel.StartupProject is null)
        {
            ViewModel.WriteOutput($"[debug] {Localizer.Get(StringKeys.DebugNoProject)}");
            return;
        }

        var errors = ViewModel.Diagnostics
            .Where(d => d.Severity == Basalt.Core.Model.DiagnosticSeverity.Error)
            .ToList();

        if (errors.Count > 0)
        {
            ViewModel.WriteOutput($"[debug] {Localizer.Get(StringKeys.DebugBuildFailed, errors.Count)}");

            // The first one by name: it is usually the one to fix.
            ViewModel.WriteOutput($"[debug] {errors[0].Message}");

            if (_factory.BottomArea is not null)
                _factory.ShowTool(_factory.Problems, _factory.BottomArea);

            return;
        }

        ViewModel.WriteOutput(
            $"[debug] {Localizer.Get(StringKeys.DebugNoAssembly, Path.GetFileName(ViewModel.StartupProject))}");
    }

    /// <summary>
    /// Fills the toolbar.
    ///
    /// Grouped as the work is: opening and saving, then editing, then building
    /// and running, then debugging.
    /// </summary>
    private void BuildToolbar()
    {
        var toolbar = new IdeToolbar();

        // Every button carries the registry command it stands for, which is
        // also how a configuration names it: a stored list of ids survives
        // the buttons being reordered or retitled.
        var available = new List<ToolbarAction>
        {
            new ToolbarAction(IconKind.New, Localizer.Get(StringKeys.MenuFileNewSolution),
                () => _ = ShowNewSolutionDialogAsync()) { CommandId = IdeCommands.FileNewSolution },
            new ToolbarAction(IconKind.Open, Localizer.Get(StringKeys.MenuFileOpenSolution),
                () => _ = ShowOpenSolutionDialogAsync())
                { CommandId = IdeCommands.FileOpenSolution },
            new ToolbarAction(IconKind.Save, Localizer.Get(StringKeys.MenuFileSave), () => { })
                { Command = ViewModel.SaveCommand, CommandId = IdeCommands.FileSave },

            new ToolbarAction(IconKind.Undo, Localizer.Get(StringKeys.MenuEditUndo), () => { })
                { Command = ViewModel.UndoCommand, StartsGroup = true, CommandId = IdeCommands.EditUndo },
            new ToolbarAction(IconKind.Redo, Localizer.Get(StringKeys.MenuEditRedo), () => { })
                { Command = ViewModel.RedoCommand, CommandId = IdeCommands.EditRedo },
            new ToolbarAction(IconKind.Find, Localizer.Get(StringKeys.MenuEditFind), () => ShowFind(replace: false))
                { CommandId = IdeCommands.EditFind },
            new ToolbarAction(IconKind.Back, Localizer.Get(StringKeys.MenuNavigateBack),
                () => _ = NavigateAsync(ViewModel.History.GoBack()))
                { StartsGroup = true, CommandId = IdeCommands.NavigateBack },
            new ToolbarAction(IconKind.Forward, Localizer.Get(StringKeys.MenuNavigateForward),
                () => _ = NavigateAsync(ViewModel.History.GoForward()))
                { CommandId = IdeCommands.NavigateForward },

            new ToolbarAction(IconKind.Build, Localizer.Get(StringKeys.MenuBuildBuildSolution),
                () => { })
                { Command = ViewModel.BuildCommand, StartsGroup = true,
                  CommandId = IdeCommands.BuildSolution },
            new ToolbarAction(IconKind.Run, Localizer.Get(StringKeys.MenuRunWithoutDebugging),
                () => { })
                { Command = ViewModel.RunCommand, CommandId = IdeCommands.DebugStartWithout },
            // Stops whichever is going. Bound to StopRunCommand alone it did
            // nothing at all during a debug session, while looking like the
            // way out of one.
            new ToolbarAction(IconKind.Stop, Localizer.Get(StringKeys.MenuRunStop),
                () => _ = StopEverythingAsync())
                { CommandId = IdeCommands.DebugStop,
                  IsAvailable = () => _debug.IsRunning || ViewModel.IsRunning || _testRunInProgress },

            // The stepping buttons only mean anything while the program is
            // stopped. They were always lit, so pressing one during a run did
            // nothing and looked broken; now the toolbar says when they work,
            // which is also how the user notices a session is paused.
            new ToolbarAction(IconKind.Debug, Localizer.Get(StringKeys.MenuDebugStart),
                () => _ = StartOrContinueDebuggingAsync())
                { StartsGroup = true, CommandId = IdeCommands.DebugStart },

            // Continue and Break are the pair the run is steered with, and
            // only one of them is ever the one to press: each is lit exactly
            // when the program is in the state it acts on.
            new ToolbarAction(IconKind.Continue, Localizer.Get(StringKeys.MenuDebugContinue),
                () => _ = _debug.ContinueAsync())
                { CommandId = IdeCommands.DebugContinue, IsAvailable = () => _debug.IsPaused },
            new ToolbarAction(IconKind.Pause, Localizer.Get(StringKeys.MenuDebugPause),
                () => _ = _debug.PauseAsync())
                { CommandId = IdeCommands.DebugPause, IsAvailable = () => _debug.CanPause },
            new ToolbarAction(IconKind.StepOver, Localizer.Get(StringKeys.MenuDebugStepOver),
                () => _ = _debug.StepOverAsync())
                { CommandId = IdeCommands.DebugStepOver, IsAvailable = () => _debug.IsPaused },
            new ToolbarAction(IconKind.StepInto, Localizer.Get(StringKeys.MenuDebugStepInto),
                () => _ = _debug.StepIntoAsync())
                { CommandId = IdeCommands.DebugStepInto, IsAvailable = () => _debug.IsPaused },
            new ToolbarAction(IconKind.StepOut, Localizer.Get(StringKeys.MenuDebugStepOut),
                () => _ = _debug.StepOutAsync())
                { CommandId = IdeCommands.DebugStepOut, IsAvailable = () => _debug.IsPaused },

            new ToolbarAction(IconKind.Tests, Localizer.Get(StringKeys.MenuTestRunAll),
                () => _ = RunTestsAsync(TestExplorerPanel.RunScope.All))
                { StartsGroup = true, CommandId = IdeCommands.TestRunAll },
            new ToolbarAction(IconKind.Commit, Localizer.Get(StringKeys.MenuGitCommit),
                () => ShowTool(_factory.GitChanges))
                { CommandId = IdeCommands.GitCommit },

            new ToolbarAction(IconKind.Terminal, Localizer.Get(StringKeys.MenuViewNewTerminal),
                OpenNewTerminal)
                { StartsGroup = true, CommandId = IdeCommands.ViewTerminal },
            new ToolbarAction(IconKind.Settings, Localizer.Get(StringKeys.MenuToolsSettings),
                () => _ = ShowSettingsAsync()) { CommandId = IdeCommands.ToolsSettings }
        };

        _toolbarButtons = available;

        toolbar.Show(ChosenToolbarButtons(available));

        // Not buttons: these are chosen from a list, and they belong on the
        // toolbar because they change what Build and Run actually do.
        if (!_settingsStore.Load().Toolbar.ShowChoosers)
        {
            ToolbarHost.Child = toolbar;
            _toolbar = toolbar;
            return;
        }

        // The chooser used to store the answer and nothing else: picking
        // Release still built Debug, and then looked for the result in the
        // Debug folder — right by accident.
        ViewModel.Configuration = _settingsStore.Load().Build.Configuration;

        toolbar.Add(new ToolbarChooser(
            Localizer.Get(StringKeys.ToolbarBuildConfiguration),
            ["Debug", "Release"],
            _settingsStore.Load().Build.Configuration,
            chosen => Apply(() =>
            {
                var settings = _settingsStore.Load();
                settings.Build.Configuration = chosen;
                _settingsStore.Save(settings);

                ViewModel.Configuration = chosen;
            }))
        { StartsGroup = true, Width = 100 });

        AddStartupProjectChooser(toolbar);

        ToolbarHost.Child = toolbar;

        _toolbar = toolbar;
    }

    /// <summary>
    /// Every button the toolbar could show, in the order it comes with.
    ///
    /// Kept so that the settings window can offer them and the toolbar can be
    /// rebuilt without going through the window's construction again.
    /// </summary>
    private List<ToolbarAction> _toolbarButtons = [];

    /// <summary>
    /// The buttons to show, following what was configured.
    ///
    /// An empty configuration means the ones it comes with, so a user who has
    /// never chosen still gets buttons added in a later version. An id that
    /// no longer exists is passed over rather than leaving a gap.
    /// </summary>
    private IReadOnlyList<ToolbarAction> ChosenToolbarButtons(
        IReadOnlyList<ToolbarAction> available)
    {
        var chosen = _settingsStore.Load().Toolbar.Buttons;

        if (chosen.Count == 0) return available;

        var byId = available
            .Where(a => a.CommandId is not null)
            .ToDictionary(a => a.CommandId!, StringComparer.Ordinal);

        var wanted = chosen
            .Where(byId.ContainsKey)
            .Select(id => byId[id])
            .ToList();

        // A separator wherever the group changes, rather than the ones the
        // default order carries: those would fall in the wrong places once
        // the buttons have been reordered.
        var withGroups = new List<ToolbarAction>();

        string? lastGroup = null;

        foreach (var action in wanted)
        {
            var group = SettingsWindow.ToolbarGroupOf(action.CommandId!);

            withGroups.Add(action with
            {
                StartsGroup = group is not null && lastGroup is not null && group != lastGroup
            });

            if (group is not null) lastGroup = group;
        }

        return withGroups;
    }

    /// <summary>
    /// Builds the toolbar again after its configuration changed.
    ///
    /// The whole toolbar rather than the buttons alone: the choosers sit
    /// among them and their place depends on what is shown.
    /// </summary>
    internal void RefreshToolbar() => BuildToolbar();

    /// <summary>Every button the toolbar can show, for the settings window.</summary>
    internal IReadOnlyList<(string Id, string Title)> AvailableToolbarButtons() =>
    [
        .. _toolbarButtons
            .Where(a => a.CommandId is not null)
            .Select(a => (a.CommandId!, a.Tooltip))
    ];

    /// <summary>Puts back the startup project the user last chose.</summary>
    private void RestoreStartupProject()
    {
        var saved = _settingsStore.Load().Build.StartupProject;

        if (saved is { Length: > 0 }) ViewModel.SetStartupProject(saved);
    }

    /// <summary>
    /// Offers the projects that can be run.
    ///
    /// Only when there is a choice to make: a solution with one runnable
    /// project would get a list of one, which is clutter rather than a
    /// setting.
    /// </summary>
    private void AddStartupProjectChooser(IdeToolbar toolbar)
    {
        var projects = ViewModel.RunnableProjects;

        if (projects.Count < 2) return;

        var names = projects
            .Select(Path.GetFileNameWithoutExtension)
            .Select(name => name ?? "")
            .ToList();

        var selected = ViewModel.StartupProject is { } current
            ? Path.GetFileNameWithoutExtension(current) ?? names[0]
            : names[0];

        toolbar.Add(new ToolbarChooser(
            Localizer.Get(StringKeys.ToolbarStartupProject),
            names,
            selected,
            chosen =>
            {
                var picked = projects.FirstOrDefault(
                    p => Path.GetFileNameWithoutExtension(p) == chosen);

                if (picked is null) return;

                ViewModel.SetStartupProject(picked);

                var settings = _settingsStore.Load();
                settings.Build.StartupProject = picked;
                _settingsStore.Save(settings);
            })
        { Width = 150 });
    }

    /// <summary>The toolbar, so its buttons can be greyed as the state changes.</summary>
    private IdeToolbar? _toolbar;

    /// <summary>Runs something and keeps the toolbar in step with it.</summary>
    private void Apply(Action change)
    {
        change();
        _toolbar?.RefreshAvailability();
    }

    /// <summary>
    /// Lines the selected controls up.
    /// </summary>
    /// <remarks>
    /// The arithmetic has always been here; nothing could reach it. Measuring
    /// is the surface's job because only it knows what the layout did with
    /// the controls — one with no Margin still sits somewhere.
    /// </remarks>
    private void AlignSelection(AlignmentCommand command)
    {
        _activeSurface?.Align(command);

        _properties?.Show(ViewModel.ActiveDesigner);
    }

    /// <summary>
    /// Runs a designer command on the WinForms designer when one is in front, and otherwise on the caller's own code path.
    /// The menus and their shortcuts name each command once; WinFormsDesignerCommands decides where it goes.
    /// </summary>
    private void RunDesignerCommand(WinFormsDesignerCommand command, Action otherDesigner)
    {
        if (!WinFormsDesignerCommands.TryRun(WinFormsDesignerInFront, command)) otherDesigner();
    }

    /// <summary>
    /// Edit &gt; Delete for the code editor: the selection, or else the character after the caret, as the Delete key does.
    /// </summary>
    private void DeleteInEditor()
    {
        if (CurrentEditor() is not { } text) return;

        if (text.SelectionLength > 0)
            text.Document.Remove(text.SelectionStart, text.SelectionLength);
        else if (text.CaretOffset < text.Document.TextLength)
            text.Document.Remove(text.CaretOffset, 1);
    }

    /// <summary>
    /// Selects the container of what is selected.
    /// </summary>
    /// <remarks>
    /// The only way to reach a panel its own children cover: a click always
    /// lands on the topmost thing under the pointer, which is never the
    /// container.
    /// </remarks>
    private void SelectContainer()
    {
        if (ViewModel.ActiveDesigner is not { Selection.Parent: { } above } designer) return;

        designer.Select(above);

        _activeSurface?.Refresh();
        _properties?.Show(designer);
        _elementTree?.Follow(above);
    }

    /// <summary>
    /// The designer being looked at, or null when a text editor is.
    /// </summary>
    /// <remarks>
    /// A document open in the designer can still be showing its markup in the
    /// other half of the tab, and there the editing keys mean text.
    /// </remarks>
    private DesignerSession? DesignerInFront =>
        _activeSurface?.IsEffectivelyVisible == true ? ViewModel.ActiveDesigner : null;

    /// <summary>Brings the panels back in step after controls were moved about.</summary>
    private void AfterDesignerClipboard(DesignerSession designer)
    {
        _properties?.Show(designer);
        _elementTree?.Show(designer);
    }

    /// <summary>
    /// Stops whatever is going: a debug session, a plain run, or both.
    /// </summary>
    /// <remarks>
    /// One button, because to the user there is one thing running and one way
    /// to end it. Which of the two it was is the IDE's business.
    /// </remarks>
    private async Task StopEverythingAsync()
    {
        if (_debug.IsRunning) await StopDebuggingAsync();

        if (ViewModel.IsRunning) ViewModel.StopRunCommand.Execute(null);

        _testService?.StopAll();
    }

    /// <summary>Does what the designer's context menu asked for.</summary>
    private void RunDesignerMenu(
        DesignerSession session, DesignSurface surface, DesignSurface.DesignerMenuCommand command)
    {
        switch (command)
        {
            case DesignSurface.DesignerMenuCommand.Cut: session.CutSelection(); break;
            case DesignSurface.DesignerMenuCommand.Copy: session.CopySelection(); break;
            case DesignSurface.DesignerMenuCommand.Paste: session.PasteClipboard(); break;
            case DesignSurface.DesignerMenuCommand.Delete: session.RemoveSelected(); break;

            case DesignSurface.DesignerMenuCommand.SelectParent: SelectContainer(); break;

            case DesignSurface.DesignerMenuCommand.BringToFront: session.BringToFront(); break;
            case DesignSurface.DesignerMenuCommand.SendToBack: session.BringToFront(false); break;

            case DesignSurface.DesignerMenuCommand.AlignLeft:
                surface.Align(AlignmentCommand.Left); break;
            case DesignSurface.DesignerMenuCommand.AlignRight:
                surface.Align(AlignmentCommand.Right); break;
            case DesignSurface.DesignerMenuCommand.AlignTop:
                surface.Align(AlignmentCommand.Top); break;
            case DesignSurface.DesignerMenuCommand.AlignBottom:
                surface.Align(AlignmentCommand.Bottom); break;
            case DesignSurface.DesignerMenuCommand.SameWidth:
                surface.Align(AlignmentCommand.SameWidth); break;
            case DesignSurface.DesignerMenuCommand.SameHeight:
                surface.Align(AlignmentCommand.SameHeight); break;

            case DesignSurface.DesignerMenuCommand.ZoomToFit: surface.ZoomToFit(); break;
            case DesignSurface.DesignerMenuCommand.ResetZoom: surface.ResetView(); break;
        }

        _properties?.Show(session);
        _elementTree?.Show(session);
        _events?.Show(session);
    }

    /// <summary>
    /// Shows how big the form being designed will be.
    /// </summary>
    /// <remarks>
    /// Empty for anything that has no size of its own — a UserControl takes
    /// the size of whatever hosts it — rather than inventing a number the
    /// file does not state.
    /// </remarks>
    private void ShowDesignedSize((double Width, double Height)? size) =>
        DesignerSizeLabel.Text = size is { } known
            ? Localizer.Get(
                StringKeys.DesignerSurfaceSize,
                known.Width.ToString("0.##", System.Globalization.CultureInfo.CurrentCulture),
                known.Height.ToString("0.##", System.Globalization.CultureInfo.CurrentCulture))
            : "";

    /// <summary>
    /// Wires the selected control to code and opens it there.
    /// </summary>
    /// <remarks>
    /// The half a person sees: double-clicking a button should land the caret
    /// in the method that runs when it is pressed, whether that method was
    /// just written or has been there for weeks.
    /// </remarks>
    private async Task AttachHandlerAsync(DesignerSession session, string? eventName = null)
    {
        if (session.AttachHandler(eventName) is not { } handler) return;

        // Written only when there is something new: opening the file is the
        // point even when the handler was already there.
        if (handler.WasCreated)
        {
            // Into the open document if there is one, and only then to disk.
            // Writing the file alone left the editor showing the copy it had
            // read before — the handler was on disk, the tab did not have it,
            // and a double click looked like it had done nothing.
            var open = ViewModel.OpenDocuments.FirstOrDefault(d =>
                string.Equals(d.FilePath, handler.FilePath, StringComparison.Ordinal));

            if (open is not null) open.Text = handler.Code;

            await File.WriteAllTextAsync(handler.FilePath, handler.Code).ConfigureAwait(true);

            // Saved as well, so the tab does not open with a dirty dot over a
            // change the user did not type.
            if (open is not null) await open.SaveAsync().ConfigureAwait(true);
        }

        var line = EventHandlers.LineOf(handler.Code, handler.MethodName, session.Language);

        await OpenAtAsync(handler.FilePath, line, 1);

        _properties?.Show(session);
        _elementTree?.Show(session);
    }

    /// <summary>
    /// What a plugin is given to work with.
    /// </summary>
    /// <remarks>
    /// A small surface on purpose. Everything here is something the IDE can
    /// keep working across versions; handing a plugin the window itself would
    /// make every internal rename a breaking change for somebody.
    /// </remarks>
    private sealed class ShellPluginHost(MainWindow window) : IPluginHost
    {
        public void AddCommand(string id, string title, Action invoke)
        {
            var definition = new IdeCommand(id, title, CommandCategory.Tools);

            window._pluginDefinitions[id] = definition;
            window._commands.Register(definition);
            window._pluginCommands[id] = invoke;
        }

        public void AddToolboxItem(string displayName, string elementName, string category, string xaml)
        {
            ToolboxCatalog.Add(new ToolboxItem(displayName, elementName, category, xaml));

            window._toolbox?.Reload();
        }

        public void Write(string message) => window.ViewModel.WriteOutput($"[plugin] {message}");
    }

    /// <summary>What the plugins added, so the commands can be run.</summary>
    private readonly Dictionary<string, Action> _pluginCommands = [];

    /// <summary>
    /// The commands the plugins named, kept apart from the registry: a rebuilt
    /// registry is made from the settings, which know nothing of them.
    /// </summary>
    private readonly Dictionary<string, IdeCommand> _pluginDefinitions = [];

    /// <summary>The plugins found at startup, loaded or not.</summary>
    private readonly PluginLoader _plugins = new();

    /// <summary>
    /// Loads the installed plugins.
    /// </summary>
    /// <remarks>
    /// After the window is built, so a plugin adding a command or a control
    /// has something to add it to. Failures are written to the output rather
    /// than shown: an extension that will not load is worth knowing about,
    /// but not worth a dialog in front of the work.
    /// </remarks>
    private void LoadPlugins()
    {
        _plugins.LoadFrom(PluginLoader.DefaultFolder, new ShellPluginHost(this));

        foreach (var failed in _plugins.Failed)
            ViewModel.WriteOutput($"[plugin] {Localizer.Get(StringKeys.PluginDidNotLoad, failed.Manifest.Name, failed.Error)}");

        var loaded = _plugins.Plugins.Count(p => p.IsLoaded);

        if (loaded > 0) ViewModel.WriteOutput($"[plugin] {Localizer.Get(StringKeys.PluginLoaded, loaded)}");
    }

    /// <summary>Shows what this is and which version is running.</summary>
    private void ShowAbout() => _ = new AboutWindow().ShowDialog(this);

    /// <summary>
    /// Shows where the caret is and how the file is stored.
    ///
    /// Read from the editor rather than tracked separately: the editor already
    /// knows, and a second copy of that state would be one more thing to keep
    /// in step.
    /// </summary>
    private void ShowCaretPosition()
    {
        if (CurrentEditor() is not { } editor)
        {
            CaretPositionLabel.Text = "";
            LineEndingLabel.Text = "";
            EncodingLabel.Text = "";
            IndentationLabel.Text = "";
            LanguageLabel.Text = "";
            return;
        }

        IndentationLabel.Text = editor.Options.ConvertTabsToSpaces
            ? IndentLabel(true, editor.Options.IndentationSize)
            : IndentLabel(false, editor.Options.IndentationSize);

        LanguageLabel.Text = ViewModel.ActiveDocument is { } document
            ? _languages.TryGetValue(document.FilePath, out var told)
                ? told
                : DescribeLanguage(document.FilePath)
            : "";

        var caret = editor.TextArea.Caret;
        var selected = editor.SelectionLength;

        CaretPositionLabel.Text = selected > 0
            ? Localizer.Get(StringKeys.StatusCaretSelected, caret.Line, caret.Column, selected)
            : Localizer.Get(StringKeys.StatusCaret, caret.Line, caret.Column);

        LineEndingLabel.Text = IdeStatusBar.DescribeLineEnding(editor.Text);

        // What the file actually is, rather than what it usually is: the
        // label said UTF-8 whatever was on disk, which is a claim and not a
        // reading. Worked out once per document and remembered, since it
        // means reading the bytes.
        EncodingLabel.Text = _encodings.TryGetValue(
            ViewModel.ActiveDocument?.FilePath ?? "", out var encoding)
                ? encoding
                : "UTF-8";
    }

    /// <summary>
    /// What each open file was found to be encoded as.
    ///
    /// Remembered rather than worked out on every caret move, which is when
    /// the status bar is refreshed.
    /// </summary>
    private readonly Dictionary<string, string> _encodings = new(StringComparer.Ordinal);

    /// <summary>Works out an open file's encoding and shows it.</summary>
    private async Task RefreshEncodingAsync(string filePath)
    {
        _encodings[filePath] = await Basalt.Core.Text.FileEncoding
            .DetectAsync(filePath)
            .ConfigureAwait(true);

        ShowCaretPosition();
    }

    /// <summary>
    /// Reopens the active file as another encoding.
    ///
    /// Reopened rather than converted: the bytes on disk have not changed,
    /// and what was wrong was how they were read.
    /// </summary>
    private async void OnStatusEncoding(object? sender, RoutedEventArgs e)
    {
        if (ActingDocument is not { } document) return;

        var chosen = await AskForChoiceAsync(
            Localizer.Get(StringKeys.EncodingReopenTitle), Localizer.Get(StringKeys.EncodingReopenPrompt), [.. Basalt.Core.Text.FileEncoding.Names]);

        if (chosen is not { Length: > 0 }) return;

        try
        {
            var bytes = await File.ReadAllBytesAsync(document.FilePath);

            var text = Basalt.Core.Text.FileEncoding.For(chosen).GetString(bytes);

            // A byte order mark decodes as a character of its own, which
            // would otherwise appear at the top of the file.
            document.Text = text.TrimStart('\uFEFF');

            _encodings[document.FilePath] = chosen;

            ShowCaretPosition();

            ViewModel.WriteOutput($"[editor] {Localizer.Get(StringKeys.EditorReopenedAs, chosen)}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ViewModel.WriteOutput($"[editor] {ex.Message}");
        }
    }

    /// <summary>
    /// Changes which language the active file is treated as.
    ///
    /// Useful where the extension does not say: a .txt holding Basic, or a
    /// file with no extension at all.
    /// </summary>
    private async void OnStatusLanguage(object? sender, RoutedEventArgs e)
    {
        if (ActingDocument is not { } document) return;

        var languages = new List<string> { "Visual Basic", "C#" };
        if (Features.LegacyBasic) languages.Add("QuickBASIC");
        languages.Add(Localizer.Get(StringKeys.LanguagePlainText));

        var chosen = await AskForChoiceAsync(
            Localizer.Get(StringKeys.LanguageTitle), Localizer.Get(StringKeys.LanguagePrompt), [.. languages]);

        if (chosen is not { Length: > 0 }) return;

        _languages[document.FilePath] = chosen;

        ShowCaretPosition();

        // Honest about how far this goes: the status bar follows the choice,
        // but the colouring is chosen from the file extension when the editor
        // is built, and re-colouring an open file is not written yet.
        ViewModel.WriteOutput(
            $"[editor] {Localizer.Get(StringKeys.EditorTreatingAs, chosen)}");
    }

    /// <summary>
    /// The language each open file has been told to be, where the user said.
    ///
    /// Kept apart from the extension so that the choice survives the file
    /// being refreshed, and applies only to the file it was made for.
    /// </summary>
    private readonly Dictionary<string, string> _languages = new(StringComparer.Ordinal);

    /// <summary>
    /// Creates a terminal with the user's settings already applied.
    ///
    /// The shell is chosen here rather than afterwards: changing it on a
    /// running session would mean killing the shell the user is working in.
    /// </summary>
    private TerminalView NewTerminal(TerminalTool tool)
    {
        var settings = _settingsStore.Load();

        var terminal = new TerminalView(tool.WorkingDirectory, settings.Terminal.Shell);

        terminal.ApplySettings(settings);

        // Close Terminal in its own menu ends the shell and asks for the tab
        // to go; closing the tab is what then releases the view.
        terminal.CloseRequested += (_, _) => _factory.CloseDockable(tool);

        return terminal;
    }

    /// <summary>
    /// Opens the settings window.
    ///
    /// Changes are applied as they are made, so the window is not modal: the
    /// user can see the effect on the code behind it.
    /// </summary>
    private async Task ShowSettingsAsync()
    {
        var window = new SettingsWindow(_settingsStore, Languages, _apiKeys);

        window.SettingsChanged += (_, settings) => ApplySettings(settings);
        window.ApiKeyChanged += (_, _) =>
        {
            OnApiKeyChanged();

            // A key that was just saved means the assistant is now set up.
            _assistantController?.ShowStatus();
        };

        await window.ShowDialog(this);
    }

    /// <summary>
    /// Applies settings to what is already open.
    ///
    /// Without this a font size takes effect only on the next file opened,
    /// which reads as the setting not working.
    /// </summary>
    private void ApplySettings(IdeSettings settings)
    {
        // The keyboard scheme decides the gestures the window answers to, so the
        // registry is rebuilt rather than left as the window was opened with it.
        _commands = LoadCommands(settings);

        // The settings name only the built-in commands, so a plugin's would be
        // lost here. Registering them again keeps them in the palette and under
        // their shortcuts, which are applied by name and so apply to them too.
        _commands.RegisterAll(_pluginDefinitions.Values);

        // The menus print the registry's gestures, so they are built again from
        // the new one: otherwise a scheme change alters what the keys do while
        // the menus go on showing the old shortcuts. Only once there is a view
        // model to build them from; a settings push before the window is
        // complete has nothing to refresh yet, and InstallMenu will read it.
        if (DataContext is MainWindowViewModel) InstallMenu(ViewModel);

        foreach (var editor in _contents.Values.OfType<CodeEditor>())
            editor.ApplySettings(settings);

        foreach (var terminal in _contents.Values.OfType<TerminalView>())
            terminal.ApplySettings(settings);

        foreach (var output in _contents.Values.OfType<OutputPanel>())
            output.ApplySettings(settings);

        foreach (var query in _contents.Values.OfType<Basalt.Shell.Database.QueryView>())
            query.ApplySettings(settings);

        _search?.ApplySettings(settings);

        ApplyTheme(settings.Appearance.Theme);

        // The document is formatted before saving only when the setting says so.
        ViewModel.FormatOnSave = settings.Editor.FormatOnSave;

        // The panel says whether an assistant is set up and has its key. Only a
        // change of vendor or model alters that: asking the key store on every
        // setting (the font spinner sends one per step) would run a keychain
        // lookup on the interface thread for nothing.
        var assistant = (settings.Ai.Vendor, settings.Ai.Model);

        if (assistant != _shownAssistant)
        {
            _shownAssistant = assistant;
            _assistantController?.ShowStatus();
        }
    }

    /// <summary>
    /// Switches the interface between light and dark.
    ///
    /// Set on the application rather than the window so that dialogs and
    /// floating panels follow: a floated tool window left in the old theme
    /// would look broken.
    /// </summary>
    private static void ApplyTheme(AppTheme theme)
    {
        if (Application.Current is not { } application) return;

        // IdeThemes is the one place that knows the variants, so a theme
        // added there needs no change here.
        application.RequestedThemeVariant =
            IdeThemes.VariantFor(theme) ?? ThemeVariant.Default;
    }

    /// <summary>
    /// Runs whatever command the pressed keys are bound to.
    ///
    /// Asking the registry rather than matching keys here is what makes a
    /// reassigned shortcut work: this method never learns which key does what.
    /// </summary>
    private async Task<bool> TryRunShortcutAsync(KeyEventArgs e)
    {
        if (e.Key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift
                  or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin)
        {
            return false;
        }

        // A chord belongs to the code editor. Its first half starts only while
        // the editor's text has the keyboard, and a chord already waiting is
        // abandoned the moment the keyboard goes elsewhere: a terminal, a text
        // box or the Solution Explorer keeps every key it is given.
        if (!CodeEditorHasFocus()) CancelChord();
        else
        {
            var step = _chords.Press(_commands, e.Key, e.KeyModifiers);

            if (step.Outcome != ChordOutcome.NotAChord)
            {
                // Claimed before the first await. Left unclaimed, the second key
                // would still reach the editor, whose own Ctrl+D deletes a line.
                e.Handled = true;
                await RunChordStepAsync(step);
                return true;
            }
        }

        // This handler runs in the Tunnel phase, before the Solution
        // Explorer's own (Bubble) key handling ever sees the key: F2 is also
        // RefactorRename's gesture below, and without this a press meant for
        // the selected node would rename the active editor's symbol instead.
        if (await TryRunExplorerShortcutAsync(e.Key, e.KeyModifiers)) return true;

        // A query has the keyboard: F5 runs it rather than starting the debugger.
        if (TryRunQueryShortcut(e)) return true;

        var gesture = ShortcutRecorder.Describe(e.Key, e.KeyModifiers);

        // Redo answers to Ctrl+Y as well, under either scheme, where nothing else holds the key.
        if ((_commands.ForGesture(gesture) ?? ShortcutChords.AlternateFor(_commands, gesture)) is not { } command)
            return false;

        // An editor command acts on the code editor. Elsewhere the key belongs
        // to the control that has the focus, which is left to take it.
        if (!EditorScopedCommandApplies(command.Id)) return false;

        // A text box edits its own text: run as Edit commands, these keys
        // would cut, paste or undo in the code editor behind it instead.
        if (IsTextBoxEditingCommand(command.Id)
            && FocusManager?.GetFocusedElement() is TextBox)
        {
            return false;
        }

        await RunCommandAsync(command.Id);

        return true;
    }

    /// <summary>
    /// Whether the code editor's own text has the keyboard. The find bar's text
    /// box is not part of it, though the bar sits inside the editor's control,
    /// and neither is the terminal.
    /// </summary>
    private bool CodeEditorHasFocus() =>
        FocusManager?.GetFocusedElement() is Visual focused
        && focused.FindAncestorOfType<AvaloniaEdit.Editing.TextArea>(includeSelf: true) is { } area
        && area.FindAncestorOfType<CodeEditor>() is not null;

    /// <summary>
    /// Whether the focused control handles its own editing keys: a terminal,
    /// a text box, or another text area such as a read-only editor or the
    /// query editor. Such a key is left to that control. Whatever else has the
    /// focus, a toolbar button or a tab header, editing keys act as they always
    /// have: on the designer in front, or else on the code editor.
    /// </summary>
    private bool FocusedControlKeepsItsKeys()
    {
        if (CodeEditorHasFocus()) return false;
        if (FocusManager?.GetFocusedElement() is not Visual focused) return false;

        return focused.FindAncestorOfType<TerminalView>(includeSelf: true) is not null
            || focused.FindAncestorOfType<TextBox>(includeSelf: true) is not null
            || focused.FindAncestorOfType<AvaloniaEdit.Editing.TextArea>(includeSelf: true) is not null;
    }

    /// <summary>
    /// Whether a command that works on the text may take the key now. Duplicate
    /// Line belongs to the code editor alone; the editing keys go to whichever
    /// control keeps its own keys, and otherwise to the designer or the editor.
    /// </summary>
    private bool EditorScopedCommandApplies(string commandId) => commandId switch
    {
        IdeCommands.EditDuplicateLine => CodeEditorHasFocus(),
        IdeCommands.EditUndo or IdeCommands.EditRedo or IdeCommands.EditCut
            or IdeCommands.EditCopy or IdeCommands.EditPaste => !FocusedControlKeepsItsKeys(),
        _ => true
    };

    private static bool IsTextBoxEditingCommand(string commandId) =>
        commandId is IdeCommands.EditUndo or IdeCommands.EditRedo
            or IdeCommands.EditCut or IdeCommands.EditCopy or IdeCommands.EditPaste;

    /// <summary>Carries out what a chord step asks for, and keeps the status bar in step with a chord that waits.</summary>
    private async Task RunChordStepAsync(ChordStep step)
    {
        switch (step.Outcome)
        {
            case ChordOutcome.Waiting:
                ShowChordWaiting(step.FirstHalf!);
                break;

            case ChordOutcome.Completed:
                EndChordWaiting();
                await RunCommandAsync(step.Command!.Id);
                break;

            default:
                EndChordWaiting();
                break;
        }
    }

    /// <summary>Abandons a chord that waits, and puts the status bar back as it was.</summary>
    private void CancelChord()
    {
        _chords.Cancel();
        EndChordWaiting();
    }

    private void ShowChordWaiting(string firstHalf)
    {
        var waiting = Localizer.Get(StringKeys.StatusChordWaiting, firstHalf);

        _chordStatus ??= (ViewModel.StatusMessage, waiting);
        ViewModel.StatusMessage = waiting;
    }

    private void EndChordWaiting()
    {
        if (_chordStatus is not { } status) return;

        _chordStatus = null;

        // Put back only what the chord wrote: a message that reached the status bar meanwhile stays.
        if (ViewModel.StatusMessage == status.Waiting) ViewModel.StatusMessage = status.Before;
    }

    /// <summary>Opens the palette and runs whatever was chosen.</summary>
    private async Task ShowCommandPaletteAsync()
    {
        var palette = new CommandPalette(_commands);

        await palette.ShowDialog(this);

        if (palette.Chosen is { } command) await RunCommandAsync(command.Id);
    }

    /// <summary>
    /// Carries out a command by its id.
    ///
    /// The registry says what exists; this says what each one does. Keeping
    /// them apart is what lets the palette list everything without knowing
    /// how any of it works.
    /// </summary>
    private async Task RunCommandAsync(string commandId)
    {
        switch (commandId)
        {
            case IdeCommands.FileNewSolution:
                await ShowNewSolutionDialogAsync();
                break;

            case IdeCommands.FileSave:
                await ViewModel.SaveCommand.ExecuteAsync(null);
                break;

            // The designers keep their own undo history; anywhere else the
            // command belongs to the code editor in front. A focused text box
            // (a Properties value being typed, as in Visual Studio) never gets
            // here: TryRunShortcutAsync leaves the key to its own undo.
            case IdeCommands.EditUndo when WinFormsDesignerInFront is not null || DesignerInFront is not null:
                ViewModel.UndoCommand.Execute(null);
                break;

            case IdeCommands.EditUndo:
                CurrentEditor()?.Undo();
                break;

            case IdeCommands.EditRedo when WinFormsDesignerInFront is not null || DesignerInFront is not null:
                ViewModel.RedoCommand.Execute(null);
                break;

            case IdeCommands.EditRedo:
                CurrentEditor()?.Redo();
                break;

            case IdeCommands.EditFind:
                ShowFind(replace: false);
                break;

            case IdeCommands.EditReplace:
                ShowFind(replace: true);
                break;

            case IdeCommands.EditFindInFiles:
                ShowSearch();
                break;

            case IdeCommands.EditFormatDocument:
                await ViewModel.FormatDocumentCommand.ExecuteAsync(null);
                break;

            case IdeCommands.ViewCommandPalette:
                await ShowCommandPaletteAsync();
                break;

            case IdeCommands.ViewSolutionExplorer:
                ShowTool(_factory.SolutionExplorer);
                break;

            case IdeCommands.ViewProblems:
                ShowTool(_factory.Problems);
                break;

            case IdeCommands.ViewOutput:
                ShowTool(_factory.Output);
                break;

            case IdeCommands.ViewImmediate:
                ShowTool(_factory.Immediate);
                break;

            case IdeCommands.ViewTerminal:
                OpenNewTerminal();
                break;

            case IdeCommands.ViewTests:
                ShowTool(_factory.Tests);
                break;

            case IdeCommands.ViewAssistant:
                ShowTool(_factory.Assistant);
                break;

            case IdeCommands.ViewObjectBrowser:
                ShowObjectBrowser();
                break;

            case IdeCommands.NavigateGoToDefinition:
                await GoToDefinitionAsync();
                break;

            case IdeCommands.NavigateFindReferences:
                await FindReferencesAsync();
                break;

            case IdeCommands.NavigateGoToFile:
                await GoToFileAsync();
                break;

            case IdeCommands.NavigateGoToSymbol:
                await GoToSymbolInSolutionAsync();
                break;

            case IdeCommands.NavigateBack:
                await NavigateAsync(ViewModel.History.GoBack());
                break;

            case IdeCommands.NavigateForward:
                await NavigateAsync(ViewModel.History.GoForward());
                break;

            case IdeCommands.BuildSolution:
                await ViewModel.BuildCommand.ExecuteAsync(null);
                break;

            case IdeCommands.DebugStart:
                await StartOrContinueDebuggingAsync();
                break;

            case IdeCommands.DebugStartWithout:
                await ViewModel.RunCommand.ExecuteAsync(null);
                break;

            case IdeCommands.DebugContinue when _debug.IsPaused:
                await _debug.ContinueAsync();
                break;

            case IdeCommands.DebugContinue:
                // Nothing is stopped, so Continue means what F5 means: begin.
                await StartOrContinueDebuggingAsync();
                break;

            case IdeCommands.DebugPause:
                await _debug.PauseAsync();
                break;

            case IdeCommands.DebugStop:
                await StopDebuggingAsync();
                break;

            case IdeCommands.DebugRestart:
                await RestartAsync();
                break;

            // Stepping means nothing unless the program is stopped, and the
            // keys are the editor's the rest of the time.
            case IdeCommands.DebugStepOver when _debug.IsPaused:
                await _debug.StepOverAsync();
                break;

            case IdeCommands.DebugStepInto when _debug.IsPaused:
                await _debug.StepIntoAsync();
                break;

            case IdeCommands.DebugStepOut when _debug.IsPaused:
                await _debug.StepOutAsync();
                break;

            case IdeCommands.DebugStepOver:
            case IdeCommands.DebugStepInto:
            case IdeCommands.DebugStepOut:
                break;

            case IdeCommands.DebugToggleBreakpoint:
                await ToggleBreakpointAtCaretAsync();
                break;

            case IdeCommands.DebugRunToCursor
                when ViewModel.ActiveDocument is { } document && CurrentEditor() is { } editor:
                await RunToLineAsync(document.FilePath, editor.TextArea.Caret.Line);
                break;

            case IdeCommands.TestRunAll:
                await RunTestsAsync(TestExplorerPanel.RunScope.All);
                break;

            case IdeCommands.TestRunSelected:
                await RunTestsAsync(TestExplorerPanel.RunScope.Selected);
                break;

            case IdeCommands.TestRunFailed:
                await RunTestsAsync(TestExplorerPanel.RunScope.Failed);
                break;

            case IdeCommands.TestDebugSelected:
                await DebugSelectedTestAsync();
                break;

            case IdeCommands.GitInitialize:
                await StartRepositoryAsync();
                break;

            case IdeCommands.GitCommit:
                ShowTool(_factory.GitChanges);
                break;

            case IdeCommands.GitBranches:
                ShowTool(_factory.GitBranches);
                break;

            case IdeCommands.GitPull:
                await RunRemoteGitAsync(git => git.PullAsync());
                break;

            case IdeCommands.GitPush:
                await RunRemoteGitAsync(git => git.PushAsync());
                break;

            case IdeCommands.RefactorRename:
                await RenameSymbolAsync();
                break;

            case IdeCommands.RefactorQuickActions:
                await ShowQuickActionsAsync();
                break;

            case IdeCommands.RefactorExtractVariable:
                await ExtractVariableAsync();
                break;

            case IdeCommands.RefactorExtractMethod:
                await ExtractMethodAsync();
                break;

            // Chosen from the palette they used to do nothing: the editor's
            // own bindings cover the keyboard, and nothing covered the rest.
            // To the designer when one is in front, since there the same keys
            // mean controls rather than text. The session has had cut, copy
            // and paste all along with nothing able to call them.
            case IdeCommands.EditCut or IdeCommands.EditCopy or IdeCommands.EditPaste
                when WinFormsDesignerInFront is { } forms:
                forms.RunClipboardCommand(commandId == IdeCommands.EditCut, commandId == IdeCommands.EditPaste);
                break;

            case IdeCommands.EditCut when DesignerInFront is { } cutting:
                cutting.CutSelection();
                AfterDesignerClipboard(cutting);
                break;

            case IdeCommands.EditCopy when DesignerInFront is { } copying:
                copying.CopySelection();
                break;

            case IdeCommands.EditPaste when DesignerInFront is { } pasting:
                pasting.PasteClipboard();
                AfterDesignerClipboard(pasting);
                break;

            case IdeCommands.EditCut:
                CurrentEditor()?.Cut();
                break;

            case IdeCommands.EditCopy:
                CurrentEditor()?.Copy();
                break;

            case IdeCommands.EditPaste:
                CurrentEditor()?.Paste();
                break;

            case IdeCommands.FileSaveAll:
                await ViewModel.SaveAllAsync();
                break;

            case IdeCommands.FileClose:
                await CloseActiveDocumentWithSaveCheckAsync();
                break;

            case IdeCommands.EditToggleComment:
                ToggleComment();
                break;

            // A designer in front keeps no text to copy, and the code editor behind it is hidden.
            case IdeCommands.EditDuplicateLine:
                if (WinFormsDesignerInFront is null && DesignerInFront is null && CurrentEditor() is { } lines)
                    CodeEditorLineCommands.DuplicateLine(lines);
                break;

            case IdeCommands.EditFormatSelection:
                await FormatSelectionAsync();
                break;

            case IdeCommands.NavigateGoToLine:
                await AskAndGoToLineAsync();
                break;

            case IdeCommands.FileMakeExecutable:
                RunMakeExecutable();
                break;

            case IdeCommands.BuildClean:
                await ViewModel.CleanAsync();
                break;

            case IdeCommands.BuildRebuild:
                await ViewModel.RebuildAsync();
                break;

            case IdeCommands.EditQuickInfo:
                await ShowQuickInfoAtCaretAsync();
                break;

            case IdeCommands.EditToggleFold:
                CurrentCodeEditor()?.ToggleFoldAtCaret();
                break;

            case IdeCommands.EditFoldAll:
                CurrentCodeEditor()?.FoldAll();
                break;

            case IdeCommands.EditUnfoldAll:
                CurrentCodeEditor()?.UnfoldAll();
                break;

            case IdeCommands.RefactorTidyImports:
                await TidyImportsAsync();
                break;

            case IdeCommands.RefactorAddImport:
                await AddImportAsync();
                break;

            case IdeCommands.RefactorExtractConstant:
                await ExtractConstantAsync();
                break;

            case IdeCommands.RefactorInlineVariable:
                await InlineVariableAsync();
                break;

            case IdeCommands.RefactorConvertConditional:
                await ConvertConditionalAsync();
                break;

            case IdeCommands.RefactorGenerateConstructor:
                await GenerateConstructorAsync();
                break;

            case IdeCommands.RefactorGenerateProperty:
                await GeneratePropertyAsync();
                break;

            case IdeCommands.RefactorMoveTypeToFile:
                await MoveTypeToFileAsync();
                break;

            case IdeCommands.RefactorChangeSignature:
                await ChangeSignatureAsync();
                break;

            // The designer's own, which act on whichever surface is in front.
            case IdeCommands.DesignerAlignLeft:
                AlignSelection(AlignmentCommand.Left);
                break;

            case IdeCommands.DesignerAlignRight:
                AlignSelection(AlignmentCommand.Right);
                break;

            case IdeCommands.DesignerAlignTop:
                AlignSelection(AlignmentCommand.Top);
                break;

            case IdeCommands.DesignerAlignBottom:
                AlignSelection(AlignmentCommand.Bottom);
                break;

            case IdeCommands.DesignerAlignHorizontalCentre:
                AlignSelection(AlignmentCommand.HorizontalCentre);
                break;

            case IdeCommands.DesignerAlignVerticalCentre:
                AlignSelection(AlignmentCommand.VerticalCentre);
                break;

            case IdeCommands.DesignerSameWidth:
                AlignSelection(AlignmentCommand.SameWidth);
                break;

            case IdeCommands.DesignerSameHeight:
                AlignSelection(AlignmentCommand.SameHeight);
                break;

            case IdeCommands.DesignerZoomIn:
                RunDesignerCommand(WinFormsDesignerCommand.ZoomIn,
                    () => { if (_activeSurface is { } zoomIn) zoomIn.Zoom *= 1.25; });
                break;

            case IdeCommands.DesignerZoomOut:
                RunDesignerCommand(WinFormsDesignerCommand.ZoomOut,
                    () => { if (_activeSurface is { } zoomOut) zoomOut.Zoom /= 1.25; });
                break;

            case IdeCommands.DesignerZoomReset:
                RunDesignerCommand(WinFormsDesignerCommand.ZoomReset, () => _activeSurface?.ResetView());
                break;

            case IdeCommands.DesignerZoomToFit:
                RunDesignerCommand(WinFormsDesignerCommand.ZoomToFit, () => _activeSurface?.ZoomToFit());
                break;

            case IdeCommands.DesignerSelectParent:
                RunDesignerCommand(WinFormsDesignerCommand.SelectParent, SelectContainer);
                break;

            case IdeCommands.DesignerToggleRulers:
                RunDesignerCommand(WinFormsDesignerCommand.ToggleRulers,
                    () => { if (_activeSurface is { } ruled) ruled.ShowRulers = !ruled.ShowRulers; });
                break;

            // Added by a plugin, which named it and said what it does.
            case var plugin when _pluginCommands.TryGetValue(plugin, out var invoke):
                invoke();
                break;

            case IdeCommands.ToolsSettings:
                await ShowSettingsAsync();
                break;

            case IdeCommands.ViewDatabaseExplorer or IdeCommands.DatabaseAddConnection or IdeCommands.DatabaseNewQuery:
                await RunDatabaseCommandAsync(commandId);
                break;

            case IdeCommands.ViewGeneratedCode:
                await ShowGeneratedCodeAsync();
                break;

            default:
                // A command in the registry with nothing behind it yet: said
                // plainly rather than silently doing nothing.
                ViewModel.WriteOutput(
                    $"[command] {Localizer.Get(StringKeys.CommandNotImplemented, _commands.ById(commandId)?.Title ?? commandId)}");
                break;
        }
    }

    /// <summary>
    /// Connects the panels' context menus to what the window can do.
    ///
    /// The panels raise what was chosen; only the window can open a file,
    /// reach the clipboard or start a run.
    /// </summary>
    private void ConnectContextMenus()
    {
        if (_solutionExplorer is not null)
            _solutionExplorer.CommandChosen += (_, chosen) => Guarded.Run(
                () => RunExplorerCommandAsync(chosen.Command, chosen.Node),
                ViewModel.WriteOutput, "ide");

        if (_tests is not null)
            _tests.CommandChosen += (_, command) => Guarded.Run(
                () => RunTestCommandAsync(command),
                ViewModel.WriteOutput, "ide");

        if (_gitChanges is not null)
            _gitChanges.CommandChosen += (_, chosen) => Guarded.Run(
                () => RunChangeCommandAsync(chosen.Command, chosen.File),
                ViewModel.WriteOutput, "ide");

        if (_outline is not null)
            _outline.CommandChosen += (_, chosen) => Guarded.Run(
                async () =>
                {
                    if (chosen.Command == OutlinePanel.OutlineCommand.GoTo
                        && chosen.Symbol is { } symbol)
                    {
                        JumpWithinDocument(symbol.Range.Start.Line);
                    }
                    else if (chosen.Command == OutlinePanel.OutlineCommand.CopyName
                             && chosen.Symbol is { } named)
                    {
                        await CopyToClipboardAsync(named.Name);
                    }
                },
                ViewModel.WriteOutput, "ide");
    }

    private async Task RunExplorerCommandAsync(
        SolutionExplorerPanel.ExplorerCommand command, SolutionTreeNode? node)
    {
        switch (command)
        {
            case SolutionExplorerPanel.ExplorerCommand.Open when node is not null:
                await ViewModel.OpenExplorerNodeAsync(node);
                break;

            case SolutionExplorerPanel.ExplorerCommand.OpenInDesigner when node is not null:
                await ViewModel.OpenExplorerDesignerAsync(node);
                break;

            case SolutionExplorerPanel.ExplorerCommand.ViewCode when node is not null:
                await ViewModel.OpenExplorerCodeAsync(node);
                break;

            case SolutionExplorerPanel.ExplorerCommand.CopyPath when node is not null:
                await CopyToClipboardAsync(node.Path);
                break;

            case SolutionExplorerPanel.ExplorerCommand.CopyRelativePath when node is not null:
                await CopyToClipboardAsync(RelativeToSolution(node.Path));
                break;

            case SolutionExplorerPanel.ExplorerCommand.RevealInFinder when node is not null:
                RevealInFileManager(node.Path);
                break;

            case SolutionExplorerPanel.ExplorerCommand.Refresh
                when ViewModel.SolutionPath is { } solution:
                ViewModel.Explorer.Load(solution);
                break;

            case SolutionExplorerPanel.ExplorerCommand.Properties:
                await ShowProjectPropertiesAsync();
                break;

            case SolutionExplorerPanel.ExplorerCommand.References when node is not null:
                await ReferencesDialog.ShowForProjectAsync(this, ViewModel, node.Path);
                break;

            case SolutionExplorerPanel.ExplorerCommand.AddNewItem:
                await AddNewItemAsync(DirectoryFor(node));
                break;

            case SolutionExplorerPanel.ExplorerCommand.NewFile:
                await NewFileInExplorerAsync(node);
                break;

            case SolutionExplorerPanel.ExplorerCommand.NewFolder:
                await NewFolderInExplorerAsync(node);
                break;

            case SolutionExplorerPanel.ExplorerCommand.Rename:
                await RenameInExplorerAsync(node);
                break;

            case SolutionExplorerPanel.ExplorerCommand.Delete:
                await DeleteInExplorerAsync(node);
                break;

            // Cut, Copy, Paste, Exclude and Include live with the other file
            // operations, where the keyboard shortcuts already reach them.
            default:
                await RunExplorerFileCommandAsync(command, node);
                break;
        }
    }

    private async Task RunTestCommandAsync(TestExplorerPanel.TestCommand command)
    {
        switch (command)
        {
            case TestExplorerPanel.TestCommand.Run:
                await RunTestsAsync(TestExplorerPanel.RunScope.Selected);
                break;

            case TestExplorerPanel.TestCommand.Debug:
                await DebugSelectedTestAsync();
                break;

            case TestExplorerPanel.TestCommand.OpenSource
                when _tests?.SelectedResult is { FilePath: { Length: > 0 } path } result:
                await OpenAtAsync(path, result.Line, 1);
                break;

            case TestExplorerPanel.TestCommand.CopyName when _tests?.SelectedTest is { } test:
                await CopyToClipboardAsync(test.FullyQualifiedName);
                break;

            case TestExplorerPanel.TestCommand.CopyFailure
                when _tests?.SelectedResult is { } failure:
                await CopyToClipboardAsync(
                    $"{failure.Message}\n\n{failure.StackTrace}".Trim());
                break;
        }
    }

    private async Task RunChangeCommandAsync(
        GitChangesPanel.ChangeCommand command, FileChange file)
    {
        switch (command)
        {
            case GitChangesPanel.ChangeCommand.Stage:
                await RunGitAsync(git => git.StageAsync([file.Path]));
                break;

            case GitChangesPanel.ChangeCommand.Unstage:
                await RunGitAsync(git => git.UnstageAsync([file.Path]));
                break;

            case GitChangesPanel.ChangeCommand.Discard:
                await DiscardChangesAsync(file);
                break;

            case GitChangesPanel.ChangeCommand.OpenDiff:
                await ShowDiffAsync(file);
                break;

            case GitChangesPanel.ChangeCommand.OpenFile:
                await ViewModel.OpenFileAsync(AbsolutePathOf(file.Path));
                break;

            case GitChangesPanel.ChangeCommand.CopyPath:
                await CopyToClipboardAsync(file.Path);
                break;
        }
    }

    /// <summary>
    /// Throws away a file's changes, after asking.
    ///
    /// The one destructive entry in these menus, and the only one that cannot
    /// be undone: git keeps no record of what was never committed.
    /// </summary>
    private async Task DiscardChangesAsync(FileChange file)
    {
        var confirmed = await ConfirmAsync(
            Localizer.Get(StringKeys.RevertTitle),
            Localizer.Get(StringKeys.RevertMessage, Path.GetFileName(file.Path)));

        if (!confirmed) return;

        if (await RunGitAsync(git => git.DiscardChangesAsync([file.Path])))
            GitPaths.ReloadDiscarded(ViewModel.OpenDocuments, AbsolutePathOf(file.Path));
    }

    /// <summary>Asks the user to confirm something that cannot be undone.</summary>
    private async Task<bool> ConfirmAsync(string title, string message)
    {
        var answered = false;

        var yes = new Button { Content = Localizer.Get(StringKeys.RevertDiscard), Classes = { "primary" }, IsDefault = true };
        var no = new Button { Content = Localizer.Get(StringKeys.ButtonCancel), IsCancel = true };

        var dialog = new Window
        {
            Title = title,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false
        };

        yes.Click += (_, _) => { answered = true; dialog.Close(); };
        no.Click += (_, _) => dialog.Close();

        // Windows order: the primary action (Discard) leads, Cancel follows.
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(20),
            Spacing = 16,
            Children =
            {
                new TextBlock { Text = message, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                DialogButtons.Row(yes, no)
            }
        };

        await dialog.ShowDialog(this);

        return answered;
    }

    /// <summary>
    /// Puts text on the clipboard, where there is one.
    ///
    /// Avalonia 12 replaced SetTextAsync with a data transfer, which can carry
    /// more than text; a single text item is what these menus mean.
    /// </summary>
    private async Task CopyToClipboardAsync(string text)
    {
        if (Clipboard is not { } clipboard) return;

        var transfer = new Avalonia.Input.DataTransfer();

        transfer.Add(Avalonia.Input.DataTransferItem.CreateText(text));

        await clipboard.SetDataAsync(transfer);
    }

    /// <summary>A path as written from the solution's folder.</summary>
    private string RelativeToSolution(string path)
    {
        if (ViewModel.SolutionPath is not { Length: > 0 } solution) return path;

        var root = Path.GetDirectoryName(Path.GetFullPath(solution));

        return root is null ? path : Path.GetRelativePath(root, path);
    }

    /// <summary>Git reports paths from the repository root; files need full ones.</summary>
    private string AbsolutePathOf(string path)
    {
        if (Path.IsPathRooted(path)) return path;

        if (ViewModel.SolutionPath is not { Length: > 0 } solution) return path;

        var folder = Path.GetDirectoryName(Path.GetFullPath(solution));
        if (folder is null) return path;

        return Path.Combine(GitPaths.RepositoryRootOf(folder) ?? folder, path);
    }

    /// <summary>
    /// Shows a file in the platform's file manager.
    ///
    /// Each system has its own command; a failure is reported rather than
    /// thrown, since it means only that the file manager did not open.
    /// </summary>
    private void RevealInFileManager(string path)
    {
        var (command, arguments) =
            OperatingSystem.IsMacOS() ? ("open", new[] { "-R", path })
            : OperatingSystem.IsWindows() ? ("explorer.exe", ["/select,", path])
            : ("xdg-open", [Path.GetDirectoryName(path) ?? path]);

        try
        {
            var startInfo = new System.Diagnostics.ProcessStartInfo(command)
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };

            foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);

            System.Diagnostics.Process.Start(startInfo);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception
                                      or InvalidOperationException)
        {
            ViewModel.WriteOutput($"[explorer] {ex.Message}");
        }
    }

    /// <summary>
    /// Carries out what the editor's context menu asked for.
    ///
    /// The commands are the window's, not the editor's: navigation needs the
    /// solution, and the assistant needs the panel.
    /// </summary>
    private async Task RunEditorCommandAsync(EditorCommand command, CodeEditor editor)
    {
        var text = editor.GetVisualDescendants().OfType<AvaloniaEdit.TextEditor>()
            .FirstOrDefault();

        if (text is null) return;

        // The editor the menu was opened on, for as long as the command runs.
        // Nineteen of these commands call helpers that look the editor up
        // through ActiveDocument, and a right click does not change which
        // document is active: with more than one file open they acted on the
        // wrong one.
        _actingEditor = editor;

        try
        {

            switch (command)
            {
                case EditorCommand.Cut:
                    text.Cut();
                    break;

                case EditorCommand.Copy:
                    text.Copy();
                    break;

                case EditorCommand.Paste:
                    text.Paste();
                    break;

                case EditorCommand.SelectAll:
                    text.SelectAll();
                    break;

                case EditorCommand.GoToDefinition:
                    await GoToDefinitionAsync();
                    break;

                case EditorCommand.FindReferences:
                    await FindReferencesAsync();
                    break;

                case EditorCommand.FormatDocument:
                    await ViewModel.FormatDocumentCommand.ExecuteAsync(null);
                    break;

                case EditorCommand.FormatSelection:
                    await editor.FormatCurrentLineAsync();
                    break;

                case EditorCommand.ToggleBreakpoint:
                    await ToggleBreakpointAtCaretAsync();
                    break;

                case EditorCommand.RunToHere when ViewModel.ActiveDocument is { } document:
                    await RunToLineAsync(document.FilePath, text.TextArea.Caret.Line);
                    break;

                case EditorCommand.ExplainWithAssistant:
                case EditorCommand.AskAssistant:
                    ShowTool(_factory.Assistant);
                    break;

                case EditorCommand.Rename:
                    await RenameSymbolAsync();
                    break;

                case EditorCommand.QuickActions:
                    await ShowQuickActionsAsync();
                    break;

                case EditorCommand.ExtractVariable:
                    await ExtractVariableAsync();
                    break;

                case EditorCommand.ExtractMethod:
                    await ExtractMethodAsync();
                    break;

                case EditorCommand.ExtractConstant:
                    await ExtractConstantAsync();
                    break;

                case EditorCommand.InlineVariable:
                    await InlineVariableAsync();
                    break;

                case EditorCommand.ConvertConditional:
                    await ConvertConditionalAsync();
                    break;

                case EditorCommand.GenerateConstructor:
                    await GenerateConstructorAsync();
                    break;

                case EditorCommand.GenerateProperty:
                    await GeneratePropertyAsync();
                    break;

                case EditorCommand.MoveTypeToFile:
                    await MoveTypeToFileAsync();
                    break;

                case EditorCommand.ChangeSignature:
                    await ChangeSignatureAsync();
                    break;

                case EditorCommand.AddImport:
                    await AddImportAsync();
                    break;

                case EditorCommand.ExtractPartial:
                    await ExtractPartialAsync();
                    break;

                case EditorCommand.TidyImports:
                    await TidyImportsAsync();
                    break;
            }
        }
        finally
        {
            _actingEditor = null;
        }
    }

    /// <summary>
    /// Asks for a breakpoint's condition and applies it.
    ///
    /// The breakpoint is created if the line has none: asking for a condition
    /// on a line without one plainly means wanting both.
    /// </summary>
    private async Task EditBreakpointConditionAsync(string filePath, int line)
    {
        var existing = _debug.BreakpointsIn(filePath).FirstOrDefault(b => b.Line == line);

        if (existing is null)
        {
            await _debug.ToggleBreakpointAsync(filePath, line);

            existing = _debug.BreakpointsIn(filePath).FirstOrDefault(b => b.Line == line);

            if (existing is null) return;
        }

        var dialog = new BreakpointConditionDialog(existing);

        await dialog.ShowDialog(this);

        if (dialog.Result is not { } updated) return;

        await _debug.SetBreakpointConditionAsync(filePath, line, updated.Condition);
        await _debug.SetBreakpointHitCountAsync(filePath, line, updated.HitCount);
    }

    /// <summary>
    /// Runs as far as a line.
    ///
    /// A breakpoint is set, the program continued, and the breakpoint removed
    /// again unless the user had one there already — which is what "run to
    /// here" means everywhere else.
    /// </summary>
    private async Task RunToLineAsync(string filePath, int line)
    {
        var alreadyThere = _debug.BreakpointsIn(filePath).Any(b => b.Line == line);

        if (!alreadyThere) await _debug.ToggleBreakpointAsync(filePath, line);

        if (_debug.IsPaused) await _debug.ContinueAsync();
        else await StartOrContinueDebuggingAsync();

        if (alreadyThere) return;

        // Removed once execution has stopped, so the temporary breakpoint does
        // not linger in the list.
        void Remove(object? sender, StackFrame frame)
        {
            _debug.Paused -= Remove;
            _ = _debug.ToggleBreakpointAsync(filePath, line);
        }

        _debug.Paused += Remove;
    }

    /// <summary>Sets or clears a breakpoint on the line the caret is in.</summary>
    private async Task ToggleBreakpointAtCaretAsync()
    {
        if (CurrentEditor() is not { } editor) return;
        if (ActingDocument is not { } document) return;

        await _debug.ToggleBreakpointAsync(document.FilePath, editor.TextArea.Caret.Line);
    }

    private async Task StopDebuggingAsync()
    {
        // Taken before the session is stopped: its end clears the field, and the program would be left running.
        var program = _debuggedProgram;
        var detaching = _debug.DetachesOnStop;

        // A test being debugged is ended with its session, before the session is: its run must not start another host.
        CancelDebuggedTestRun();

        await _debug.StopAsync();

        if (detaching) ReportDetached();

        // Detached from the debugger, a program started in the terminal would go on running there.
        program?.Stop();
        StopDebuggedProgram();

        OnDebuggerResumed();

        // The banner and the greyed buttons are read from the session, and
        // stopping never told them: the strip stayed up over a session that
        // had already ended, which is worse than never having shown one.
        _debugTarget = null;
        ShowDebugState();

        // Stopping a real session never raises Exited (the adapter is just
        // disconnected, not told to say goodbye), so the debug layout has to
        // be taken down from here rather than from that event.
        _factory.ExitDebugLayout();
    }

    /// <summary>Builds the test window and connects it to the runner.</summary>
    private void BuildTestPanel()
    {
        _tests = new TestExplorerPanel();

        _tests.RunRequested += (_, scope) => Guarded.Run(
            () => RunTestsAsync(scope),
            ViewModel.WriteOutput, "ide");

        _tests.DebugRequested += (_, _) => Guarded.Run(
            () => DebugSelectedTestAsync(),
            ViewModel.WriteOutput, "ide");

        _tests.FailureActivated += (_, result) => Guarded.Run(
            async () =>
            {
                if (result.FilePath is { Length: > 0 } path)
                    await OpenAtAsync(path, result.Line, 1);
            },
            ViewModel.WriteOutput, "ide");

        _tests.RefreshRequested += (_, _) => Guarded.Run(
            () => DiscoverTestsAsync(), ViewModel.WriteOutput, "ide");

        // The same retargeting the build used: "dotnet test" builds too.
        _testService = new DotnetTestService(ViewModel.BuildGate);
        _testService.Compatibility = ViewModel.Compatibility;
        ViewModel.WatchTestService(_testService);
        ViewModel.IsDebuggingProbe = () => _debug.IsRunning;
        _testService.OutputReceived += (_, text) => ViewModel.WriteOutput(text);

        _contents[_factory.Tests] = _tests;

        // Subscribed only now: a subscription replays the last successful build
        // at once, and the discovery it starts needs the service assigned above.
        // A build of a test project changes what it declares, so its tests are
        // discovered again; the other builds leave the window alone.
        _ = ViewModel.SubscribeToSuccessfulBuilds((project, _, _) =>
        {
            if (TestProjectDetector.IsTestProject(project))
                Guarded.Run(() => DiscoverTestsAsync(), ViewModel.WriteOutput, "ide");
        });

        // Discovering on open means the window has something in it before the
        // user asks, which is what makes it worth opening.
        ViewModel.PropertyChanged += (_, e) => Guarded.Run(
            async () =>
            {
                if (e.PropertyName != nameof(ViewModel.SolutionPath)) return;

                // A run or discovery of the previous solution would otherwise go
                // on, and its results land in the window of the new one. The
                // discovery is cancelled and made stale, so its result is dropped.
                _discovery.Cancel();
                _testService.StopAll();

                // The runnable projects are not known until a solution is open,
                // so the toolbar is built again with them.
                BuildToolbar();
                RestoreStartupProject();

                await DiscoverTestsAsync();
            },
            ViewModel.WriteOutput, "ide");
    }

    /// <summary>
    /// Finds the tests of the solution.
    ///
    /// Test projects are recognised by referencing the test SDK: a name ending
    /// in "Tests" is a convention, not a fact, and running discovery over
    /// every project would be slow and mostly fruitless.
    /// </summary>
    private async Task DiscoverTestsAsync()
    {
        if (_tests is null || ViewModel.SolutionPath is not { Length: > 0 } solution) return;

        var directory = Path.GetDirectoryName(Path.GetFullPath(solution));
        if (directory is null) return;

        // Two discoveries can overlap (a build and Refresh, say). The newer one
        // cancels the older, which would otherwise run "dotnet test --list-tests"
        // for every project for nothing, and only the latest may replace the window.
        var run = _discovery.Begin();
        var panel = _tests;

        try
        {
            var found = await TestDiscovery.DiscoverFolderAsync(
                directory, _testService, ViewModel.WriteOutput, run.Token).ConfigureAwait(true);

            if (_discovery.IsCurrent(run)) panel.ShowDiscovered(found);
        }
        catch (OperationCanceledException) when (!_discovery.IsCurrent(run))
        {
            // Superseded, or the solution closed meanwhile: nothing to show.
        }
    }

    /// <summary>The discovery whose result is still wanted.</summary>
    private readonly LatestDiscovery _discovery = new();

    /// <summary>Runs the tests the user asked for.</summary>
    private async Task RunTestsAsync(TestExplorerPanel.RunScope scope)
    {
        if (_tests is null) return;

        // Tests run against what is on disk, same as a build: an edit left
        // unsaved in a tab would otherwise be tested as it last was saved,
        // silently.
        await ViewModel.SaveAllAsync();

        var chosen = scope switch
        {
            TestExplorerPanel.RunScope.All => _tests.AllTests,
            TestExplorerPanel.RunScope.Failed => _tests.FailedTests,
            TestExplorerPanel.RunScope.Selected => _tests.SelectedTests,
            _ => _tests.SelectedTests
        };

        if (chosen.Count == 0)
        {
            ViewModel.WriteOutput("[test] " + Localizer.Get(StringKeys.TestNothingToRun));
            return;
        }

        _tests.MarkRunning(chosen);
        _testRunInProgress = true;
        _toolbar?.RefreshAvailability();

        var results = new List<TestResult>();

        try
        {
            // A run is per project, so tests spread across projects mean one
            // run each; the results are gathered before the window is updated.
            foreach (var byProject in chosen.GroupBy(t => t.ProjectPath, StringComparer.Ordinal))
            {
                var filter = scope == TestExplorerPanel.RunScope.All
                    ? null
                    : DotnetTestService.FilterFor(byProject.Select(t => t.FullyQualifiedName));

                try
                {
                    results.AddRange(await _testService
                        .RunAsync(byProject.Key, filter)
                        .ConfigureAwait(true));
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException)
                {
                    ViewModel.WriteOutput($"[test] {ex.Message}");
                }
                catch (OperationCanceledException)
                {
                    // Stopped by the user, or the window closed: the runs not yet
                    // started are not started. The rows still have to leave their
                    // "running" state, which ShowResults below does.
                    break;
                }
            }
        }
        finally
        {
            _testRunInProgress = false;
        }

        _tests.ShowResults(results);
        _toolbar?.RefreshAvailability();
    }

    /// <summary>Builds the assistant panel; the controller owns everything it does.</summary>
    private void BuildAssistantPanel()
    {
        _assistant = new AiChatPanel();
        _assistant.SettingsRequested += (_, _) => Guarded.Run(
            ShowSettingsAsync, ViewModel.WriteOutput, "ide");

        _assistantController = new AiAssistantController(
            _assistant, ViewModel, () => _settingsStore.Load().Ai, _apiKeys,
            CurrentEditor, ShowSmartTagDocumentTabs,
            async preview =>
            {
                var dialog = new RefactoringPreviewDialog(preview);
                await dialog.ShowDialog(this);
                return dialog.Accepted;
            },
            _aiServices?.BackendFactory);

        _contents[_factory.Assistant] = _assistant;

        // The panel describes the vendor and model it was built with; a later
        // settings push that leaves them alone does not need to describe them again.
        var assistant = _settingsStore.Load().Ai;
        _shownAssistant = (assistant.Vendor, assistant.Model);
    }

    /// <summary>Builds the source control panels and connects them to git.</summary>
    private void BuildGitPanels()
    {
        _gitChanges = new GitChangesPanel();

        _gitChanges.StageRequested += (_, change) => Guarded.Run(
            () => RunGitAsync(git => git.StageAsync([change.Path])),
            ViewModel.WriteOutput, "ide");

        _gitChanges.UnstageRequested += (_, change) => Guarded.Run(
            () => RunGitAsync(git => git.UnstageAsync([change.Path])),
            ViewModel.WriteOutput, "ide");

        _gitChanges.StageAllRequested += (_, _) => Guarded.Run(
            async () =>
            {
                // The paths are read from what the panel is showing rather
                // than passing "." to git: a stage-all that reaches files the
                // user cannot see in the list is a stage-all that surprises.
                var paths = _gitChanges.Unstaged.Select(r => r.Change.Path).ToList();

                if (paths.Count > 0
                    && await RunGitAsync(git => git.StageAsync(paths)))
                    await RefreshGitAsync();
            },
            ViewModel.WriteOutput, "ide");

        _gitChanges.UnstageAllRequested += (_, _) => Guarded.Run(
            async () =>
            {
                var paths = _gitChanges.Staged.Select(r => r.Change.Path).ToList();

                if (paths.Count > 0
                    && await RunGitAsync(git => git.UnstageAsync(paths)))
                    await RefreshGitAsync();
            },
            ViewModel.WriteOutput, "ide");

        _gitChanges.RemoteRequested += (_, command) => Guarded.Run(
            async () =>
            {
                if (ViewModel.Repository is not { } git) return;

                try
                {
                    var message = command == GitChangesPanel.RemoteCommand.Pull
                        ? await git.PullAsync().ConfigureAwait(true)
                        : await git.PushAsync().ConfigureAwait(true);

                    // What git printed, in the output pane. These commands
                    // report on standard error even when they succeed, and
                    // swallowing that leaves a push that did nothing looking
                    // exactly like one that worked.
                    if (message.Trim().Length > 0) ViewModel.WriteOutput($"[git] {message.Trim()}");
                }
                catch (Exception ex) when (ex is InvalidOperationException or IOException)
                {
                    ViewModel.WriteOutput($"[git] {ex.Message}");
                }

                await RefreshGitAsync();
            },
            ViewModel.WriteOutput, "ide");

        _gitChanges.CommitRequested += (_, request) => Guarded.Run(
            async () =>
            {
                if (await RunGitAsync(git => git.CommitAsync(request.Message, request.Amend)))
                {
                    _gitChanges.ClearMessage();
                    await RefreshGitAsync();
                }
            },
            ViewModel.WriteOutput, "ide");

        // Amending usually means correcting the previous message, so it is
        // loaded rather than left for the user to retype.
        _gitChanges.AmendRequested += (_, _) => Guarded.Run(
            async () =>
            {
                if (ViewModel.Repository is not { } git) return;

                try
                {
                    if (await git.GetLastCommitMessageAsync().ConfigureAwait(true) is { } message)
                        _gitChanges.CommitMessage = message;
                }
                catch (Exception ex) when (ex is InvalidOperationException or IOException)
                {
                    ViewModel.WriteOutput($"[git] {ex.Message}");
                }
            },
            ViewModel.WriteOutput, "ide");

        _contents[_factory.GitChanges] = _gitChanges;

        // A folder that is not a repository offers the command that starts one.
        _gitChanges.InitializeRequested += (_, _) => Guarded.Run(
            StartRepositoryAsync, ViewModel.WriteOutput, "git");

        _gitChanges.DiffRequested += (_, change) => Guarded.Run(
            () => ShowDiffAsync(change),
            ViewModel.WriteOutput, "ide");

        _gitHistory = new GitHistoryPanel();

        // Picking a commit used to do nothing at all: the event was raised
        // and nobody was listening.
        _gitHistory.CommitSelected += (_, commit) => Guarded.Run(
            () => ShowCommitDiffAsync(commit), ViewModel.WriteOutput, "git");

        _contents[_factory.GitHistory] = _gitHistory;

        _diff = new DiffView();
        _contents[_factory.GitDiff] = _diff;

        _branches = new BranchPanel();

        _branches.CreateRequested += (_, name) => Guarded.Run(
            () => RunGitAsync(git => git.CreateBranchAsync(name)),
            ViewModel.WriteOutput, "ide");

        _branches.CheckoutRequested += (_, branch) => Guarded.Run(
            () => RunGitAsync(git => git.CheckoutAsync(branch.Name)),
            ViewModel.WriteOutput, "ide");

        _branches.MergeRequested += (_, branch) => Guarded.Run(
            () => RunGitAsync(git => git.MergeAsync(branch.Name)),
            ViewModel.WriteOutput, "ide");

        _branches.DeleteRequested += (_, branch) => Guarded.Run(
            () => RunGitAsync(git => git.DeleteBranchAsync(branch.Name)),
            ViewModel.WriteOutput, "ide");

        _branches.FetchRequested += (_, _) => Guarded.Run(
            () => RunRemoteGitAsync(git => git.FetchAsync()),
            ViewModel.WriteOutput, "ide");
        _branches.PullRequested += (_, _) => Guarded.Run(
            () => RunRemoteGitAsync(git => git.PullAsync()),
            ViewModel.WriteOutput, "ide");
        _branches.PushRequested += (_, _) => Guarded.Run(
            () => RunRemoteGitAsync(git => git.PushAsync()),
            ViewModel.WriteOutput, "ide");

        _contents[_factory.GitBranches] = _branches;

        _branches.InitializeRequested += (_, _) => Guarded.Run(
            StartRepositoryAsync, ViewModel.WriteOutput, "git");

        ViewModel.RepositoryChanged += (_, _) => Guarded.Run(
            () =>
            {
                // Raised when a repository is found and when one is gone: a
                // solution with none must not keep showing the last one's.
                ShowNoRepositoryWhenThereIsNone();
                return RefreshGitAsync();
            },
            ViewModel.WriteOutput, "ide");

        // A file just saved can be a file git has not seen yet.
        ViewModel.DocumentSaved += (_, _) => RefreshGitAfterSave();

        WireNoRepositoryState();

    }

    /// <summary>
    /// Runs a git operation, then refreshes what the panels show.
    ///
    /// Failures are reported to the output panel rather than thrown: a refused
    /// commit or a conflicted merge is something the user needs to read, not a
    /// crash.
    /// </summary>
    private async Task<bool> RunGitAsync(Func<ISourceControlService, Task> operation)
    {
        if (ViewModel.Repository is not { } git) return false;

        try
        {
            await operation(git).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            ViewModel.WriteOutput($"[git] {ex.Message}");
            return false;
        }

        await ViewModel.RefreshRepositoryAsync();
        return true;
    }

    /// <summary>
    /// Runs an operation that talks to a remote, reporting what it said.
    ///
    /// These print progress even when they succeed, and the user wants to read
    /// it: "Everything up-to-date" is an answer, not silence.
    /// </summary>
    private async Task RunRemoteGitAsync(Func<ISourceControlService, Task<string>> operation)
    {
        if (ViewModel.Repository is not { } git) return;

        try
        {
            ViewModel.WriteOutput($"[git] {await operation(git).ConfigureAwait(true)}");
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            ViewModel.WriteOutput($"[git] {ex.Message}");
            return;
        }

        await ViewModel.RefreshRepositoryAsync();
    }

    /// <summary>
    /// Shows what a commit changed, and brings the diff to the front.
    /// </summary>
    private async Task ShowCommitDiffAsync(CommitInfo commit)
    {
        if (ViewModel.Repository is not Basalt.Workspace.GitSourceControlService git
            || _diff is null) return;

        var text = await git.GetCommitDiffAsync(commit.Sha).ConfigureAwait(true);

        _diff.Show(text.Length > 0
            ? text
            : $"{commit.Sha[..Math.Min(8, commit.Sha.Length)]} changed nothing.");

        if (_factory.BottomArea is not null)
            _factory.ShowTool(_factory.GitDiff, _factory.BottomArea);
    }

    /// <summary>Shows what changed in a file, and brings the diff to the front.</summary>
    private async Task ShowDiffAsync(FileChange change)
    {
        if (ViewModel.Repository is not { } git || _diff is null) return;

        try
        {
            _diff.Show(await git
                .GetDiffAsync(change.Path, change.Staged)
                .ConfigureAwait(true));
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            ViewModel.WriteOutput($"[git] {ex.Message}");
            return;
        }

        if (_factory.BottomArea is not null)
            _factory.ShowTool(_factory.GitDiff, _factory.BottomArea);
    }

    /// <summary>Re-reads the working tree and the history into the panels.</summary>
    private async Task RefreshGitAsync()
    {
        if (ViewModel.Repository is not { } git) return;

        try
        {
            if (_gitChanges is not null)
            {
                var status = await git.GetStatusAsync().ConfigureAwait(true);

                // Counted against what was last fetched, so this asks git
                // nothing over the network and can be read on every refresh.
                var upstream = await git.GetUpstreamStateAsync().ConfigureAwait(true);

                _gitChanges.Show(ViewModel.CurrentBranch, status, upstream);
            }

            if (_gitHistory is not null)
            {
                // Enough commits to show how the branches relate without
                // reading a history of unbounded length at every refresh.
                var log = await git.GetLogAsync(200).ConfigureAwait(true);
                _gitHistory.Show(log);
            }

            _branches?.Show(await git.GetBranchesAsync().ConfigureAwait(true));
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            ViewModel.WriteOutput($"[git] {ex.Message}");
        }
    }

    /// <summary>Lists everywhere the symbol under the caret is used.</summary>
    private async Task FindReferencesAsync()
    {
        if (CurrentEditor() is not { } editor) return;
        if (ActingDocument is not { } document) return;
        if (_references is null || _factory.BottomArea is null) return;

        var locations = await ViewModel
            .FindReferencesAsync(document.FilePath, editor.Text, editor.CaretOffset)
            .ConfigureAwait(true);

        var word = WordAt(editor.Text, editor.CaretOffset);

        await _references.ShowAsync(word, locations);
        _factory.ShowTool(_factory.References, _factory.BottomArea);
    }

    /// <summary>The identifier the caret sits in, used to label results.</summary>
    private static string WordAt(string text, int caret)
    {
        var position = Math.Clamp(caret, 0, text.Length);

        var start = position;
        while (start > 0 && (char.IsLetterOrDigit(text[start - 1]) || text[start - 1] == '_'))
            start--;

        var end = position;
        while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] == '_'))
            end++;

        return end > start ? text[start..end] : "";
    }

    /// <summary>Offers the symbols of the open document to jump to.</summary>
    private async Task GoToSymbolInFileAsync()
    {
        if (ViewModel.ActiveDocument is not { OpenInDesigner: false } document) return;

        var symbols = await ViewModel
            .GetDocumentSymbolsAsync(document.FilePath, document.Text)
            .ConfigureAwait(true);

        var choices = Flatten(symbols, document.FilePath).ToList();

        var dialog = new GoToSymbolDialog(choices, Localizer.Get(StringKeys.MenuNavigateGoToFileSymbol));
        var chosen = await dialog.ShowDialog<SymbolChoice?>(this);

        if (chosen is not null)
        {
            JumpWithinDocument(chosen.Line);
        }
    }

    private static IEnumerable<SymbolChoice> Flatten(
        IReadOnlyList<Basalt.Extensibility.DocumentSymbol> symbols, string filePath)
    {
        foreach (var symbol in symbols)
        {
            yield return new SymbolChoice(
                symbol.Name, symbol.Kind, filePath, symbol.Range.Start.Line);

            foreach (var child in Flatten(symbol.Children, filePath)) yield return child;
        }
    }

    /// <summary>Offers symbols from anywhere in the solution.</summary>
    private async Task GoToSymbolInSolutionAsync()
    {
        var dialog = new GoToSymbolDialog(
            async query =>
            {
                // The names come from the language service: a location alone
                // carries no name, and offering the file name in its place
                // made every symbol search come up empty.
                var found = await ViewModel.SearchSymbolDetailsAsync(query).ConfigureAwait(true);

                return found
                    .Select(symbol => new SymbolChoice(
                        symbol.Name,
                        symbol.Kind,
                        symbol.Location.FilePath,
                        symbol.Location.Range.Start.Line))
                    .ToList();
            },
            Localizer.Get(StringKeys.MenuNavigateGoToSolutionSymbol));

        var chosen = await dialog.ShowDialog<SymbolChoice?>(this);

        if (chosen is not null)
        {
            await JumpToAsync(chosen.FilePath, chosen.Line, 1);
        }
    }

    private async Task OpenLocationAsync(Basalt.Extensibility.SourceLocation location)
    {
        await JumpToAsync(location.FilePath, location.Range.Start.Line, location.Range.Start.Column);
    }

    /// <summary>Opens a file and puts the caret on a line.</summary>
    private async Task OpenAtAsync(string filePath, int line, int column)
    {
        if (!File.Exists(filePath)) return;

        await ViewModel.OpenFileAsync(filePath);
        if (ViewModel.ActiveDocument is not { } opened) return;

        // The editor is created by the document change, so moving the caret
        // waits until it exists: a single posted GoToLine ran before it did and
        // left the caret on line 1 (Test Explorer, Object Browser, breakpoints).
        Dispatcher.UIThread.Post(
            () => GoToLineWhenReady(opened, line, column), DispatcherPriority.Background);
    }

    private void GoToLine(int line, int column = 1)
    {
        if (CurrentEditor() is not { } editor) return;
        if (line < 1 || line > editor.Document.LineCount) return;

        var documentLine = editor.Document.GetLineByNumber(line);
        editor.CaretOffset = Math.Clamp(
            documentLine.Offset + column - 1, documentLine.Offset, documentLine.EndOffset);

        editor.ScrollToLine(line);
        editor.TextArea.Focus();
    }

    /// <summary>
    /// The text editor of the document being worked in.
    ///
    /// The active one, not simply the first: this used to take whatever came
    /// first out of the content dictionary, so with more than one file open
    /// every refactoring read the caret from the wrong document — and did
    /// nothing, or something surprising, without saying why.
    /// </summary>
    private AvaloniaEdit.TextEditor? CurrentEditor()
    {
        // A context-menu command acts on the editor it was opened from, which
        // is not always the active document: a right click does not activate.
        if (_actingEditor is { } acting && InnerEditor(acting) is { } inner)
            return inner;

        if (ViewModel.ActiveDocument is { } active
            && EditorFor(active) is { } editorForActive)
            return editorForActive;

        // No active document, or it has no editor yet: the only editor open,
        // when there is exactly one, is unambiguous.
        var editors = _contents.Values.OfType<CodeEditor>().ToList();

        return editors.Count == 1 ? InnerEditor(editors[0]) : null;
    }

    /// <summary>
    /// Comments the selected lines out, or brings them back.
    ///
    /// Whole lines rather than a selection inside one: commenting half a line
    /// leaves the other half as code, which never reads as what was meant.
    /// </summary>
    private void ToggleComment()
    {
        if (CurrentEditor() is not { } editor) return;
        if (ActingDocument is not { } document) return;

        var prefix = document.Language == SourceLanguage.VisualBasic ? "'" : "//";

        var first = editor.Document.GetLineByOffset(editor.SelectionStart);

        var last = first;

        if (editor.SelectionLength > 0)
        {
            var endOffset = editor.SelectionStart + editor.SelectionLength;
            last = editor.Document.GetLineByOffset(endOffset);

            // Selecting whole lines by dragging or Shift+Down lands the
            // selection's end at the very start of the next line: nothing on
            // that line was actually selected, so it must not be commented
            // along with the lines that were, as Visual Studio does not.
            if (last.Offset == endOffset && last.PreviousLine is { } previous &&
                previous.LineNumber >= first.LineNumber)
            {
                last = previous;
            }
        }

        var lines = new List<AvaloniaEdit.Document.DocumentLine>();

        for (var line = first; line is not null && line.LineNumber <= last.LineNumber;
             line = line.NextLine)
            lines.Add(line);

        // Uncommenting only when every line carries the prefix: a mixed
        // selection is being commented, not uncommented.
        var allCommented = lines
            .Where(l => editor.Document.GetText(l).Trim().Length > 0)
            .All(l => editor.Document.GetText(l).TrimStart()
                     .StartsWith(prefix, StringComparison.Ordinal));

        editor.Document.BeginUpdate();

        try
        {
            // Backwards, so an edit does not move the lines still to come.
            for (var i = lines.Count - 1; i >= 0; i--)
            {
                var line = lines[i];
                var text = editor.Document.GetText(line);

                if (text.Trim().Length == 0) continue;

                var indent = text.Length - text.TrimStart().Length;

                if (allCommented)
                {
                    var at = line.Offset + indent;

                    editor.Document.Remove(at, prefix.Length);
                }
                else
                {
                    editor.Document.Insert(line.Offset + indent, prefix);
                }
            }
        }
        finally
        {
            editor.Document.EndUpdate();
        }
    }

    /// <summary>
    /// Describes the symbol at the caret, without reaching for the pointer.
    /// </summary>
    private async Task ShowQuickInfoAtCaretAsync()
    {
        if (CurrentCodeEditor() is not { } editor) return;

        if (!await editor.ShowHoverAtCaretAsync())
            ViewModel.StatusMessage = Localizer.Get(StringKeys.StatusNothingToDescribe);
    }

    /// <summary>Tidies just the selected lines.</summary>
    private async Task FormatSelectionAsync()
    {
        if (CurrentCodeEditor() is not { } editor) return;

        await editor.FormatSelectionAsync();
    }

    /// <summary>Asks for a line number and goes there.</summary>
    private async Task AskAndGoToLineAsync()
    {
        if (CurrentEditor() is not { } editor) return;

        var line = await AskForNumberAsync(
            Localizer.Get(StringKeys.GoToLineTitle), Localizer.Get(StringKeys.GoToLinePrompt), editor.TextArea.Caret.Line);

        if (line is { } wanted)
            JumpWithinDocument(Math.Clamp(wanted, 1, editor.Document.LineCount));
    }

    /// <summary>
    /// The document a command should act on.
    ///
    /// The one behind the editor the menu was opened from, when there is one:
    /// taking the caret from that editor and the path from the active
    /// document would rename in the wrong file, which is worse than doing
    /// nothing.
    /// </summary>
    private EditorDocumentViewModel? ActingDocument =>
        _actingEditor?.Document ?? ViewModel.ActiveDocument;

    /// <summary>
    /// The editor a context-menu command is acting on, while it acts.
    ///
    /// Null the rest of the time, when the active document decides.
    /// </summary>
    private CodeEditor? _actingEditor;

    /// <summary>
    /// The code editor of the active document, folding and all.
    ///
    /// Unlike CurrentEditor, which gives the inner text control, this is the
    /// wrapper that owns the fold marks.
    /// </summary>
    private CodeEditor? CurrentCodeEditor()
    {
        if (_actingEditor is { } acting) return acting;

        if (ViewModel.ActiveDocument is not { } active) return null;

        foreach (var (dockable, content) in _contents)
        {
            if (dockable is not IdeDocument ide || !ReferenceEquals(ide.Document, active))
                continue;

            return content switch
            {
                CodeEditor editor => editor,
                DesignerHost host => host.TextView as CodeEditor,
                DockPanel panel => panel.Children.OfType<CodeEditor>().FirstOrDefault(),
                _ => null
            };
        }

        return null;
    }

    /// <summary>The editor showing a document, if it is open in one.</summary>
    private AvaloniaEdit.TextEditor? EditorFor(ViewModels.EditorDocumentViewModel document)
    {
        foreach (var (dockable, content) in _contents)
        {
            if (dockable is not IdeDocument ide || !ReferenceEquals(ide.Document, document))
                continue;

            if (content is CodeEditor editor) return InnerEditor(editor);
        }

        return null;
    }

    private static AvaloniaEdit.TextEditor? InnerEditor(CodeEditor editor) =>
        editor.GetVisualDescendants().OfType<AvaloniaEdit.TextEditor>().FirstOrDefault();

    private void RecordCurrentPosition()
    {
        if (CurrentEditor() is not { } editor) return;
        if (ActingDocument is not { } document) return;

        var line = editor.Document.GetLineByOffset(
            Math.Clamp(editor.CaretOffset, 0, editor.Document.TextLength)).LineNumber;

        ViewModel.History.Record(new NavigationPoint(document.FilePath, editor.CaretOffset, line));
    }

    private async Task NavigateAsync(NavigationPoint? point)
    {
        if (point is not { } target) return;

        await ViewModel.OpenFileAsync(target.FilePath);
        if (ViewModel.ActiveDocument is not { } opened) return;

        // A reopened tab gets its editor from a later layout pass, so the caret
        // waits for it rather than being placed once and dropped.
        Dispatcher.UIThread.Post(
            () => PlaceCaretWhenReady(opened, target), DispatcherPriority.Background);
    }

    /// <summary>
    /// Ctrl+F and Ctrl+H act on the editor in front, with its find bar. With no
    /// editor there is nothing to search in place, so the Search panel opens.
    /// </summary>
    private void ShowFind(bool replace)
    {
        if (!EditorFindBar.OpenFor(CurrentEditor(), replace)) ShowSearch();
    }

    /// <summary>Brings up the search panel, ready for a term.</summary>
    private void ShowSearch()
    {
        if (_search is null || _factory.BottomArea is null) return;

        _search.SearchRoot = ViewModel.SolutionPath is { } path
            ? Path.GetDirectoryName(Path.GetFullPath(path))
            : null;
        _search.ProjectRoot = ViewModel.ActiveDocument is { } active
            && Basalt.Workspace.ExplorerFileOperations.ProjectContaining(active.FilePath) is { } owner
            ? Path.GetDirectoryName(owner)
            : null;

        _factory.ShowTool(_factory.Search, _factory.BottomArea);

        Dispatcher.UIThread.Post(
            () => _search.FocusSearchBox(), DispatcherPriority.Background);
    }

    /// <summary>Opens the file a problem points at.</summary>
    /// <remarks>
    /// Guarded rather than "async void": anything thrown while opening the
    /// file reached the runtime from there and took the application down with
    /// it, and opening a file does a great deal — reads it, rebuilds the
    /// Recent list, and on macOS the menu bar with it.
    /// </remarks>
    private void OpenDiagnostic(IdeDiagnostic diagnostic)
    {
        if (ProblemNavigation.TargetOf(diagnostic) is not { } target) return;

        Guarded.Run(
            async () =>
            {
                await ViewModel.OpenFileAsync(target.Path);

                // A project-level diagnostic has no line to go to.
                if (target.Line <= 0 || ViewModel.ActiveDocument is not { } opened) return;

                // The editor is created by the document change, so moving the
                // caret waits until after that has happened.
                Dispatcher.UIThread.Post(
                    () => GoToLineWhenReady(opened, target.Line, target.Column),
                    DispatcherPriority.Background);
            },
            ViewModel.WriteOutput, "ide");
    }

    /// <summary>
    /// Builds the menu and installs it where the platform expects it:
    /// in the system menu bar on macOS, inside the window elsewhere.
    /// </summary>
    private void InstallMenu(MainWindowViewModel viewModel)
    {
        var entries = BuildMenuEntries(viewModel);

        if (!IdeMenu.UsesSystemMenuBar)
        {
            WindowMenu.ItemsSource = IdeMenu.BuildManaged(entries);
            return;
        }

        WindowMenu.IsVisible = false;

        var rebuilt = IdeMenu.BuildNative(entries);

        // The menu already installed is refilled rather than replaced.
        //
        // On macOS the menu bar belongs to the operating system, and Avalonia
        // hands it the NativeMenu it was given. Setting a different instance
        // while that one is being pushed across kills the application:
        // "The menu being updated does not match". Opening a file rebuilds
        // the Recent list, and opening one from the Problems panel does it
        // from inside a menu update, which is exactly when the two collide.
        //
        // Refilling the same instance means the object the platform holds
        // never changes, so there is nothing for it to disagree about.
        if (NativeMenu.GetMenu(this) is { } installed)
        {
            installed.Items.Clear();

            foreach (var item in rebuilt.Items.ToList())
            {
                // Detached first: an item still belonging to the menu it was
                // built in cannot be added to another, and the rebuilt menu
                // is thrown away in a moment anyway.
                rebuilt.Items.Remove(item);
                installed.Items.Add(item);
            }

            return;
        }

        NativeMenu.SetMenu(this, rebuilt);
    }

    /// <summary>
    /// The entries under Recent Solutions or Recent Files.
    ///
    /// Only what is still on disk: an entry that has been moved or deleted
    /// would open onto an error, and offering it is worse than forgetting it.
    /// </summary>
    private IReadOnlyList<MenuEntry> RecentEntries(bool isSolutions)
    {
        var recent = _settingsStore.Load().Recent;

        var paths = isSolutions ? recent.ExistingSolutions() : recent.ExistingFiles();

        if (paths.Count == 0)
            return [new(Localizer.Get(StringKeys.MenuFileRecentNone)) { IsEnabled = false }];

        var entries = new List<MenuEntry>();

        foreach (var path in paths)
        {
            var target = path;

            entries.Add(new(
                Path.GetFileName(target),
                Action: () => Guarded.Run(
                    () => isSolutions
                        ? OpenSolutionAskingToSaveAsync(target)
                        : ViewModel.OpenFileAsync(target),
                    ViewModel.WriteOutput, "ide"))
            {
                // The folder as well: two projects called Index.vbhtml are
                // told apart by where they are, not by their name.
                ToolTip = target
            });
        }

        entries.Add(MenuEntry.Separator);
        entries.Add(new(Localizer.Get(StringKeys.MenuFileRecentClear), Action: () =>
        {
            var settings = _settingsStore.Load();

            if (isSolutions) settings.Recent.Solutions.Clear();
            else settings.Recent.Files.Clear();

            _settingsStore.Save(settings);

            InstallMenu(ViewModel);
        }));

        return entries;
    }

    /// <summary>Shows the starting banner, as pressing Start does.</summary>
    internal void ShowStartingBannerForTests(string target)
    {
        _debugTarget = target;
        ShowStartingBanner();
    }

    /// <summary>Stops debugging, as the Stop button does. For tests.</summary>
    internal Task StopDebuggingForTests() => StopDebuggingAsync();

    /// <summary>Settles every part that shows the debugging state.</summary>
    internal void ShowDebugStateForTests() => ShowDebugState();

    internal IReadOnlyList<MenuEntry> MenuEntriesForTests() => BuildMenuEntries(ViewModel);

    /// <summary>Rebuilds the menu, as opening a file does.</summary>
    internal void RebuildMenuForTests() => InstallMenu(ViewModel);

    /// <summary>The editor a refactoring would act on.</summary>
    internal AvaloniaEdit.TextEditor? CurrentEditorForTests() => CurrentEditor();

    /// <summary>Adds a command as a plugin would, through the same host.</summary>
    internal void AddPluginCommandForTests(string id, string title, Action invoke) =>
        new ShellPluginHost(this).AddCommand(id, title, invoke);

    /// <summary>Applies settings as saving them in the Settings window does.</summary>
    internal void ApplySettingsForTests(IdeSettings settings) => ApplySettings(settings);

    /// <summary>The code editor showing a file, for the tests.</summary>
    internal CodeEditor? CodeEditorForTests(string filePath) => CodeEditorFor(filePath);

    /// <summary>
    /// The code editor showing an open file, built on demand if the document has
    /// not been shown yet. Null when the file is not open as code. The Search
    /// panel reads open files through it, so it is production code.
    /// </summary>
    internal CodeEditor? CodeEditorFor(string filePath)
    {
        // Built on demand: a document that has never been shown has no
        // content yet, so it is asked for the way Dock asks for it.
        foreach (var (document, dockable) in _documents)
        {
            if (!string.Equals(document.FilePath, filePath, StringComparison.Ordinal))
                continue;

            return ContentFor(dockable) switch
            {
                DesignerHost host => host.TextView as CodeEditor,
                CodeEditor editor => editor,
                _ => null
            };
        }

        return _contents.Values.OfType<CodeEditor>()
            .FirstOrDefault(e => string.Equals(e.FilePath, filePath, StringComparison.Ordinal));
    }

    /// <summary>
    /// Which document a command opened from an editor would act on.
    /// </summary>
    internal EditorDocumentViewModel? DocumentACommandWouldActOn(CodeEditor? from)
    {
        _actingEditor = from;

        try
        {
            return ActingDocument;
        }
        finally
        {
            _actingEditor = null;
        }
    }

    private IReadOnlyList<MenuEntry> BuildMenuEntries(MainWindowViewModel vm) =>
    [
        new(Localizer.Get(StringKeys.MenuFile), Children:
        [
            new(Localizer.Get(StringKeys.MenuFileNewSolution),
                Action: () => _ = ShowNewSolutionDialogAsync(),
                Gesture: Shortcut(IdeCommands.FileNewSolution)) { Icon = IconKind.New },
            new(Localizer.Get(StringKeys.MenuFileOpenSolution),
                Action: () => _ = ShowOpenSolutionDialogAsync(),
                Gesture: Shortcut(IdeCommands.FileOpenSolution)) { Icon = IconKind.Open },
            MenuEntry.Separator,
            new(Localizer.Get(StringKeys.MenuFileRecentSolutions),
                Children: RecentEntries(isSolutions: true)) { Icon = IconKind.Solution },
            new(Localizer.Get(StringKeys.MenuFileRecentFiles),
                Children: RecentEntries(isSolutions: false)) { Icon = IconKind.History },
            MenuEntry.Separator,
            new(Localizer.Get(StringKeys.MenuFileSave), vm.SaveCommand,
                Gesture: Shortcut(IdeCommands.FileSave)) { Icon = IconKind.Save },
            MenuEntry.Separator,
            new(Localizer.Get(StringKeys.MenuFileMakeExecutable),
                Action: RunMakeExecutable) { Icon = IconKind.Publish },
            MenuEntry.Separator,
            new(Localizer.Get(StringKeys.MenuFileExit), Action: Close) { Icon = IconKind.Exit }
        ]),
        new(Localizer.Get(StringKeys.MenuEdit), Children:
        [
            // Through the command, not the view model's: undo belongs to the
            // designer in front, or else to the code editor.
            new(Localizer.Get(StringKeys.MenuEditUndo),
                Action: () => _ = RunCommandAsync(IdeCommands.EditUndo),
                Gesture: Shortcut(IdeCommands.EditUndo)) { Icon = IconKind.Undo },
            new(Localizer.Get(StringKeys.MenuEditRedo),
                Action: () => _ = RunCommandAsync(IdeCommands.EditRedo),
                Gesture: Shortcut(IdeCommands.EditRedo)) { Icon = IconKind.Redo },
            MenuEntry.Separator,
            // Cut, Copy and Paste reach the designer in front, or else the code editor, through the same command as their shortcuts.
            new(Localizer.Get(StringKeys.MenuEditCut),
                Action: () => _ = RunCommandAsync(IdeCommands.EditCut),
                Gesture: Shortcut(IdeCommands.EditCut)),
            new(Localizer.Get(StringKeys.MenuEditCopy),
                Action: () => _ = RunCommandAsync(IdeCommands.EditCopy),
                Gesture: Shortcut(IdeCommands.EditCopy)),
            new(Localizer.Get(StringKeys.MenuEditPaste),
                Action: () => _ = RunCommandAsync(IdeCommands.EditPaste),
                Gesture: Shortcut(IdeCommands.EditPaste)),
            // Delete in a XAML designer in front removes its selection, as the Designer menu does. Select All has no XAML
            // counterpart, and the code editor behind a XAML designer is hidden, so it does nothing there rather than
            // select text the user cannot see.
            new(Localizer.Get(StringKeys.MenuEditDelete),
                Action: () => RunDesignerCommand(WinFormsDesignerCommand.Delete, () =>
                {
                    if (DesignerInFront is { } designer) designer.RemoveSelected();
                    else DeleteInEditor();
                })),
            new(Localizer.Get(StringKeys.MenuEditSelectAll),
                Action: () => RunDesignerCommand(WinFormsDesignerCommand.SelectAll,
                    () => { if (DesignerInFront is null && CurrentEditor() is { } text) text.SelectAll(); })),
            // Its shortcut is the one the key handler answers to, Ctrl+D under the Basalt and Visual Studio schemes.
            new(Localizer.Get(StringKeys.MenuEditDuplicateLine),
                Action: () => _ = RunCommandAsync(IdeCommands.EditDuplicateLine),
                Gesture: Shortcut(IdeCommands.EditDuplicateLine)),
            MenuEntry.Separator,
            // The registry's shortcut for the scheme in force, which is what the key handler answers to.
            // No icon: the only one that fit was the hammer that means Build,
            // and formatting is not building.
            new(Localizer.Get(StringKeys.MenuEditFormatDocument), vm.FormatDocumentCommand,
                Gesture: Shortcut(IdeCommands.EditFormatDocument)),
            MenuEntry.Separator,
            new(Localizer.Get(StringKeys.MenuEditFind), Action: () => ShowFind(replace: false),
                Gesture: Shortcut(IdeCommands.EditFind)) { Icon = IconKind.Find },
            new(Localizer.Get(StringKeys.MenuEditReplace), Action: () => ShowFind(replace: true),
                Gesture: Shortcut(IdeCommands.EditReplace)) { Icon = IconKind.Replace }
        ]),
        new(Localizer.Get(StringKeys.MenuView), Children:
        [
            new(Localizer.Get(StringKeys.ToolSolutionExplorer),
                Action: () => ShowTool(_factory.SolutionExplorer)) { Icon = IconKind.Explorer },
            new(Localizer.Get(StringKeys.ToolToolbox),
                Action: () => ShowTool(_factory.Toolbox)) { Icon = IconKind.Toolbox },
            new(Localizer.Get(StringKeys.ToolProperties),
                Action: () => ShowTool(_factory.Properties)) { Icon = IconKind.Properties },
            MenuEntry.Separator,
            new(Localizer.Get(StringKeys.ToolProblems),
                Action: () => ShowTool(_factory.Problems)) { Icon = IconKind.Problems },
            new(Localizer.Get(StringKeys.ToolOutput),
                Action: () => ShowTool(_factory.Output)) { Icon = IconKind.Output },
            new(Localizer.Get(StringKeys.ToolSearch), Action: ShowSearch) { Icon = IconKind.Find },
            new(Localizer.Get(StringKeys.ToolOutline),
                Action: () => ShowTool(_factory.Outline)) { Icon = IconKind.Outline },
            new(Localizer.Get(StringKeys.ToolReferences),
                Action: () => ShowTool(_factory.References)) { Icon = IconKind.References },
            new(Localizer.Get(StringKeys.ToolObjectBrowser),
                Action: ShowObjectBrowser) { Icon = IconKind.ObjectBrowser },
            new(Localizer.Get(StringKeys.DbExplorerTitle),
                Action: () => ShowTool(_factory.Database)) { Icon = IconKind.JsonFile },
            MenuEntry.Separator,
            // The rest of these belong to the debug layout (IdeDockFactory.
            // EnterDebugLayout) and open here too, so one closed while not
            // debugging — or wanted open outside a session — is never stuck
            // unreachable.
            new(Localizer.Get(StringKeys.ToolCallStack),
                Action: () => ShowTool(_factory.CallStack)) { Icon = IconKind.CallStack },
            new(Localizer.Get(StringKeys.ToolVariables),
                Action: () => ShowTool(_factory.Variables)) { Icon = IconKind.Variables },
            new(Localizer.Get(StringKeys.ToolBreakpoints),
                Action: () => ShowTool(_factory.Breakpoints)) { Icon = IconKind.BreakpointsWindow },
            new(Localizer.Get(StringKeys.ToolWatch),
                Action: () => ShowTool(_factory.Watch)) { Icon = IconKind.Watch },
            new(Localizer.Get(StringKeys.ToolImmediate),
                Action: () => ShowTool(_factory.Immediate)) { Icon = IconKind.Immediate },
            MenuEntry.Separator,
            new(Localizer.Get(StringKeys.MenuViewNewTerminal), Action: OpenNewTerminal,
                Gesture: Shortcut(IdeCommands.ViewTerminal)) { Icon = IconKind.Terminal },
            MenuEntry.Separator,
            new(Localizer.Get(StringKeys.MenuViewResetLayout), Action: ResetLayout) { Icon = IconKind.Layout }
        ]),
        new(Localizer.Get(StringKeys.DbMenu), Children: DatabaseMenuEntries()),
        new(Localizer.Get(StringKeys.MenuNavigate), Children:
        [
            new(Localizer.Get(StringKeys.MenuNavigateGoToDefinition),
                Action: () => _ = GoToDefinitionAsync(),
                Gesture: Shortcut(IdeCommands.NavigateGoToDefinition)) { Icon = IconKind.GoToDefinition },
            new(Localizer.Get(StringKeys.MenuNavigateFindReferences),
                Action: () => _ = FindReferencesAsync(),
                Gesture: Shortcut(IdeCommands.NavigateFindReferences)) { Icon = IconKind.FindReferences },
            MenuEntry.Separator,
            new(Localizer.Get(StringKeys.MenuNavigateGoToFile),
                Action: () => _ = GoToFileAsync(),
                Gesture: Shortcut(IdeCommands.NavigateGoToFile)),
            // No gesture of its own: Ctrl+Shift+O is Go to File.
            new(Localizer.Get(StringKeys.MenuNavigateGoToFileSymbol),
                Action: () => _ = GoToSymbolInFileAsync()) { Icon = IconKind.GoToSymbol },
            new(Localizer.Get(StringKeys.MenuNavigateGoToSolutionSymbol),
                Action: () => _ = GoToSymbolInSolutionAsync(),
                Gesture: Shortcut(IdeCommands.NavigateGoToSymbol)) { Icon = IconKind.GoToSymbol },
            MenuEntry.Separator,
            new(Localizer.Get(StringKeys.MenuNavigateBack),
                Action: () => _ = NavigateAsync(ViewModel.History.GoBack()),
                Gesture: Shortcut(IdeCommands.NavigateBack)) { Icon = IconKind.Back },
            new(Localizer.Get(StringKeys.MenuNavigateForward),
                Action: () => _ = NavigateAsync(ViewModel.History.GoForward()),
                Gesture: Shortcut(IdeCommands.NavigateForward)) { Icon = IconKind.Forward }
        ]),
        new(Localizer.Get(StringKeys.MenuProject), Children:
        [
            new(Localizer.Get(StringKeys.MenuProjectAddWindow),
                Action: () => _ = ShowAddWindowDialogAsync()) { Icon = IconKind.Window },
            new(Localizer.Get(StringKeys.MenuProjectAddItem),
                Action: () => _ = AddNewItemFromMenuAsync()) { Icon = IconKind.TextFile },
            MenuEntry.Separator,
            new(Localizer.Get(StringKeys.MenuProjectReferences),
                Action: () => _ = ShowReferencesDialogAsync()) { Icon = IconKind.AddReference },
            MenuEntry.Separator,
            new(Localizer.Get(StringKeys.MenuProjectProperties),
                Action: () => _ = ShowProjectPropertiesAsync(),
                Gesture: new KeyGesture(Key.Enter, PlatformCommandModifier | KeyModifiers.Alt)) { Icon = IconKind.Properties }
        ]),
        new(Localizer.Get(StringKeys.MenuBuild), Children:
        [
            new(Localizer.Get(StringKeys.MenuBuildBuildSolution), vm.BuildCommand,
                Gesture: Shortcut(IdeCommands.BuildSolution)) { Icon = IconKind.Build },
            new(Localizer.Get(StringKeys.MenuBuildRebuildSolution),
                Action: () => Guarded.Run(vm.RebuildAsync, vm.WriteOutput, "build"),
                Gesture: Shortcut(IdeCommands.BuildRebuild)),
            new(Localizer.Get(StringKeys.MenuBuildCleanSolution),
                Action: () => Guarded.Run(vm.CleanAsync, vm.WriteOutput, "build"),
                Gesture: Shortcut(IdeCommands.BuildClean)),
            MenuEntry.Separator,

            // The entries above act on the solution file; these on the startup project alone, which they name.
            new(Localizer.Get(StringKeys.MenuBuildBuildProject, vm.StartupProjectNameForMenu),
                Action: () => Guarded.Run(vm.BuildStartupProjectAsync, vm.WriteOutput, "build")) { IsEnabled = vm.StartupProject is not null },
            new(Localizer.Get(StringKeys.MenuBuildRebuildProject, vm.StartupProjectNameForMenu),
                Action: () => Guarded.Run(vm.RebuildStartupProjectAsync, vm.WriteOutput, "build")) { IsEnabled = vm.StartupProject is not null },
            new(Localizer.Get(StringKeys.MenuBuildCleanProject, vm.StartupProjectNameForMenu),
                Action: () => Guarded.Run(vm.CleanStartupProjectAsync, vm.WriteOutput, "build")) { IsEnabled = vm.StartupProject is not null }
        ]),
        new(Localizer.Get(StringKeys.MenuTest), Children:
        [
            new(Localizer.Get(StringKeys.MenuTestRunAll),
                Action: () => _ = RunTestsAsync(TestExplorerPanel.RunScope.All),
                Gesture: Shortcut(IdeCommands.TestRunAll))
                { Icon = IconKind.Run },
            new(Localizer.Get(StringKeys.ToolTests),
                Action: () => ShowTool(_factory.Tests)) { Icon = IconKind.Tests }
        ]),
        new(Localizer.Get(StringKeys.MenuGit), Children:
        [
            new(Localizer.Get(StringKeys.MenuGitInitialize),
                Action: () => Guarded.Run(
                    StartRepositoryAsync, ViewModel.WriteOutput, "git")),
            MenuEntry.Separator,
            new(Localizer.Get(StringKeys.MenuGitCommit),
                Action: () => ShowTool(_factory.GitChanges)) { Icon = IconKind.Commit },
            new(Localizer.Get(StringKeys.MenuGitBranches),
                Action: () => ShowTool(_factory.GitBranches)) { Icon = IconKind.Branch },
            new(Localizer.Get(StringKeys.MenuGitHistory),
                Action: () => ShowTool(_factory.GitHistory)) { Icon = IconKind.History },
            MenuEntry.Separator,
            new(Localizer.Get(StringKeys.MenuGitFetch),
                Action: () => _ = RunRemoteGitAsync(git => git.FetchAsync()))
                { Icon = IconKind.Refresh },
            new(Localizer.Get(StringKeys.MenuGitPull),
                Action: () => _ = RunRemoteGitAsync(git => git.PullAsync())) { Icon = IconKind.Pull },
            new(Localizer.Get(StringKeys.MenuGitPush),
                Action: () => _ = RunRemoteGitAsync(git => git.PushAsync())) { Icon = IconKind.Push }
        ]),
        new(Localizer.Get(StringKeys.MenuTools), Children:
        [
            new(Localizer.Get(StringKeys.MenuToolsAssistant),
                Action: () => ShowTool(_factory.Assistant),
                Gesture: Shortcut(IdeCommands.ViewAssistant)) { Icon = IconKind.Assistant },
            MenuEntry.Separator,
            new(Localizer.Get(StringKeys.MenuToolsSettings),
                Action: () => _ = ShowSettingsAsync(),
                Gesture: Shortcut(IdeCommands.ToolsSettings)) { Icon = IconKind.Settings }
        ]),
        // The designer's own menu. Aligning and zooming were implemented and
        // reachable from nowhere; a command nothing can invoke is a feature
        // nobody has.
        new(Localizer.Get(StringKeys.MenuDesigner), Children:
        [
            // No gesture shown for these two: Ctrl+- and Ctrl+Shift+- belong
            // to navigating back and forward, so naming a key here would
            // promise one that does something else.
            // Each entry runs on the WinForms designer when one is in front, and on the XAML designer otherwise.
            new(Localizer.Get(StringKeys.MenuDesignerZoomIn),
                Action: () => RunDesignerCommand(WinFormsDesignerCommand.ZoomIn,
                    () => { if (_activeSurface is { } s) s.Zoom *= 1.25; })),
            new(Localizer.Get(StringKeys.MenuDesignerZoomOut),
                Action: () => RunDesignerCommand(WinFormsDesignerCommand.ZoomOut,
                    () => { if (_activeSurface is { } s) s.Zoom /= 1.25; })),
            new(Localizer.Get(StringKeys.MenuDesignerZoomReset),
                Action: () => RunDesignerCommand(WinFormsDesignerCommand.ZoomReset, () => _activeSurface?.ResetView()),
                Gesture: Shortcut(IdeCommands.DesignerZoomReset)),
            new(Localizer.Get(StringKeys.MenuDesignerZoomToFit),
                Action: () => RunDesignerCommand(WinFormsDesignerCommand.ZoomToFit, () => _activeSurface?.ZoomToFit()),
                Gesture: Shortcut(IdeCommands.DesignerZoomToFit)),
            new(Localizer.Get(StringKeys.MenuDesignerRulers),
                Action: () => RunDesignerCommand(WinFormsDesignerCommand.ToggleRulers,
                    () => { if (_activeSurface is { } s) s.ShowRulers = !s.ShowRulers; })),
            MenuEntry.Separator,
            new(Localizer.Get(StringKeys.MenuDesignerSelectParent),
                Action: () => RunDesignerCommand(WinFormsDesignerCommand.SelectParent, SelectContainer),
                Gesture: Shortcut(IdeCommands.DesignerSelectParent)),
            MenuEntry.Separator,
            new(Localizer.Get(StringKeys.MenuDesignerAlignLeft),
                Action: () => RunDesignerCommand(WinFormsDesignerCommand.AlignLeft,
                    () => AlignSelection(AlignmentCommand.Left))),
            new(Localizer.Get(StringKeys.MenuDesignerAlignRight),
                Action: () => RunDesignerCommand(WinFormsDesignerCommand.AlignRight,
                    () => AlignSelection(AlignmentCommand.Right))),
            new(Localizer.Get(StringKeys.MenuDesignerAlignTop),
                Action: () => RunDesignerCommand(WinFormsDesignerCommand.AlignTop,
                    () => AlignSelection(AlignmentCommand.Top))),
            new(Localizer.Get(StringKeys.MenuDesignerAlignBottom),
                Action: () => RunDesignerCommand(WinFormsDesignerCommand.AlignBottom,
                    () => AlignSelection(AlignmentCommand.Bottom))),
            MenuEntry.Separator,
            new(Localizer.Get(StringKeys.MenuDesignerSameWidth),
                Action: () => RunDesignerCommand(WinFormsDesignerCommand.SameWidth,
                    () => AlignSelection(AlignmentCommand.SameWidth))),
            new(Localizer.Get(StringKeys.MenuDesignerSameHeight),
                Action: () => RunDesignerCommand(WinFormsDesignerCommand.SameHeight,
                    () => AlignSelection(AlignmentCommand.SameHeight))),
        ]),
        // The Format menu exists for the WinForms designer alone: the XAML designer has no such layout to format.
        new(Localizer.Get(StringKeys.MenuFormat), Children: WinFormsDesignerCommands.FormatEntries(() => WinFormsDesignerInFront)),
        new(Localizer.Get(StringKeys.MenuDebug), Children:
        [
            new(Localizer.Get(StringKeys.MenuDebugStart),
                Action: () => _ = StartOrContinueDebuggingAsync(),
                Gesture: Shortcut(IdeCommands.DebugStart)) { Icon = IconKind.Debug },
            new(Localizer.Get(StringKeys.MenuDebugContinue),
                Action: () => _ = _debug.ContinueAsync(),
                Gesture: Shortcut(IdeCommands.DebugContinue)) { Icon = IconKind.Continue },
            new(Localizer.Get(StringKeys.MenuDebugPause),
                Action: () => _ = _debug.PauseAsync()) { Icon = IconKind.Pause },
            new(Localizer.Get(StringKeys.MenuDebugStop),
                Action: () => _ = StopDebuggingAsync(),
                Gesture: Shortcut(IdeCommands.DebugStop)) { Icon = IconKind.Stop },
            new(Localizer.Get(StringKeys.MenuDebugRestart),
                Action: () => Guarded.Run(RestartAsync, ViewModel.WriteOutput, "debug"),
                Gesture: Shortcut(IdeCommands.DebugRestart)),
            MenuEntry.Separator,
            new(Localizer.Get(StringKeys.MenuDebugStepOver),
                Action: () => _ = _debug.StepOverAsync(),
                Gesture: Shortcut(IdeCommands.DebugStepOver)) { Icon = IconKind.StepOver },
            new(Localizer.Get(StringKeys.MenuDebugStepInto),
                Action: () => _ = _debug.StepIntoAsync(),
                Gesture: Shortcut(IdeCommands.DebugStepInto)) { Icon = IconKind.StepInto },
            new(Localizer.Get(StringKeys.MenuDebugStepOut),
                Action: () => _ = _debug.StepOutAsync(),
                Gesture: Shortcut(IdeCommands.DebugStepOut)) { Icon = IconKind.StepOut },
            MenuEntry.Separator,
            new(Localizer.Get(StringKeys.MenuDebugToggleBreakpoint),
                Action: () => _ = ToggleBreakpointAtCaretAsync(),
                Gesture: Shortcut(IdeCommands.DebugToggleBreakpoint)) { Icon = IconKind.Breakpoint },
            MenuEntry.Separator,
            new(Localizer.Get(StringKeys.MenuDebugAttachToProcess),
                Action: () => Guarded.Run(AttachToProcessAsync, ViewModel.WriteOutput, "debug")),
            new(Localizer.Get(StringKeys.MenuDebugExceptionSettings),
                Action: () => Guarded.Run(ShowExceptionSettingsAsync, ViewModel.WriteOutput, "debug"))
        ]),
        new(Localizer.Get(StringKeys.MenuRun), Children:
        [
            new(Localizer.Get(StringKeys.MenuRunWithoutDebugging), vm.RunCommand,
                Gesture: Shortcut(IdeCommands.DebugStartWithout))
                { Icon = IconKind.Run },
            new(Localizer.Get(StringKeys.MenuRunStop), vm.StopRunCommand)
                { Icon = IconKind.Stop }
        ]),
        new(Localizer.Get(StringKeys.MenuWindow), Children:
        [
            new(Localizer.Get(StringKeys.MenuWindowMinimize),
                Action: () => WindowState = WindowState.Minimized,
                Gesture: new KeyGesture(Key.M, PlatformCommandModifier)) { Icon = IconKind.Minimize },
            new(Localizer.Get(StringKeys.MenuWindowZoom),
                Action: () => WindowState = WindowState == WindowState.Maximized
                    ? WindowState.Normal
                    : WindowState.Maximized) { Icon = IconKind.Zoom },
            MenuEntry.Separator,
            new(Localizer.Get(StringKeys.MenuViewNewTerminal), Action: OpenNewTerminal)
                { Icon = IconKind.Terminal },
            new(Localizer.Get(StringKeys.MenuViewResetLayout), Action: ResetLayout) { Icon = IconKind.Layout }
        ]),
        new(Localizer.Get(StringKeys.MenuHelp), Children:
        [
            new(Localizer.Get(StringKeys.MenuHelpAbout), Action: ShowAbout)
                { Icon = IconKind.Information }
        ])
    ];

    /// <summary>
    /// On macOS the canonical shortcut uses Cmd, on other platforms Ctrl.
    /// </summary>
    private static KeyModifiers PlatformCommandModifier =>
        OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;

    /// <summary>
    /// The shortcut the registry gives a command under the keyboard scheme in
    /// force, as a menu shows it. Null when the command has none, or only a
    /// chord, which a menu item cannot show.
    /// </summary>
    private KeyGesture? Shortcut(string commandId) =>
        MenuShortcuts.ToGesture(_commands.GestureFor(commandId), PlatformCommandModifier);

    private void ShowTool(IDockable tool)
    {
        // A panel asked for is a panel the user means to see: the welcome screen would hide it.
        ViewModel.WelcomeDismissed = true;

        var owner = tool.Owner as IDock ?? DefaultDockForTool(tool);
        if (owner is not null)
            _factory.ShowTool(tool, owner);
        else
            _factory.SetActiveDockable(tool);
    }

    private void OpenNewTerminal()
    {
        // A terminal is a panel asked for, as ShowTool's are: the welcome screen would cover it.
        ViewModel.WelcomeDismissed = true;

        _factory.TerminalWorkingDirectory = ViewModel.SolutionPath is { } path
            ? Path.GetDirectoryName(Path.GetFullPath(path)) ?? Directory.GetCurrentDirectory()
            : Directory.GetCurrentDirectory();

        var terminal = _factory.OpenNewTerminal();

        // Focus goes to the command line, as in a freshly opened terminal.
        Dispatcher.UIThread.Post(() =>
        {
            if (ContentFor(terminal) is TerminalView view) view.FocusInput();
        }, DispatcherPriority.Background);
    }

    /// <summary>Rebuilds the default panel arrangement.</summary>
    private void ResetLayout()
    {
        // The contents of the fixed panels are reused; terminals and documents
        // are recreated along with the new layout.
        foreach (var (dockable, content) in _contents.ToList())
        {
            if (dockable is TerminalTool or IdeDocument)
            {
                (content as IDisposable)?.Dispose();
                _contents.Remove(dockable);
            }
        }
        _documents.Clear();

        var layout = _factory.CreateLayout();
        _factory.InitLayout(layout);
        Docking.Layout = layout;

        // Documents that are already open go back to the central area.
        foreach (var document in ViewModel.OpenDocuments)
        {
            ViewModel.ActiveDocument = document;
            ShowActiveDocument();
        }

        // Table Data and Query tabs too, as they were: they hold results and unsaved edits that
        // exist nowhere else, so they are moved into the new layout rather than rebuilt.
        RestoreDatabaseDocumentsAfterReset();
    }

    /// <summary>
    /// Shuts down everything the window owns.
    ///
    /// Terminals hold a live child process each: without this, closing the IDE
    /// would leave orphaned shells running.
    /// </summary>
    protected override void OnClosed(EventArgs e)
    {
        // Before anything is torn down: after the panels are disposed there
        // is nothing left to record, and closing the window is the commonest
        // way a session ends.
        ViewModel.RememberSession();

        // A test run belongs to the window that started it: nothing else ends
        // it, and its dotnet test and test host would outlive the window.
        _testService?.StopAll();

        foreach (var content in _contents.Values) (content as IDisposable)?.Dispose();
        _contents.Clear();

        (DataContext as IDisposable)?.Dispose();

        base.OnClosed(e);
    }

    /// <summary>Opens the properties of the project being built and run.</summary>
    private async Task ShowProjectPropertiesAsync()
    {
        var project = SelectedProjectPath();

        if (project is null)
        {
            ViewModel.StatusMessage = Localizer.Get(StringKeys.StatusOpenProjectFirst);
            return;
        }

        var dialog = ProjectPropertiesDialog.For(project);
        var saved = await dialog.ShowDialog<bool>(this);

        if (saved) ViewModel.StatusMessage = Localizer.Get(StringKeys.StatusPropertiesSaved);
    }

    /// <summary>
    /// The project the properties window should open.
    ///
    /// A project selected in the tree wins over the startup project, so the
    /// window follows what the user is looking at.
    /// </summary>
    private string? SelectedProjectPath()
    {
        if (ViewModel.Explorer.SelectedNode is { Kind: NodeKind.Project } node &&
            Path.GetExtension(node.Path) is ".vbproj" or ".csproj")
            return node.Path;

        return ViewModel.StartupProject;
    }

    private async Task ShowOpenSolutionDialogAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Localizer.Get(StringKeys.PickerOpenSolution),
            AllowMultiple = false,
            FileTypeFilter = SolutionOpenFilters()
        });

        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (path is not null) await OpenSolutionAskingToSaveAsync(path);
    }

    /// <summary>Project &gt; References…, on the project selected in the tree or, failing that, the startup project.</summary>
    private Task ShowReferencesDialogAsync() =>
        ReferencesDialog.ShowForProjectAsync(this, ViewModel, SelectedProjectPath());

    /// <summary>Creates a new Avalonia window in the selected project and opens it in the designer.</summary>
    private async Task ShowAddWindowDialogAsync()
    {
        // The window goes into the project the tree shows, the same one Project >
        // Properties and References act on, falling back to the startup project.
        var project = SelectedProjectPath();
        if (project is null)
        {
            ViewModel.StatusMessage = Localizer.Get(StringKeys.StatusOpenProjectFirst);
            return;
        }

        var directory = Path.GetDirectoryName(Path.GetFullPath(project))!;
        var language = SourceLanguageExtensions.FromPath(project);

        var dialog = new NewWindowDialog(directory, language);
        var created = await dialog.ShowDialog<NewFormResult?>(this);
        if (created is null) return;

        // The tree must immediately show the two newly created files.
        if (ViewModel.SolutionPath is not null) ViewModel.Explorer.Load(ViewModel.SolutionPath);

        await ViewModel.OpenFileAsync(created.XamlPath, inDesigner: true);
        ViewModel.StatusMessage = Localizer.Get(StringKeys.StatusWindowCreated, Path.GetFileName(created.XamlPath));
    }

    /// <summary>Creates a new solution with an initial project and opens it.</summary>
    private async Task ShowNewSolutionDialogAsync()
    {
        // The dialog only collects and validates what the user wants; it
        // never writes anything to disk itself (NewSolutionDialog.CreateAsync
        // does, below). Asking to leave the current solution comes after
        // that collection and before any file exists — not before (closing
        // or discarding the current solution's dirty tabs only to have the
        // dialog that follows get cancelled left those documents "Don't
        // Save"d while solution and tabs stayed untouched) and not after a
        // solution was already generated on disk (cancelling the prompt
        // then left it there, unopened — critical-review finding).
        var dialog = new NewSolutionDialog(Features);
        var parameters = await dialog.ShowDialog<NewSolutionParameters?>(this);
        if (parameters is null) return;

        if (!await ConfirmLeavingSolutionAsync()) return;

        NewSolutionResult created;
        try
        {
            created = await NewSolutionDialog.CreateAsync(parameters);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ViewModel.WriteOutput(Localizer.Get(StringKeys.NewSolutionCreateFailed, ex.Message));
            return;
        }

        await ViewModel.OpenSolutionAsync(created.SolutionPath);

        // The generated main window is opened right away, so the user sees
        // the designer instead of an empty solution.
        if (created.MainWindowXamlPath is not null)
            await ViewModel.OpenFileAsync(created.MainWindowXamlPath, inDesigner: true);
        if (created.MainFormDesignerPath is not null)
            await ViewModel.OpenFileAsync(created.MainFormDesignerPath, inDesigner: true);
    }
}
