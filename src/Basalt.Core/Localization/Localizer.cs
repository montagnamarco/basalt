using System.Globalization;
using System.Resources;

namespace Basalt.Core.Localization;

/// <summary>
/// Access point for all user-visible text.
///
/// Strings live in Strings.resx; translations go into sibling files named
/// Strings.&lt;culture&gt;.resx (for example Strings.it.resx). No new code is
/// needed to add a language: .NET picks the satellite assembly that matches
/// <see cref="Culture"/> and falls back to English when a key is missing.
/// </summary>
public static class Localizer
{
    private static readonly ResourceManager Resources =
        new("Basalt.Core.Localization.Strings", typeof(Localizer).Assembly);

    private static CultureInfo _culture = CultureInfo.CurrentUICulture;

    /// <summary>
    /// The interface languages on offer.
    ///
    /// Only English is translated so far; the list is here so the setting has
    /// something to show and so adding a translation is a resource file rather
    /// than a code change.
    /// </summary>
    public static IReadOnlyList<string> AvailableLanguages { get; } = ["en"];

    /// <summary>
    /// Culture used to resolve strings. Changing it raises
    /// <see cref="CultureChanged"/> so open views can refresh their text.
    /// </summary>
    public static CultureInfo Culture
    {
        get => _culture;
        set
        {
            if (Equals(_culture, value)) return;
            _culture = value;
            CultureChanged?.Invoke(null, EventArgs.Empty);
        }
    }

    public static event EventHandler? CultureChanged;

    /// <summary>
    /// Cultures that ship with the application, English first.
    /// A culture appears here only once its satellite assembly exists.
    /// </summary>
    public static IReadOnlyList<CultureInfo> AvailableCultures { get; } = BuildAvailableCultures();

    /// <summary>
    /// The language the IDE is actually displayed in: the current culture when
    /// a translation of it ships, English otherwise.
    ///
    /// <see cref="Culture"/> starts as the operating system's language, so on
    /// an Italian machine it says "it" while every string still resolves to
    /// English. Anything that has to match what the user reads (the language
    /// of the tools the IDE launches) asks this rather than the raw culture.
    /// </summary>
    public static string InterfaceLanguage
    {
        get
        {
            var match = AvailableCultures.FirstOrDefault(c =>
                c.TwoLetterISOLanguageName == _culture.TwoLetterISOLanguageName);

            return (match ?? AvailableCultures[0]).Name;
        }
    }

    /// <summary>Looks up a string by key.</summary>
    public static string Get(string key) =>
        Resources.GetString(key, _culture) ?? key;

    /// <summary>Looks up a string and fills in its placeholders.</summary>
    public static string Get(string key, params object?[] arguments) =>
        string.Format(_culture, Get(key), arguments);

    private static List<CultureInfo> BuildAvailableCultures()
    {
        var english = new CultureInfo("en");
        var cultures = new List<CultureInfo> { english };

        // Satellite assemblies live in per-culture subdirectories next to the
        // executable; their presence is what makes a language selectable.
        var baseDirectory = AppContext.BaseDirectory;
        var assemblyName = typeof(Localizer).Assembly.GetName().Name;

        foreach (var directory in Directory.EnumerateDirectories(baseDirectory))
        {
            var name = Path.GetFileName(directory);
            if (!File.Exists(Path.Combine(directory, $"{assemblyName}.resources.dll"))) continue;

            try
            {
                var culture = new CultureInfo(name);
                if (!cultures.Any(c => c.Name == culture.Name)) cultures.Add(culture);
            }
            catch (CultureNotFoundException)
            {
                // A directory that is not a culture name: not a translation.
            }
        }

        return cultures;
    }
}

/// <summary>
/// Keys of the localized strings.
///
/// Constants rather than raw literals so a renamed or removed key breaks the
/// build instead of silently showing the key at runtime.
/// </summary>
public static class StringKeys
{
    public const string MenuFile = "Menu_File";
    public const string MenuFileNewSolution = "Menu_File_NewSolution";
    public const string MenuFileOpenSolution = "Menu_File_OpenSolution";
    public const string MenuFileSave = "Menu_File_Save";
    public const string MenuFileSaveCopy = "Menu_File_SaveCopy";
    public const string MenuFileCompareWithDisk = "Menu_File_CompareWithDisk";
    public const string DocumentCompareTitle = "Document_CompareTitle";
    public const string DocumentCompareReadFailed = "Document_CompareReadFailed";
    public const string DocumentCompareLineEndings = "Document_CompareLineEndings";
    public const string MenuFileExit = "Menu_File_Exit";

    public const string MenuEdit = "Menu_Edit";
    public const string MenuEditUndo = "Menu_Edit_Undo";
    public const string MenuEditRedo = "Menu_Edit_Redo";
    public const string MenuEditFormatDocument = "Menu_Edit_FormatDocument";
    public const string MenuEditFind = "Menu_Edit_Find";
    public const string MenuEditReplace = "Menu_Edit_Replace";

    public const string MenuView = "Menu_View";
    public const string MenuNavigate = "Menu_Navigate";
    public const string MenuNavigateGoToDefinition = "Menu_Navigate_GoToDefinition";
    public const string MenuNavigateFindReferences = "Menu_Navigate_FindReferences";
    public const string MenuNavigateGoToFileSymbol = "Menu_Navigate_GoToFileSymbol";
    public const string MenuNavigateGoToSolutionSymbol = "Menu_Navigate_GoToSolutionSymbol";
    public const string MenuNavigateGoToFile = "Menu_Navigate_GoToFile";
    public const string GoToFilePlaceholder = "GoToFile_Placeholder";
    public const string GoToSymbolPlaceholder = "GoToSymbol_Placeholder";
    public const string GoToSymbolShown = "GoToSymbol_Shown";
    public const string GoToSymbolShownOf = "GoToSymbol_ShownOf";
    public const string GoToFileShown = "GoToFile_Shown";
    public const string GoToFileShownOf = "GoToFile_ShownOf";
    public const string CommandPaletteTitle = "CommandPalette_Title";
    public const string CommandPalettePlaceholder = "CommandPalette_Placeholder";
    public const string GoToLineTitle = "GoToLine_Title";
    public const string GoToLinePrompt = "GoToLine_Prompt";
    public const string MenuNavigateBack = "Menu_Navigate_Back";
    public const string MenuNavigateForward = "Menu_Navigate_Forward";
    public const string MenuViewResetLayout = "Menu_View_ResetLayout";
    public const string MenuViewNewTerminal = "Menu_View_NewTerminal";

    public const string MenuProject = "Menu_Project";
    public const string MenuProjectAddWindow = "Menu_Project_AddWindow";
    public const string MenuProjectReferences = "Menu_Project_References";
    public const string MenuProjectProperties = "Menu_Project_Properties";
    public const string MenuProjectAddItem = "Menu_Project_AddItem";

    public const string ReferencesTitle = "References_Title";
    public const string ReferencesTabProjects = "References_Tab_Projects";
    public const string ReferencesTabAssemblies = "References_Tab_Assemblies";
    public const string ReferencesTabPackages = "References_Tab_Packages";
    public const string ReferencesNoOtherProjects = "References_NoOtherProjects";
    public const string ReferencesBrowse = "References_Browse";
    public const string ReferencesBrowseTitle = "References_BrowseTitle";
    public const string ReferencesAdd = "References_Add";
    public const string ReferencesRemove = "References_Remove";
    public const string ReferencesPackageId = "References_PackageId";
    public const string ReferencesPackageVersion = "References_PackageVersion";
    public const string ReferencesPackageManagedCentrally = "References_PackageManagedCentrally";
    public const string ExplorerAddReference = "Explorer_AddReference";

    public const string MenuBuild = "Menu_Build";
    public const string MenuBuildBuildSolution = "Menu_Build_BuildSolution";
    public const string MenuRun = "Menu_Run";
    public const string MenuRunStart = "Menu_Run_Start";
    public const string MenuRunStop = "Menu_Run_Stop";

    public const string ToolSolutionExplorer = "Tool_SolutionExplorer";

    public const string StatusNothingToDescribe = "Status_NothingToDescribe";
    public const string StatusNothingToSave = "Status_NothingToSave";
    public const string StatusSavedMany = "Status_SavedMany";
    public const string SettingsDesignerNotRegenerated = "SettingsDesigner_NotRegenerated";
    public const string SettingsOutputPartialFailure = "SettingsOutput_PartialFailure";
    public const string SettingsDesignerRefreshRequired = "SettingsDesigner_RefreshRequired";
    public const string StatusCleaned = "Status_Cleaned";
    public const string StatusCleanFailed = "Status_CleanFailed";

    public const string MenuGitInitialize = "Menu_Git_Initialize";
    public const string StatusRepositoryCreated = "Status_RepositoryCreated";
    public const string StatusRepositoryExists = "Status_RepositoryExists";

    public const string MenuFileRecentSolutions = "Menu_File_RecentSolutions";
    public const string MenuFileRecentFiles = "Menu_File_RecentFiles";
    public const string MenuFileRecentNone = "Menu_File_RecentNone";
    public const string MenuFileRecentClear = "Menu_File_RecentClear";
    public const string WelcomeRecent = "Welcome_Recent";
    public const string WelcomeRecentEmpty = "Welcome_Recent_Empty";
    public const string WelcomeGetStarted = "Welcome_GetStarted";
    public const string WelcomeNewProject = "Welcome_NewProject";
    public const string WelcomeNewProjectDescription = "Welcome_NewProject_Description";
    public const string WelcomeOpenProject = "Welcome_OpenProject";
    public const string WelcomeOpenProjectDescription = "Welcome_OpenProject_Description";
    public const string WelcomeRecentMissing = "Welcome_Recent_Missing";

    public const string ExplorerShowAllFiles = "Explorer_ShowAllFiles";
    public const string ExplorerCollapseAll = "Explorer_CollapseAll";
    public const string ExplorerSyncWithEditor = "Explorer_SyncWithEditor";
    public const string ExplorerRefresh = "Explorer_Refresh";
    public const string WinFormsDesignerDesignTabSuffix = "WinFormsDesigner_DesignTabSuffix";
    public const string WinFormsDesignerViewCode = "WinFormsDesigner_ViewCode";
    public const string ToolToolbox = "Tool_Toolbox";
    public const string ToolProperties = "Tool_Properties";
    public const string ToolProblems = "Tool_Problems";
    public const string ToolOutput = "Tool_Output";
    public const string ToolSearch = "Tool_Search";
    public const string ToolOutline = "Tool_Outline";
    public const string ToolElementTree = "Tool_ElementTree";
    public const string DesignerEmptyHint = "Designer_EmptyHint";
    public const string MenuDesignerRulers = "Menu_Designer_Rulers";
    public const string EventsNothingSelected = "Events_NothingSelected";
    public const string ToolEvents = "Tool_Events";
    public const string DatabaseOpen = "Database_Open";
    public const string DatabaseRun = "Database_Run";
    public const string DatabaseStop = "Database_Stop";
    public const string DatabaseStopped = "Database_Stopped";
    public const string DatabaseNothingOpen = "Database_NothingOpen";
    public const string DatabaseOpened = "Database_Opened";
    public const string DatabaseRows = "Database_Rows";
    public const string DatabaseCapped = "Database_Capped";
    public const string DatabaseAffected = "Database_Affected";
    public const string DatabaseRefresh = "Database_Refresh";
    public const string DatabaseDisconnect = "Database_Disconnect";
    public const string DatabaseDisconnected = "Database_Disconnected";
    public const string DatabaseNoFile = "Database_NoFile";
    public const string DatabaseNotOpen = "Database_NotOpen";
    public const string DatabaseRowsAffected = "Database_RowsAffected";
    public const string DatabaseEditFailed = "Database_EditFailed";
    public const string DatabaseRowVanished = "Database_RowVanished";
    public const string DatabaseBadValue = "Database_BadValue";
    public const string DatabaseNotEditable = "Database_NotEditable";
    public const string DatabaseNoObject = "Database_NoObject";
    public const string DatabaseUnsupported = "Database_Unsupported";
    public const string DatabaseRowAffected = "Database_RowAffected";
    public const string DatabaseCommitFailed = "Database_CommitFailed";
    public const string ToolDatabase = "Tool_Database";
    public const string GitNothingToCommit = "Git_NothingToCommit";
    public const string GitNothingStaged = "Git_NothingStaged";
    public const string GitNoRepository = "Git_NoRepository";
    public const string GitCannotStart = "Git_CannotStart";
    public const string DesignerSurfaceSize = "Designer_SurfaceSize";
    public const string DesignerAvaloniaSurface = "Designer_AvaloniaSurface";
    public const string DesignerWinFormsSurface = "Designer_WinFormsSurface";
    public const string DesignerSurfaceKeyboardHelp = "Designer_SurfaceKeyboardHelp";
    public const string DesignerSurfaceNoSelection = "Designer_SurfaceNoSelection";
    public const string DesignerSurfaceSelection = "Designer_SurfaceSelection";
    public const string DesignerSurfaceMultipleSelection = "Designer_SurfaceMultipleSelection";
    public const string DesignerCut = "Designer_Cut";
    public const string DesignerCopy = "Designer_Copy";
    public const string DesignerPaste = "Designer_Paste";
    public const string DesignerDelete = "Designer_Delete";
    public const string DesignerSelectContainer = "Designer_SelectContainer";
    public const string DesignerBringToFront = "Designer_BringToFront";
    public const string DesignerSendToBack = "Designer_SendToBack";
    public const string DesignerAlignLeftItem = "Designer_AlignLeft";
    public const string DesignerAlignRightItem = "Designer_AlignRight";
    public const string DesignerAlignTopItem = "Designer_AlignTop";
    public const string DesignerAlignBottomItem = "Designer_AlignBottom";
    public const string DesignerSameWidthItem = "Designer_SameWidth";
    public const string DesignerSameHeightItem = "Designer_SameHeight";
    public const string DesignerFitToWindow = "Designer_FitToWindow";
    public const string DesignerActualSize = "Designer_ActualSize";
    public const string DesignerRows = "Designer_Rows";
    public const string DesignerColumns = "Designer_Columns";
    public const string DesignerAddRow = "Designer_AddRow";
    public const string DesignerAddColumn = "Designer_AddColumn";
    public const string DesignerContainingGrid = "Designer_ContainingGrid";

    public const string MenuDesigner = "Menu_Designer";
    public const string MenuDesignerAlignLeft = "Menu_Designer_AlignLeft";
    public const string MenuDesignerAlignRight = "Menu_Designer_AlignRight";
    public const string MenuDesignerAlignTop = "Menu_Designer_AlignTop";
    public const string MenuDesignerAlignBottom = "Menu_Designer_AlignBottom";
    public const string MenuDesignerSameWidth = "Menu_Designer_SameWidth";
    public const string MenuDesignerSameHeight = "Menu_Designer_SameHeight";
    public const string MenuDesignerZoomIn = "Menu_Designer_ZoomIn";
    public const string MenuDesignerZoomOut = "Menu_Designer_ZoomOut";
    public const string MenuDesignerZoomReset = "Menu_Designer_ZoomReset";
    public const string MenuDesignerZoomToFit = "Menu_Designer_ZoomToFit";
    public const string MenuDesignerSelectParent = "Menu_Designer_SelectParent";
    public const string ToolReferences = "Tool_References";
    public const string MenuGit = "Menu_Git";
    public const string MenuGitCommit = "Menu_Git_Commit";
    public const string MenuGitFetch = "Menu_Git_Fetch";
    public const string MenuGitPull = "Menu_Git_Pull";
    public const string MenuGitPush = "Menu_Git_Push";
    public const string MenuGitBranches = "Menu_Git_Branches";
    public const string MenuGitHistory = "Menu_Git_History";
    public const string MenuWindow = "Menu_Window";
    public const string MenuWindowMinimize = "Menu_Window_Minimize";
    public const string MenuWindowZoom = "Menu_Window_Zoom";
    public const string MenuHelp = "Menu_Help";
    public const string MenuHelpAbout = "Menu_Help_About";

    public const string SettingsTitle = "Settings_Title";
    public const string SettingsEditor = "Settings_Editor";
    public const string SettingsAppearance = "Settings_Appearance";
    public const string SettingsTerminal = "Settings_Terminal";
    public const string SettingsDebug = "Settings_Debug";
    public const string SettingsSaved = "Settings_Saved";
    public const string SettingsSaveFailed = "Settings_SaveFailed";
    public const string DialogClose = "Dialog_Close";
    public const string MenuToolsSettings = "Menu_Tools_Settings";
    public const string MenuTools = "Menu_Tools";

    public const string MenuDebug = "Menu_Debug";
    public const string MenuDebugStart = "Menu_Debug_Start";
    public const string MenuDebugContinue = "Menu_Debug_Continue";
    public const string MenuDebugPause = "Menu_Debug_Pause";
    public const string MenuDebugStop = "Menu_Debug_Stop";
    public const string MenuDebugRestart = "Menu_Debug_Restart";
    public const string MenuDebugStepOver = "Menu_Debug_StepOver";
    public const string MenuDebugStepInto = "Menu_Debug_StepInto";
    public const string MenuDebugStepOut = "Menu_Debug_StepOut";
    public const string MenuDebugToggleBreakpoint = "Menu_Debug_ToggleBreakpoint";
    public const string MenuRunWithoutDebugging = "Menu_Run_WithoutDebugging";

    public const string ToolAssistant = "Tool_Assistant";
    public const string SettingsAssistant = "Settings_Assistant";
    public const string MenuToolsAssistant = "Menu_Tools_Assistant";

    public const string ToolTests = "Tool_Tests";
    public const string MenuTestRunAll = "Menu_Test_RunAll";
    public const string MenuTest = "Menu_Test";

    public const string ToolCallStack = "Tool_CallStack";
    public const string ToolVariables = "Tool_Variables";
    public const string ToolBreakpoints = "Tool_Breakpoints";
    public const string ToolGitBranches = "Tool_GitBranches";
    public const string ToolGitChanges = "Tool_GitChanges";
    public const string ToolTerminal = "Tool_Terminal";
    public const string ToolTerminalNumbered = "Tool_TerminalNumbered";

    public const string ColumnSeverity = "Column_Severity";
    public const string ColumnCode = "Column_Code";
    public const string ColumnDescription = "Column_Description";
    public const string ColumnFile = "Column_File";
    public const string ColumnLine = "Column_Line";

    public const string SeverityError = "Severity_Error";
    public const string SeverityWarning = "Severity_Warning";
    public const string SeverityInfo = "Severity_Info";
    public const string SeverityHidden = "Severity_Hidden";

    public const string WelcomeSubtitle = "Welcome_Subtitle";

    public const string NewSolutionTitle = "NewSolution_Title";
    public const string NewSolutionSubtitle = "NewSolution_Subtitle";
    public const string NewSolutionLanguage = "NewSolution_Language";
    public const string NewSolutionProjectType = "NewSolution_ProjectType";
    public const string NewSolutionName = "NewSolution_Name";
    public const string NewSolutionLocation = "NewSolution_Location";
    public const string NewSolutionBrowse = "NewSolution_Browse";
    public const string NewSolutionPreview = "NewSolution_Preview";

    public const string TemplateAvaloniaApp = "Template_AvaloniaApp";
    public const string TemplateAvaloniaAppNet11 = "Template_AvaloniaAppNet11";
    public const string TemplateAvaloniaAppDescription = "Template_AvaloniaApp_Description";
    public const string TemplateConsoleApp = "Template_ConsoleApp";
    public const string TemplateConsoleAppDescription = "Template_ConsoleApp_Description";
    public const string TemplateClassLibrary = "Template_ClassLibrary";
    public const string TemplateClassLibraryDescription = "Template_ClassLibrary_Description";
    public const string TemplateWebApi = "Template_WebApi";
    public const string TemplateWebApiDescription = "Template_WebApi_Description";
    public const string TemplateRazorPages = "Template_RazorPages";
    public const string TemplateRazorPagesDescription = "Template_RazorPages_Description";
    public const string TemplateMvc = "Template_Mvc";
    public const string TemplateMvcDescription = "Template_Mvc_Description";
    public const string TemplateBlazor = "Template_Blazor";
    public const string TemplateBlazorNet11 = "Template_BlazorNet11";
    public const string TemplateMvcNet11 = "Template_MvcNet11";
    public const string TemplateRazorPagesNet11 = "Template_RazorPagesNet11";
    public const string NewSolutionTargetRazorNet11 = "NewSolution_Target_RazorNet11";
    public const string TemplateBlazorDescription = "Template_Blazor_Description";
    public const string TemplateWinFormsApp = "Template_WinFormsApp";
    public const string TemplateWinFormsAppNet11 = "Template_WinFormsAppNet11";
    public const string TemplateWinFormsAppDescription = "Template_WinFormsApp_Description";
    public const string TemplateTestProject = "Template_TestProject";
    public const string TemplateTestProjectDescription = "Template_TestProject_Description";
    public const string TemplateWebApp = "Template_WebApp";
    public const string TemplateWebAppDescription = "Template_WebApp_Description";

    // The New Solution window's tree: Visual Basic .NET, split
    // into categories, each leaf naming the one project template it creates.
    public const string NewSolutionDialectVisualBasicNet = "NewSolution_Dialect_VisualBasicNet";
    public const string NewSolutionCategoryWindowsDesktop = "NewSolution_Category_WindowsDesktop";
    public const string NewSolutionCategoryWeb = "NewSolution_Category_Web";

    // One line naming the framework or platform a template targets, shown
    // above the form once its leaf is selected.
    public const string NewSolutionTargetWinFormsApp = "NewSolution_Target_WinFormsApp";
    public const string NewSolutionTargetWinFormsAppNet11 = "NewSolution_Target_WinFormsAppNet11";
    public const string NewSolutionTargetAvaloniaApp = "NewSolution_Target_AvaloniaApp";
    public const string NewSolutionTargetAvaloniaAppNet11 = "NewSolution_Target_AvaloniaAppNet11";
    public const string NewSolutionDesignerRequiresNet11 = "NewSolution_DesignerRequiresNet11";
    public const string NewSolutionBundledRuntimeNet10 = "NewSolution_BundledRuntimeNet10";
    public const string NewSolutionRazorSupportUnavailable = "NewSolution_RazorSupportUnavailable";
    public const string NewSolutionWinFormsSupportUnavailable = "NewSolution_WinFormsSupportUnavailable";
    public const string NewSolutionTargetConsoleApp = "NewSolution_Target_ConsoleApp";
    public const string NewSolutionTargetClassLibrary = "NewSolution_Target_ClassLibrary";
    public const string NewSolutionTargetTestProject = "NewSolution_Target_TestProject";
    public const string NewSolutionTargetWebApi = "NewSolution_Target_WebApi";
    public const string NewSolutionTargetWebApp = "NewSolution_Target_WebApp";
    public const string NewSolutionTargetRazorPages = "NewSolution_Target_RazorPages";
    public const string NewSolutionTargetMvc = "NewSolution_Target_Mvc";
    public const string NewSolutionTargetBlazor = "NewSolution_Target_Blazor";

    public const string NewSolutionSolutionName = "NewSolution_SolutionName";
    public const string NewSolutionPlaceInSameDirectory = "NewSolution_PlaceInSameDirectory";
    public const string NewSolutionFolderNotEmpty = "NewSolution_FolderNotEmpty";

    public const string NewWindowTitle = "NewWindow_Title";
    public const string NewWindowClassName = "NewWindow_ClassName";
    public const string NewWindowNamespace = "NewWindow_Namespace";
    public const string NewWindowWindowTitle = "NewWindow_WindowTitle";
    public const string NewWindowCodeBehindVb = "NewWindow_CodeBehindVb";
    public const string NewWindowCodeBehindCs = "NewWindow_CodeBehindCs";

    public const string ButtonCreate = "Button_Create";
    public const string ButtonCancel = "Button_Cancel";
    public const string ButtonOk = "Button_Ok";
    public const string ButtonYes = "Button_Yes";
    public const string ButtonNo = "Button_No";

    public const string TerminalInputHint = "Terminal_InputHint";
    public const string TerminalCouldNotStart = "Terminal_CouldNotStart";
    public const string TerminalProcessExited = "Terminal_ProcessExited";
    public const string TerminalNoPanel = "Terminal_NoPanel";

    public const string StatusReady = "Status_Ready";
    public const string StatusOpening = "Status_Opening";
    public const string StatusOpened = "Status_Opened";
    public const string StatusDesignerContextBlocked = "Status_DesignerContextBlocked";
    public const string StatusOpenFailed = "Status_OpenFailed";
    public const string StatusNotSolutionOrProject = "Status_NotSolutionOrProject";
    public const string StatusSaved = "Status_Saved";
    public const string StatusDocumentCopySaved = "Status_DocumentCopySaved";
    public const string StatusBuilding = "Status_Building";
    public const string StatusBuildSucceeded = "Status_BuildSucceeded";
    public const string StatusBuildFailed = "Status_BuildFailed";
    public const string StatusBuildInterrupted = "Status_BuildInterrupted";
    public const string StatusRunning = "Status_Running";
    public const string StatusStopped = "Status_Stopped";
    public const string StatusStartFailed = "Status_StartFailed";
    public const string StatusNoProject = "Status_NoProject";
    public const string StatusOpenProjectFirst = "Status_OpenProjectFirst";
    public const string StatusWindowCreated = "Status_WindowCreated";
    public const string StatusFormatted = "Status_Formatted";
    public const string StatusPropertiesSaved = "Status_PropertiesSaved";
    public const string StatusNoDefinition = "Status_NoDefinition";
    public const string MetadataSourceHeader = "Metadata_SourceHeader";
    public const string WorkspaceConstantsUnavailable = "Workspace_ConstantsUnavailable";
    public const string WorkspaceReferencesUnresolved = "Workspace_ReferencesUnresolved";
    public const string WorkspaceMsBuildNotFound = "Workspace_MsBuildNotFound";
    public const string WorkspaceMsBuildArchitectureMismatch = "Workspace_MsBuildArchitectureMismatch";
    public const string StatusNoSymbolHere = "Status_NoSymbolHere";
    public const string StatusApplicationExited = "Status_ApplicationExited";
    public const string StatusRunExited = "Status_RunExited";
    public const string StatusRunInTerminalFailed = "Status_RunInTerminalFailed";

    public const string ValidationNameRequired = "Validation_NameRequired";
    public const string ValidationInvalidIdentifier = "Validation_InvalidIdentifier";
    public const string ValidationLocationRequired = "Validation_LocationRequired";

    public const string ProblemsEmpty = "Problems_Empty";
    public const string OutputEmpty = "Output_Empty";
    public const string DiffNoChanges = "Diff_NoChanges";
    public const string OutlineEmpty = "Outline_Empty";
    public const string CallStackThread = "CallStack_Thread";
    public const string CallStackEmpty = "CallStack_Empty";
    public const string VariablesEmpty = "Variables_Empty";
    public const string BreakpointsEmpty = "Breakpoints_Empty";

    public const string AiActionReview = "Ai_ActionReview";
    public const string CodeCleanupUnavailable = "CodeCleanup_Unavailable";
    public const string CodeCleanupUnchanged = "CodeCleanup_Unchanged";
    public const string CodeCleanupNoSolution = "CodeCleanup_NoSolution";
    public const string CodeCleanupFileUnavailable = "CodeCleanup_FileUnavailable";
    public const string CodeCleanupTitle = "CodeCleanup_Title";
    public const string ReferencesPackageCentralSettingsUncertain = "References_PackageCentralSettingsUncertain";
    public const string ReferencesPackageMissingCentralVersion = "References_PackageMissingCentralVersion";
    public const string ReferencesPackageSearch = "References_PackageSearch";
    public const string ReferencesPackageLoadMore = "References_PackageLoadMore";
    public const string ReferencesPackageIncludePrerelease = "References_PackageIncludePrerelease";
    public const string ReferencesPackageBrowse = "References_PackageBrowse";
    public const string ReferencesPackageSearchPrompt = "References_PackageSearchPrompt";
    public const string ReferencesPackageNoResults = "References_PackageNoResults";
    public const string ReferencesPackageSearchFailed = "References_PackageSearchFailed";
    public const string ReferencesPackageSource = "References_PackageSource";
    public const string ReferencesPackageSourceScope = "References_PackageSourceScope";
    public const string ReferencesPackageNoSources = "References_PackageNoSources";
    public const string ReferencesPackageSourcesFailed = "References_PackageSourcesFailed";
    public const string ReferencesPackageSourceRequestFailed = "References_PackageSourceRequestFailed";
    public const string ReferencesPackageEditAmbiguous = "References_PackageEditAmbiguous";
    public const string ReferencesRestoredDependencies = "References_RestoredDependencies";
    public const string RestoredDependenciesChooseSnapshot = "RestoredDependencies_ChooseSnapshot";
    public const string RestoredDependenciesUseDefault = "RestoredDependencies_UseDefault";
    public const string RestoredDependenciesDefaultSource = "RestoredDependencies_DefaultSource";
    public const string RestoredDependenciesCustomSource = "RestoredDependencies_CustomSource";
    public const string RestoredDependenciesInvalidSource = "RestoredDependencies_InvalidSource";
    public const string RestoredDependenciesTitle = "RestoredDependencies_Title";
    public const string RestoredDependenciesSnapshotNote = "RestoredDependencies_SnapshotNote";
    public const string RestoredDependenciesTarget = "RestoredDependencies_Target";
    public const string RestoredDependenciesRefresh = "RestoredDependencies_Refresh";
    public const string RestoredDependenciesLoading = "RestoredDependencies_Loading";
    public const string RestoredDependenciesMissing = "RestoredDependencies_Missing";
    public const string RestoredDependenciesUnsupported = "RestoredDependencies_Unsupported";
    public const string RestoredDependenciesNotOwned = "RestoredDependencies_NotOwned";
    public const string RestoredDependenciesUnreadable = "RestoredDependencies_Unreadable";
    public const string RestoredDependenciesPackage = "RestoredDependencies_Package";
    public const string RestoredDependenciesVersion = "RestoredDependencies_Version";
    public const string RestoredDependenciesKind = "RestoredDependencies_Kind";
    public const string RestoredDependenciesDirect = "RestoredDependencies_Direct";
    public const string RestoredDependenciesTransitive = "RestoredDependencies_Transitive";
    public const string RestoredDependenciesImplicit = "RestoredDependencies_Implicit";
    public const string RestoredDependenciesUnknown = "RestoredDependencies_Unknown";
    public const string RestoredDependenciesPackageSummary = "RestoredDependencies_PackageSummary";
    public const string RestoredDependenciesPackageCount = "RestoredDependencies_PackageCount";
    public const string RestoredDependenciesNone = "RestoredDependencies_None";
    public const string RestoredDependenciesDependencyList = "RestoredDependencies_DependencyList";
    public const string RestoredDependenciesDependencySummary = "RestoredDependencies_DependencySummary";
    public const string RestoredDependenciesUnresolvedDependency = "RestoredDependencies_UnresolvedDependency";
    public const string RestoredDependenciesNoDependencies = "RestoredDependencies_NoDependencies";
    public const string ReferencesPackageLoadVersions = "References_PackageLoadVersions";
    public const string ReferencesPackageVersionSelect = "References_PackageVersionSelect";
    public const string PropertiesNoDesign = "Properties_NoDesign";
    public const string ToolboxNoDesign = "Toolbox_NoDesign";
    public const string PropertiesNoSelection = "Properties_NoSelection";
    public const string PropertiesUnknownType = "Properties_UnknownType";
    public const string PropertiesCategoryCommon = "Properties_Category_Common";
    public const string PropertiesCategoryLayout = "Properties_Category_Layout";
    public const string PropertiesCategoryAppearance = "Properties_Category_Appearance";
    public const string PropertiesCategoryBehavior = "Properties_Category_Behavior";
    public const string PropertiesCategoryDesign = "Properties_Category_Design";
    public const string ToolboxHint = "Toolbox_Hint";
    public const string DesignerCannotRender = "Designer_CannotRender";
    public const string AvaloniaDesignerAssemblyLoadFailed = "AvaloniaDesigner_AssemblyLoadFailed";
    public const string DesignerBuildRequiresNewerRuntime = "Designer_BuildRequiresNewerRuntime";
    public const string DesignerBuildRequiresAnotherPlatform = "Designer_BuildRequiresAnotherPlatform";
    public const string PropertiesSearch = "Properties_Search";
    public const string PropertiesNoMatch = "Properties_NoMatch";
    public const string PropertiesReset = "Properties_Reset";
    public const string PropertiesSortByCategory = "Properties_SortByCategory";
    public const string PropertiesThicknessLeft = "Properties_ThicknessLeft";
    public const string PropertiesThicknessTop = "Properties_ThicknessTop";
    public const string PropertiesThicknessRight = "Properties_ThicknessRight";
    public const string PropertiesThicknessBottom = "Properties_ThicknessBottom";
    public const string PropertiesThicknessField = "Properties_ThicknessField";

    public const string PickerOpenSolution = "Picker_OpenSolution";
    public const string PickerSolutionFilter = "Picker_SolutionFilter";
    public const string PickerChooseFolder = "Picker_ChooseFolder";

    public const string WinFormsDesignerFormCodeNotOpened = "WinFormsDesigner_FormCodeNotOpened";

    // Run and debug status messages that used to be passed to Localizer.Get
    // as string literals, bypassing the compile-time check this class gives
    // every other message.
    public const string StatusBuildStopped = "StatusBuildStopped";
    public const string DebugRunWithoutAdapter = "DebugRunWithoutAdapter";
    public const string StatusLaunchTargetChanged = "StatusLaunchTargetChanged";
    public const string StatusAlreadyRunning = "Status_AlreadyRunning";
    public const string StatusNothingToRestart = "Status_NothingToRestart";
    public const string StatusRestartStopTimedOut = "Status_RestartStopTimedOut";
    public const string StatusRestartNotPossible = "Status_RestartNotPossible";
    public const string HotReloadOff = "HotReload_Off";
    public const string HotReloadOffProjectNotLoaded = "HotReload_OffProjectNotLoaded";
    public const string HotReloadOffNoRuntime = "HotReload_OffNoRuntime";
    public const string HotReloadOffTimedOut = "HotReload_OffTimedOut";
    public const string HotReloadApplied = "HotReload_Applied";
    public const string HotReloadCompileErrors = "HotReload_CompileErrors";
    public const string HotReloadNeedsRestart = "HotReload_NeedsRestart";
    public const string HotReloadReasonDeclarations = "HotReload_ReasonDeclarations";
    public const string HotReloadReasonDocuments = "HotReload_ReasonDocuments";
    public const string HotReloadReasonUnsupportedMethod = "HotReload_ReasonUnsupportedMethod";
    public const string HotReloadReasonEmitFailed = "HotReload_ReasonEmitFailed";
    public const string HotReloadReasonReferences = "HotReload_ReasonReferences";
    public const string HotReloadDisabled = "HotReload_Disabled";
    public const string HotReloadWhyNotInitialized = "HotReload_WhyNotInitialized";
    public const string HotReloadWhyNotVisualBasic = "HotReload_WhyNotVisualBasic";
    public const string HotReloadWhyBuildOptionsUnreadable = "HotReload_WhyBuildOptionsUnreadable";
    public const string HotReloadWhySourceChanged = "HotReload_WhySourceChanged";
    public const string HotReloadWhySourceMissing = "HotReload_WhySourceMissing";
    public const string HotReloadWhySourcesNotListed = "HotReload_WhySourcesNotListed";
    public const string HotReloadWhyLaunchErrors = "HotReload_WhyLaunchErrors";
    public const string HotReloadWhyOptionsDiffer = "HotReload_WhyOptionsDiffer";
    public const string HotReloadWhyBaselineFailed = "HotReload_WhyBaselineFailed";
    public const string HotReloadWhyCancelled = "HotReload_WhyCancelled";
    public const string HotReloadWhyAgentDidNotAnswer = "HotReload_WhyAgentDidNotAnswer";
    public const string HotReloadOffNoPortablePdb = "HotReload_OffNoPortablePdb";
    public const string HotReloadOffAgentDidNotCompile = "HotReload_OffAgentDidNotCompile";
    public const string HotReloadNotConnected = "HotReload_NotConnected";
    public const string HotReloadAgentFailed = "HotReload_AgentFailed";
    public const string HotReloadFailed = "HotReload_Failed";
    public const string WinFormsCollectionColumnAdditionalInitialization = "WinFormsCollection_ColumnAdditionalInitialization";
    public const string WinFormsCollectionColumnAdditionalReferences = "WinFormsCollection_ColumnAdditionalReferences";
    public const string WinFormsCollectionColumnHeaderSingleLine = "WinFormsCollection_ColumnHeaderSingleLine";
    public const string WinFormsCollectionColumnNameAlreadyUsed = "WinFormsCollection_ColumnNameAlreadyUsed";
    public const string WinFormsCollectionColumnNamesMustBeUniqueIdentifiers = "WinFormsCollection_ColumnNamesMustBeUniqueIdentifiers";
    public const string WinFormsCollectionColumnReferencedOutsideInitialize = "WinFormsCollection_ColumnReferencedOutsideInitialize";
    public const string WinFormsCollectionColumnTypeUnsupported = "WinFormsCollection_ColumnTypeUnsupported";
    public const string WinFormsCollectionItemTextSingleLine = "WinFormsCollection_ItemTextSingleLine";
    public const string WinFormsCollectionOriginalColumnNotFound = "WinFormsCollection_OriginalColumnNotFound";
    public const string WinFormsCollectionSplitSharedFieldChangeType = "WinFormsCollection_SplitSharedFieldChangeType";
    public const string WinFormsCollectionSplitSharedFieldRemove = "WinFormsCollection_SplitSharedFieldRemove";
    public const string WinFormsDesignerComponentNotFound = "WinFormsDesigner_ComponentNotFound";
    public const string WinFormsDesignerComponentTypeInvalid = "WinFormsDesigner_ComponentTypeInvalid";
    public const string WinFormsDesignerControlNotFound = "WinFormsDesigner_ControlNotFound";
    public const string WinFormsDesignerControlTypeInvalid = "WinFormsDesigner_ControlTypeInvalid";
    public const string WinFormsDesignerFieldNameAlreadyExists = "WinFormsDesigner_FieldNameAlreadyExists";
    public const string WinFormsDesignerHierarchyCycle = "WinFormsDesigner_HierarchyCycle";
    public const string WinFormsDesignerIdentifierRequired = "WinFormsDesigner_IdentifierRequired";
    public const string WinFormsDesignerInvalidExpression = "WinFormsDesigner_InvalidExpression";
    public const string WinFormsDesignerNameAlreadyExists = "WinFormsDesigner_NameAlreadyExists";
    public const string WinFormsDesignerNoInitializeComponent = "WinFormsDesigner_NoInitializeComponent";
    public const string WinFormsDesignerRenameAlreadyUsed = "WinFormsDesigner_RenameAlreadyUsed";
    public const string WinFormsDesignerRenameMustBeIdentifier = "WinFormsDesigner_RenameMustBeIdentifier";
    public const string WinFormsDesignerRootCannotBeCopied = "WinFormsDesigner_RootCannotBeCopied";
    public const string WinFormsDesignerRootCannotBeDeleted = "WinFormsDesigner_RootCannotBeDeleted";
    public const string WinFormsDesignerSelectAtLeastOneControl = "WinFormsDesigner_SelectAtLeastOneControl";
    public const string WinFormsDesignerSplitSharedFieldDeleteComponent = "WinFormsDesigner_SplitSharedFieldDeleteComponent";
    public const string WinFormsDesignerSplitSharedFieldDeleteControl = "WinFormsDesigner_SplitSharedFieldDeleteControl";
    public const string WinFormsDesignerSyntaxErrors = "WinFormsDesigner_SyntaxErrors";
    public const string WinFormsDesignerTargetFieldMissing = "WinFormsDesigner_TargetFieldMissing";
    public const string WinFormsDesignerTargetMethodMissing = "WinFormsDesigner_TargetMethodMissing";
    public const string WinFormsDesignerUnsupportedInitializationStatement = "WinFormsDesigner_UnsupportedInitializationStatement";
    public const string WinFormsDesignerZOrderMustSharedParent = "WinFormsDesigner_ZOrderMustSharedParent";
    public const string WinFormsDesignerZOrderUnsupported = "WinFormsDesigner_ZOrderUnsupported";
    public const string WinFormsMenuConstantInitializationOnly = "WinFormsMenu_ConstantInitializationOnly";
    public const string WinFormsMenuCustomItemType = "WinFormsMenu_CustomItemType";
    public const string WinFormsMenuDynamicText = "WinFormsMenu_DynamicText";
    public const string WinFormsMenuInvalidHierarchy = "WinFormsMenu_InvalidHierarchy";
    public const string WinFormsMenuItemCannotChangeType = "WinFormsMenu_ItemCannotChangeType";
    public const string WinFormsMenuItemFieldReference = "WinFormsMenu_ItemFieldReference";
    public const string WinFormsMenuItemNotInMenu = "WinFormsMenu_ItemNotInMenu";
    public const string WinFormsMenuItemsSharedOrCyclic = "WinFormsMenu_ItemsSharedOrCyclic";
    public const string WinFormsMenuNameAlreadyDeclared = "WinFormsMenu_NameAlreadyDeclared";
    public const string WinFormsMenuNamesMustBeUniqueIdentifiers = "WinFormsMenu_NamesMustBeUniqueIdentifiers";
    public const string WinFormsMenuOneConstantArgument = "WinFormsMenu_OneConstantArgument";
    public const string WinFormsMenuPropertyMustBeIdentifier = "WinFormsMenu_PropertyMustBeIdentifier";
    public const string WinFormsMenuSplitSharedFieldDeleteItem = "WinFormsMenu_SplitSharedFieldDeleteItem";
    public const string WinFormsMenuTextMustFitOnOneLine = "WinFormsMenu_TextMustFitOnOneLine";
    public const string WinFormsMenuUnknownParent = "WinFormsMenu_UnknownParent";
    public const string WinFormsToolStripConstantInitializationOnly = "WinFormsToolStrip_ConstantInitializationOnly";
    public const string WinFormsToolStripCustomItemType = "WinFormsToolStrip_CustomItemType";
    public const string WinFormsToolStripDynamicText = "WinFormsToolStrip_DynamicText";
    public const string WinFormsToolStripItemCannotChangeType = "WinFormsToolStrip_ItemCannotChangeType";
    public const string WinFormsToolStripItemFieldReference = "WinFormsToolStrip_ItemFieldReference";
    public const string WinFormsToolStripItemNotInStrip = "WinFormsToolStrip_ItemNotInStrip";
    public const string WinFormsToolStripItemsSharedOrCyclic = "WinFormsToolStrip_ItemsSharedOrCyclic";
    public const string WinFormsToolStripNameAlreadyDeclared = "WinFormsToolStrip_NameAlreadyDeclared";
    public const string WinFormsToolStripNamesMustBeUniqueIdentifiers = "WinFormsToolStrip_NamesMustBeUniqueIdentifiers";
    public const string WinFormsToolStripOneConstantArgument = "WinFormsToolStrip_OneConstantArgument";
    public const string WinFormsToolStripPropertyMustBeIdentifier = "WinFormsToolStrip_PropertyMustBeIdentifier";
    public const string WinFormsToolStripTextMustFitOnOneLine = "WinFormsToolStrip_TextMustFitOnOneLine";
    public const string WinFormsToolStripUnsupported = "WinFormsToolStrip_Unsupported";
    public const string WinFormsToolStripChooseType = "WinFormsToolStrip_ChooseType";
    public const string WinFormsToolStripButton = "WinFormsToolStrip_Button";
    public const string WinFormsToolStripLabel = "WinFormsToolStrip_Label";
    public const string WinFormsToolStripSplitButton = "WinFormsToolStrip_SplitButton";
    public const string WinFormsToolStripDropDownButton = "WinFormsToolStrip_DropDownButton";
    public const string WinFormsToolStripSeparator = "WinFormsToolStrip_Separator";
    public const string WinFormsToolStripComboBox = "WinFormsToolStrip_ComboBox";
    public const string WinFormsToolStripTextBox = "WinFormsToolStrip_TextBox";
    public const string WinFormsToolStripProgressBar = "WinFormsToolStrip_ProgressBar";
    public const string WinFormsToolStripStatusLabel = "WinFormsToolStrip_StatusLabel";
    public const string WinFormsToolStripMenuItem = "WinFormsToolStrip_MenuItem";
    public const string WinFormsDesignerEventDelegateTypeRequired = "WinFormsDesigner_EventDelegateTypeRequired";
    public const string WinFormsDesignerEventHandlerSyntaxErrors = "WinFormsDesigner_EventHandlerSyntaxErrors";
    public const string WinFormsDesignerGenericEventArgumentsUnsupported = "WinFormsDesigner_GenericEventArgumentsUnsupported";
    public const string WinFormsDesignerHandlerParameterCountMismatch = "WinFormsDesigner_HandlerParameterCountMismatch";
    public const string WinFormsDesignerPartialClassNotFound = "WinFormsDesigner_PartialClassNotFound";

    public const string EditorSmartTags = "Editor_SmartTags";
    public const string EditorSmartTagsNone = "Editor_SmartTagsNone";
    public const string EditorSmartTagsChanged = "Editor_SmartTagsChanged";
    public const string EditorSmartTagsFailed = "Editor_SmartTagsFailed";
    public const string EditorSmartTagAddImport = "Editor_SmartTagAddImport";
    public const string EditorSmartTagRename = "Editor_SmartTagRename";
    public const string EditorSmartTagExtractVariable = "Editor_SmartTagExtractVariable";
    public const string EditorSmartTagExtractMethod = "Editor_SmartTagExtractMethod";
    public const string EditorSmartTagTidyImports = "Editor_SmartTagTidyImports";

    public const string ResourceEditorAdd = "ResourceEditor_Add";
    public const string ResourceEditorApply = "ResourceEditor_Apply";
    public const string ResourceEditorXml = "ResourceEditor_Xml";
    public const string ResourceEditorBack = "ResourceEditor_Back";
    public const string ResourceEditorName = "ResourceEditor_Name";
    public const string ResourceEditorType = "ResourceEditor_Type";
    public const string ResourceEditorValue = "ResourceEditor_Value";
    public const string ResourceEditorComment = "ResourceEditor_Comment";
    public const string ResourceEditorInvalid = "ResourceEditor_Invalid";
    public const string ResourceEditorReadOnly = "ResourceEditor_ReadOnly";
    public const string ResourceEditorDuplicateName = "ResourceEditor_DuplicateName";
    public const string ResourceEditorInvalidValue = "ResourceEditor_InvalidValue";
    public const string ResourceEditorUnsupportedScalar = "ResourceEditor_UnsupportedScalar";
    public const string ResourceEditorEditFailed = "ResourceEditor_EditFailed";
    public const string DesignerView = "Designer_View";
    public const string EditorSmartTagsUnsupportedChanges = "Editor_SmartTagsUnsupportedChanges";
    public const string EditorVbDeclarations = "Editor_VbDeclarations";
    public const string EditorVbFormEvents = "Editor_VbFormEvents";
    public const string EditorVbGeneral = "Editor_VbGeneral";
    public const string EditorVbMembers = "Editor_VbMembers";
    public const string EditorVbNavigationFailed = "Editor_VbNavigationFailed";
    public const string EditorVbObjects = "Editor_VbObjects";
    public const string MenuEditorNewItem = "MenuEditor_NewItem";
    public const string MenuEditorParent = "MenuEditor_Parent";
    public const string MenuEditorSeparator = "MenuEditor_Separator";
    public const string MenuEditorTitle = "MenuEditor_Title";
    public const string MenuInlineBack = "MenuInline_Back";
    public const string MenuInlineEditText = "MenuInline_EditText";
    public const string MenuInlineOpenSubmenu = "MenuInline_OpenSubmenu";
    public const string MenuInlineTypeHere = "MenuInline_TypeHere";
    public const string MenuInlineUnsupported = "MenuInline_Unsupported";
    public const string NewSolutionChooseFolder = "NewSolution_ChooseFolder";
    public const string NewSolutionInvalidName = "NewSolution_InvalidName";
    public const string NewSolutionInvalidSolutionName = "NewSolution_InvalidSolutionName";
    public const string NewSolutionLocationRequired = "NewSolution_LocationRequired";
    public const string NewSolutionNameRequired = "NewSolution_NameRequired";
    public const string NewSolutionCreateFailed = "NewSolution_CreateFailed";
    public const string PropertyGridCollection = "PropertyGrid_Collection";
    public const string PropertyGridComponentReference = "PropertyGrid_ComponentReference";
    public const string PropertyGridName = "PropertyGrid_Name";
    public const string PropertyGridNone = "PropertyGrid_None";
    public const string PropertyGridOpenEditor = "PropertyGrid_OpenEditor";
    public const string PropertyGridOpenEditorFor = "PropertyGrid_OpenEditorFor";
    public const string PropertyGridExpandProperty = "PropertyGrid_ExpandProperty";
    public const string PropertyGridCollapseProperty = "PropertyGrid_CollapseProperty";
    public const string WinFormsCollectionInvalidColumn = "WinFormsCollection_InvalidColumn";
    public const string WinFormsCollectionInvalidEntry = "WinFormsCollection_InvalidEntry";
    public const string WinFormsCollectionNewItem = "WinFormsCollection_NewItem";
    public const string WinFormsCollectionUnsupported = "WinFormsCollection_Unsupported";
    public const string WinFormsColorEditorCustom = "WinFormsColorEditor_Custom";
    public const string WinFormsColorEditorDefault = "WinFormsColorEditor_Default";
    public const string WinFormsColorEditorHex = "WinFormsColorEditor_Hex";
    public const string WinFormsColorEditorKnown = "WinFormsColorEditor_Known";
    public const string WinFormsColorEditorPreview = "WinFormsColorEditor_Preview";
    public const string WinFormsColorEditorSystem = "WinFormsColorEditor_System";
    public const string WinFormsColorEditorTitle = "WinFormsColorEditor_Title";
    public const string WinFormsDesignerAlignSelection = "WinFormsDesigner_AlignSelection";
    public const string WinFormsDesignerCodeChanged = "WinFormsDesigner_CodeChanged";
    public const string WinFormsDesignerCodeUnavailable = "WinFormsDesigner_CodeUnavailable";
    public const string WinFormsDesignerComponents = "WinFormsDesigner_Components";
    public const string WinFormsDesignerDistributeSelection = "WinFormsDesigner_DistributeSelection";
    public const string WinFormsDesignerError = "WinFormsDesigner_Error";
    public const string WinFormsDesignerEvent = "WinFormsDesigner_Event";
    public const string WinFormsDesignerEventsHint = "WinFormsDesigner_EventsHint";
    public const string WinFormsDesignerHandler = "WinFormsDesigner_Handler";
    public const string WinFormsDesignerMixedValues = "WinFormsDesigner_MixedValues";
    public const string WinFormsDesignerObjects = "WinFormsDesigner_Objects";
    public const string WinFormsDesignerPreviewProblems = "WinFormsDesigner_PreviewProblems";
    public const string WinFormsDesignerProjectComponents = "WinFormsDesigner_ProjectComponents";
    public const string WinFormsDesignerNotDesignable = "WinFormsDesigner_NotDesignable";
    public const string WinFormsDesignerUserCodeFailed = "WinFormsDesigner_UserCodeFailed";
    public const string WinFormsDesignerPlaceholder = "WinFormsDesigner_Placeholder";
    public const string WinFormsDesignerDesignContextFailed = "WinFormsDesigner_DesignContextFailed";
    public const string WinFormsDesignerSelectedObjects = "WinFormsDesigner_SelectedObjects";
    public const string WinFormsDesignerTabOrder = "WinFormsDesigner_TabOrder";
    public const string WinFormsDesignerUnsupportedExpression = "WinFormsDesigner_UnsupportedExpression";
    public const string WinFormsDesignerLocalizableNeedsDefaultLanguage = "WinFormsDesigner_LocalizableNeedsDefaultLanguage";
    public const string WinFormsDesignerLocalizable = "WinFormsDesigner_Localizable";
    public const string WinFormsDesignerLanguage = "WinFormsDesigner_Language";
    public const string WinFormsDesignerLanguageDefault = "WinFormsDesigner_LanguageDefault";
    public const string WinFormsDesignerNotInLanguage = "WinFormsDesigner_NotInLanguage";
    public const string WinFormsDesignerResourcesUnreadable = "WinFormsDesigner_ResourcesUnreadable";
    public const string WinFormsDesignerResourcesNotReplaced = "WinFormsDesigner_ResourcesNotReplaced";
    public const string WinFormsDesignerLibraryComponents = "WinFormsDesigner_LibraryComponents";
    public const string WinFormsDesignerLibraryNotListed = "WinFormsDesigner_LibraryNotListed";
    public const string WinFormsDesignerDependencyListMissing = "WinFormsDesigner_DependencyListMissing";
    public const string WinFormsDesignerDependencyListUnreadable = "WinFormsDesigner_DependencyListUnreadable";
    public const string WinFormsDesignerPanelNotSelectable = "WinFormsDesigner_PanelNotSelectable";
    public const string WinFormsEditorCancel = "WinFormsEditor_Cancel";
    public const string WinFormsEditorInvalidColor = "WinFormsEditor_InvalidColor";
    public const string WinFormsEditorInvalidFont = "WinFormsEditor_InvalidFont";
    public const string WinFormsEditorOk = "WinFormsEditor_Ok";
    public const string WinFormsFontEditorBold = "WinFormsFontEditor_Bold";
    public const string WinFormsFontEditorFamily = "WinFormsFontEditor_Family";
    public const string WinFormsFontEditorItalic = "WinFormsFontEditor_Italic";
    public const string WinFormsFontEditorPreview = "WinFormsFontEditor_Preview";
    public const string WinFormsFontEditorSample = "WinFormsFontEditor_Sample";
    public const string WinFormsFontEditorSize = "WinFormsFontEditor_Size";
    public const string WinFormsFontEditorStrikeout = "WinFormsFontEditor_Strikeout";
    public const string WinFormsFontEditorTitle = "WinFormsFontEditor_Title";
    public const string WinFormsFontEditorUnderline = "WinFormsFontEditor_Underline";

    // Run, debug-start and editor status lines added with the F5 and smart-tag review.
    public const string EditorOnlyVbHtmlGenerated = "Editor_OnlyVbHtmlGenerated";
    public const string EditorSelectStatementsFirst = "Editor_SelectStatementsFirst";
    public const string EditorSelectExpressionFirst = "Editor_SelectExpressionFirst";
    public const string EditorChangeNotWritten = "Editor_ChangeNotWritten";
    public const string EditorSmartTagsNoDocumentArea = "Editor_SmartTagsNoDocumentArea";
    public const string StatusNoBuildOutput = "Status_NoBuildOutput";
    public const string BuildOutputIncomplete = "Build_OutputIncomplete";
    public const string BuildBinaryLogIncomplete = "Build_BinaryLogIncomplete";
    public const string StatusBuildRequiresAnotherPlatform = "Status_BuildRequiresAnotherPlatform";
    public const string DebugStarting = "Debug_Starting";
    public const string DebugBuilding = "Debug_Building";
    public const string DebugBannerStarting = "Debug_BannerStarting";
    public const string DebugNoProject = "Debug_NoProject";
    public const string DebugBuildFailed = "Debug_BuildFailed";
    public const string DebugNoAssembly = "Debug_NoAssembly";
    public const string DebugSourceUnavailable = "Debug_SourceUnavailable";
    public const string DebugSourceLinkTitle = "Debug_SourceLinkTitle";
    public const string DebugSourceLinkPrompt = "Debug_SourceLinkPrompt";
    public const string DebugSourceLinkDownload = "Debug_SourceLinkDownload";

    // Visual Studio Windows desktop projects retargeted onto Basalt.Forms.
    public const string BuildWindowsDesktopSourcesMissing = "Build_WindowsDesktopSourcesMissing";
    public const string BuildWindowsDesktopPackageMissing = "Build_WindowsDesktopPackageMissing";
    public const string BuildWindowsDesktopCompatibilityFileMissing = "Build_WindowsDesktopCompatibilityFileMissing";
    public const string BuildLegacyWindowsFormsProject = "Build_LegacyWindowsFormsProject";
    public const string BuildWindowsComReferenceDeclared = "Build_WindowsComReferenceDeclared";
    public const string BuildWindowsWpfDeclared = "Build_WindowsWpfDeclared";

    // Problems, Output and Search panels: toolbars, filters and the search literals.
    public const string ProblemsErrors = "Problems_Errors";
    public const string ProblemsWarnings = "Problems_Warnings";
    public const string ProblemsMessages = "Problems_Messages";
    public const string ProblemsErrorsCount = "Problems_ErrorsCount";
    public const string ProblemsWarningsCount = "Problems_WarningsCount";
    public const string ProblemsMessagesCount = "Problems_MessagesCount";
    public const string ProblemsFilter = "Problems_Filter";
    public const string ProblemsNoMatch = "Problems_NoMatch";
    public const string OutputClear = "Output_Clear";
    public const string OutputWordWrap = "Output_WordWrap";
    public const string OutputScrollToEnd = "Output_ScrollToEnd";
    public const string SearchFind = "Search_Find";
    public const string SearchReplaceWith = "Search_ReplaceWith";
    public const string SearchReplaceAll = "Search_ReplaceAll";
    public const string SearchFileTypes = "Search_FileTypes";
    public const string SearchMatchCase = "Search_MatchCase";
    public const string SearchWholeWord = "Search_WholeWord";
    public const string SearchUseRegex = "Search_UseRegex";
    public const string SearchSearching = "Search_Searching";
    public const string SearchOpenSolutionFirst = "Search_OpenSolutionFirst";
    public const string SearchNoResults = "Search_NoResults";
    public const string SearchProgress = "Search_Progress";
    public const string SearchResults = "Search_Results";
    public const string SearchReplaced = "Search_Replaced";
    public const string SearchEmpty = "Search_Empty";
    public const string SearchFileMatches = "Search_FileMatches";

    // Phase 2b panels: toolbox filter, panel tooltips and empty states.
    public const string ToolboxFilterWatermark = "Toolbox_FilterWatermark";
    public const string ToolboxFilterTip = "Toolbox_FilterTip";
    public const string ToolboxNoMatches = "Toolbox_NoMatches";
    public const string OutlineCollapseAll = "Outline_CollapseAll";
    public const string OutlineExpandAll = "Outline_ExpandAll";
    public const string OutlineGoTo = "Outline_GoTo";
    public const string ElementTreeEmpty = "ElementTree_Empty";
    public const string DatabaseNoTables = "Database_NoTables";
    public const string WatchAddExpression = "Watch_AddExpression";
    public const string WatchValueUnavailable = "Watch_ValueUnavailable";
    public const string BreakpointHitCountInvalid = "BreakpointCondition_HitCountInvalid";
    public const string BreakpointConditionExample = "BreakpointCondition_Example";
    public const string BreakpointWhen = "Breakpoint_When";
    public const string BreakpointRemove = "Breakpoint_Remove";
    public const string BreakpointGoTo = "Breakpoint_GoTo";
    public const string BreakpointAddCondition = "Breakpoint_AddCondition";
    public const string BreakpointEditCondition = "Breakpoint_EditCondition";
    public const string ReferencesCount = "References_Count";
    public const string ReferencesNoneTo = "References_NoneTo";
    public const string ReferencesEmpty = "References_Empty";
    public const string ReferencesNone = "References_None";
    public const string BranchRemote = "Branch_Remote";
    public const string BranchLocal = "Branch_Local";
    public const string BranchDelete = "Branch_Delete";
    public const string BranchMerge = "Branch_Merge";
    public const string BranchCreate = "Branch_Create";
    public const string BranchNewName = "Branch_NewName";
    public const string GitHistoryEmpty = "Git_HistoryEmpty";
    public const string GitDiffTabChanges = "Git_DiffTab_Changes";
    public const string GitDiffTabStaged = "Git_DiffTab_Staged";
    public const string GitDiffTabCommitFile = "Git_DiffTab_CommitFile";
    public const string GitHistoryTitle = "Git_History_Title";
    public const string GitHistoryLoading = "Git_History_Loading";
    public const string GitHistoryNoFiles = "Git_History_NoFiles";
    public const string GitHistoryParents = "Git_History_Parents";
    public const string GitHistoryNoCommit = "Git_History_NoCommit";
    public const string GitHistoryReadFailed = "Git_History_ReadFailed";
    public const string GitDiffFailed = "Git_Diff_Failed";
    public const string GitDiffNotWatched = "Git_Diff_NotWatched";
    public const string GitCommandFailed = "Git_CommandFailed";
    public const string GitRelativeNow = "Git_Relative_Now";
    public const string GitRelativeMinutes = "Git_Relative_Minutes";
    public const string GitRelativeHours = "Git_Relative_Hours";
    public const string GitRelativeDays = "Git_Relative_Days";
    public const string GitRelativeWeeks = "Git_Relative_Weeks";
    public const string GitRelativeMonths = "Git_Relative_Months";
    public const string GitRelativeYears = "Git_Relative_Years";
    public const string GitStageSomething = "Git_StageSomething";
    public const string GitWriteMessageFirst = "Git_WriteMessageFirst";
    public const string GitUpToDate = "Git_UpToDate";
    public const string GitNotPublished = "Git_NotPublished";
    public const string GitNoBranch = "Git_NoBranch";
    public const string GitCopyPath = "Git_CopyPath";
    public const string GitDiscardChanges = "Git_DiscardChanges";
    public const string GitOpenFile = "Git_OpenFile";
    public const string GitOpenDiff = "Git_OpenDiff";
    public const string GitStage = "Git_Stage";
    public const string GitUnstage = "Git_Unstage";
    public const string GitChanges = "Git_Changes";
    public const string GitStaged = "Git_Staged";
    public const string GitUnstageAll = "Git_UnstageAll";
    public const string GitStageAll = "Git_StageAll";
    public const string GitAmend = "Git_Amend";
    public const string GitCommit = "Git_Commit";
    public const string GitAmendLast = "Git_AmendLast";
    public const string GitCommitMessage = "Git_CommitMessage";
    public const string GitNotARepository = "Git_NotARepository";
    public const string GitNoSolution = "Git_NoSolution";
    public const string GitNotInstalled = "Git_NotInstalled";
    public const string TestsSummary = "Tests_Summary";
    public const string TestsCount = "Tests_Count";
    public const string TestsRunning = "Tests_Running";
    public const string TestsNoClass = "Tests_NoClass";
    public const string TestsCopyFailure = "Tests_CopyFailure";
    public const string TestsCopyName = "Tests_CopyName";
    public const string TestsOpenSource = "Tests_OpenSource";
    public const string TestsRun = "Tests_Run";
    public const string TestsDebug = "Tests_Debug";
    public const string TestsRunFailed = "Tests_RunFailed";
    public const string TestsRunSelected = "Tests_RunSelected";
    public const string TestsRunAll = "Tests_RunAll";
    public const string TestsNoneDiscovered = "Tests_NoneDiscovered";
    public const string TestsFilterWatermark = "Tests_FilterWatermark";
    public const string TestsFilterPassed = "Tests_FilterPassed";
    public const string TestsFilterFailed = "Tests_FilterFailed";
    public const string TestsFilterNotRun = "Tests_FilterNotRun";
    public const string TestsShown = "Tests_Shown";
    public const string TestsFilterSkipped = "Tests_FilterSkipped";
    public const string AiApply = "Ai_Apply";
    public const string AiAssistant = "Ai_Assistant";
    public const string AiYou = "Ai_You";
    public const string AiNoAssistant = "Ai_NoAssistant";
    public const string AiClearTip = "Ai_ClearTip";
    public const string AiClear = "Ai_Clear";
    public const string AiSendTip = "Ai_SendTip";
    public const string AiSend = "Ai_Send";
    public const string AiStop = "Ai_Stop";
    public const string AiStopTip = "Ai_StopTip";
    public const string AiAskPlaceholder = "Ai_AskPlaceholder";
    public const string AiActionDocument = "Ai_Action_Document";
    public const string AiActionTests = "Ai_Action_Tests";
    public const string AiActionFix = "Ai_Action_Fix";
    public const string AiActionExplain = "Ai_Action_Explain";
    public const string AiActionAsk = "Ai_Action_Ask";
    public const string AiNoticeFallback = "Ai_Notice_Fallback";
    public const string AiNoticeRefusal = "Ai_Notice_Refusal";
    public const string AiNoticeRefusalCategory = "Ai_Notice_RefusalCategory";
    public const string AiNoticeTruncated = "Ai_Notice_Truncated";
    public const string AiNoticeTruncatedTool = "Ai_Notice_TruncatedTool";
    public const string AiNoticeRoundLimit = "Ai_Notice_RoundLimit";
    public const string AiToolUsed = "Ai_Tool_Used";
    public const string AiToolFailed = "Ai_Tool_Failed";
    public const string AiChangesTitle = "Ai_Changes_Title";
    public const string AiChangesTitlePlain = "Ai_Changes_TitlePlain";
    public const string AiChangeAccept = "Ai_Change_Accept";
    public const string AiChangeReject = "Ai_Change_Reject";
    public const string AiChangeAcceptAll = "Ai_Change_AcceptAll";
    public const string AiChangeRejectAll = "Ai_Change_RejectAll";
    public const string AiChangeAccepted = "Ai_Change_Accepted";
    public const string AiChangeRejected = "Ai_Change_Rejected";
    public const string AiChangeNotApplied = "Ai_Change_NotApplied";
    public const string AiChangeNewFile = "Ai_Change_NewFile";
    public const string AiChangeApplying = "Ai_Change_Applying";
    public const string AiChangeCompare = "Ai_Change_Compare";
    public const string AiCompareTitle = "Ai_Compare_Title";
    public const string AiCompareBefore = "Ai_Compare_Before";
    public const string AiCompareAfter = "Ai_Compare_After";
    public const string AiCompareClose = "Ai_Compare_Close";
    public const string AgentNotFound = "Agent_NotFound";
    public const string AgentConnected = "Agent_Connected";
    public const string AgentSignInTitle = "Agent_SignInTitle";
    public const string MenuToolsClaudeCode = "Menu_Tools_ClaudeCode";
    public const string MenuToolsCodex = "Menu_Tools_Codex";
    public const string MenuToolsClaudeSignIn = "Menu_Tools_ClaudeSignIn";
    public const string MenuToolsCodexSignIn = "Menu_Tools_CodexSignIn";
    public const string AiStopped = "Ai_Stopped";
    public const string AiErrorKeyRefused = "Ai_Error_KeyRefused";
    public const string AiErrorRateLimited = "Ai_Error_RateLimited";
    public const string AiErrorStatus = "Ai_Error_Status";
    public const string AiNoticeNewConversation = "Ai_Notice_NewConversation";
    public const string AiNoticeContextFull = "Ai_Notice_ContextFull";
    public const string AiApplyTitle = "Ai_Apply_Title";
    public const string AiApplyNoEditor = "Ai_Apply_NoEditor";
    public const string AiNeedsKey = "Ai_NeedsKey";
    public const string AiStatusModel = "Ai_Status_Model";
    public const string AiNoAssistantLead = "Ai_NoAssistantLead";
    public const string AiOpenSettings = "Ai_OpenSettings";
    public const string SettingsAiModelHint = "Settings_Ai_ModelHint";
    public const string ProblemsErrorsCountOne = "Problems_ErrorsCountOne";
    public const string ProblemsWarningsCountOne = "Problems_WarningsCountOne";
    public const string ProblemsMessagesCountOne = "Problems_MessagesCountOne";
    public const string MenuFileMakeExecutable = "MenuFile_MakeExecutable";
    public const string MakeExeTitle = "MakeExe_Title";
    public const string MakeExeTargets = "MakeExe_Targets";
    public const string MakeExeOutputFolder = "MakeExe_OutputFolder";
    public const string MakeExeOutputHint = "MakeExe_OutputHint";
    public const string MakeExeConfiguration = "MakeExe_Configuration";
    public const string MakeExeMake = "MakeExe_Make";
    public const string MakeExeCancel = "MakeExe_Cancel";
    public const string MakeExeNeedTarget = "MakeExe_NeedTarget";
    public const string MakeExeTargetWinX64 = "MakeExe_Target_WinX64";
    public const string MakeExeTargetWinArm64 = "MakeExe_Target_WinArm64";
    public const string MakeExeTargetMacArm64 = "MakeExe_Target_MacArm64";
    public const string MakeExeTargetMacX64 = "MakeExe_Target_MacX64";
    public const string MakeExeTargetLinuxX64 = "MakeExe_Target_LinuxX64";
    public const string MakeExeTargetLinuxArm64 = "MakeExe_Target_LinuxArm64";
    public const string MakeExePublishing = "MakeExe_Publishing";
    public const string MakeExeProduced = "MakeExe_Produced";
    public const string MakeExeMissingOutput = "MakeExe_MissingOutput";
    public const string MakeExeIconNotIcns = "MakeExe_IconNotIcns";
    public const string StatusMakeExeRunning = "Status_MakeExeRunning";
    public const string StatusMakeExeDone = "Status_MakeExeDone";
    public const string StatusMakeExeFailed = "Status_MakeExeFailed";
    public const string StatusMakeExeStopped = "Status_MakeExeStopped";
    public const string StatusMakeExeInterrupted = "Status_MakeExeInterrupted";
    public const string MakeExeUnsignedBundle = "MakeExe_UnsignedBundle";
    public const string MakeExeAssemblyNameFallback = "MakeExe_AssemblyNameFallback";
    public const string MakeExeFailedExit = "MakeExe_FailedExit";
    public const string MakeExeNuGetHint = "MakeExe_NuGetHint";
    public const string StatusMakeExeBusy = "Status_MakeExeBusy";
    public const string SearchFileMatchesOne = "Search_FileMatchesOne";
    public const string SearchInvalidPattern = "Search_InvalidPattern";
    public const string SearchCancelled = "Search_Cancelled";
    public const string SearchScopeSolution = "Search_ScopeSolution";
    public const string SearchScopeProject = "Search_ScopeProject";
    public const string SearchReplaceOne = "Search_ReplaceOne";
    public const string SearchFindNext = "Search_FindNext";
    public const string SearchFindPrevious = "Search_FindPrevious";
    public const string SearchClose = "Search_Close";
    public const string SearchNoMatches = "Search_NoMatches";
    public const string SearchMatchPosition = "Search_MatchPosition";
    public const string SearchReplacedMatches = "Search_ReplacedMatches";
    public const string ToolObjectBrowser = "Tool_ObjectBrowser";
    public const string ObjectBrowserLibraryTip = "ObjectBrowser_LibraryTip";
    public const string ObjectBrowserRefresh = "ObjectBrowser_Refresh";
    public const string ObjectBrowserSearchPlaceholder = "ObjectBrowser_SearchPlaceholder";
    public const string ObjectBrowserInherited = "ObjectBrowser_Inherited";
    public const string ObjectBrowserInheritedTip = "ObjectBrowser_InheritedTip";
    public const string ObjectBrowserTypes = "ObjectBrowser_Types";
    public const string ObjectBrowserMembers = "ObjectBrowser_Members";
    public const string ObjectBrowserCopySignature = "ObjectBrowser_CopySignature";
    public const string ObjectBrowserGoToSource = "ObjectBrowser_GoToSource";
    public const string ObjectBrowserEmpty = "ObjectBrowser_Empty";
    public const string ObjectBrowserNoMatches = "ObjectBrowser_NoMatches";
    public const string ObjectBrowserAllLibraries = "ObjectBrowser_AllLibraries";
    public const string ObjectBrowserSelectType = "ObjectBrowser_SelectType";
    public const string ObjectBrowserMemberOf = "ObjectBrowser_MemberOf";
    public const string ObjectBrowserNamespace = "ObjectBrowser_Namespace";
    public const string ObjectBrowserAssembly = "ObjectBrowser_Assembly";
    public const string ObjectBrowserFromMetadata = "ObjectBrowser_FromMetadata";
    public const string ToolImmediate = "Tool_Immediate";
    public const string ImmediateClear = "Immediate_Clear";
    public const string ImmediatePrompt = "Immediate_Prompt";
    public const string ImmediateRunning = "Immediate_Running";
    public const string ImmediateNoValue = "Immediate_NoValue";
    public const string ImmediateTimedOut = "Immediate_TimedOut";
    public const string ImmediateExited = "Immediate_Exited";
    public const string ImmediateStartFailed = "Immediate_StartFailed";
    public const string ImmediateBuilding = "Immediate_Building";
    public const string ImmediateBuildFailed = "Immediate_BuildFailed";
    public const string ObjectBrowserTypesCapped = "ObjectBrowser_TypesCapped";
    public const string ImmediateOutputTruncated = "Immediate_OutputTruncated";
    public const string ImmediateSessionEnded = "Immediate_SessionEnded";
    public const string ImmediateNoStatements = "Immediate_NoStatements";
    public const string ImmediateAssignmentUnavailable = "Immediate_AssignmentUnavailable";
    public const string ImmediateAssignmentUncertain = "Immediate_AssignmentUncertain";
    public const string ImmediateAssignmentInterrupted = "Immediate_AssignmentInterrupted";
    public const string ImmediateEvaluationUncertain = "Immediate_EvaluationUncertain";
    public const string ImmediateBuildBusy = "Immediate_BuildBusy";
    public const string ImmediateStale = "Immediate_Stale";
    public const string ImmediateNoRuntime = "Immediate_NoRuntime";
    public const string ImmediateStopped = "Immediate_Stopped";
    public const string ImmediateStop = "Immediate_Stop";
    public const string ImmediateOutputIncomplete = "Immediate_OutputIncomplete";
    public const string StatusWaitingForBuild = "Status_WaitingForBuild";
    public const string StatusBuildAlreadyWaiting = "Status_BuildAlreadyWaiting";
    public const string GateBuild = "Gate_Build";
    public const string GatePublish = "Gate_Publish";
    public const string GateImmediate = "Gate_Immediate";
    public const string GateTests = "Gate_Tests";
    public const string SettingsAiInline = "Settings_Ai_Inline";
    public const string SettingsAiInlineNote = "Settings_Ai_InlineNote";
    public const string SettingsAiInlineModel = "Settings_Ai_InlineModel";
    public const string SettingsAiInlineModelHint = "Settings_Ai_InlineModelHint";
    public const string InlineFailed = "Inline_Failed";
    public const string InlineMoreLine = "Inline_MoreLine";
    public const string InlineMoreLines = "Inline_MoreLines";

    public const string ToolWatch = "Tool_Watch";

    public const string ExplorerNewFileTitle = "Explorer_NewFile_Title";
    public const string ExplorerNewFilePrompt = "Explorer_NewFile_Prompt";
    public const string ExplorerNewFolderTitle = "Explorer_NewFolder_Title";
    public const string ExplorerNewFolderPrompt = "Explorer_NewFolder_Prompt";
    public const string ExplorerRenameTitle = "Explorer_Rename_Title";
    public const string ExplorerRenamePrompt = "Explorer_Rename_Prompt";
    public const string ExplorerRenameClassTitle = "Explorer_RenameClass_Title";
    public const string ExplorerRenameClassPrompt = "Explorer_RenameClass_Prompt";
    public const string ExplorerDeleteTitle = "Explorer_Delete_Title";
    public const string ExplorerDeleteFileMessage = "Explorer_Delete_FileMessage";
    public const string ExplorerDeleteFolderMessage = "Explorer_Delete_FolderMessage";
    public const string ExplorerDeleteFileMessageUnsaved = "Explorer_Delete_FileMessageUnsaved";
    public const string ExplorerDeleteFolderMessageUnsaved = "Explorer_Delete_FolderMessageUnsaved";
    public const string ExplorerDeleteConfirm = "Explorer_Delete_Confirm";
    public const string ExplorerNameEmpty = "Explorer_NameEmpty";
    public const string ExplorerNameExists = "Explorer_NameExists";
    public const string ExplorerNameInvalid = "Explorer_NameInvalid";
    public const string ExplorerOperationFailed = "Explorer_OperationFailed";
    public const string ExplorerSaveProjectBeforeMoving = "Explorer_SaveProjectBeforeMoving";
    public const string ExplorerBlockedWhileDebugging = "Explorer_BlockedWhileDebugging";
    public const string ExplorerAddNewItem = "Explorer_AddNewItem";
    public const string ExplorerCut = "Explorer_Cut";
    public const string ExplorerCopy = "Explorer_Copy";
    public const string ExplorerPaste = "Explorer_Paste";
    public const string ExplorerExcludeFromProject = "Explorer_ExcludeFromProject";
    public const string ExplorerIncludeInProject = "Explorer_IncludeInProject";
    public const string ExplorerMoveIntoItself = "Explorer_MoveIntoItself";
    public const string ExplorerCopySuffix = "Explorer_CopySuffix";
    public const string ExplorerNotInProject = "Explorer_NotInProject";
    public const string ExplorerNotSdkProject = "Explorer_NotSdkProject";
    public const string ExplorerHandWrittenItem = "Explorer_HandWrittenItem";
    public const string ExplorerClipboardGone = "Explorer_ClipboardGone";
    public const string ExplorerCopyIntoItself = "Explorer_CopyIntoItself";

    // Save/Don't Save/Cancel, asked whenever a dirty document is about to be
    // closed: a tab's own close, Close All and friends, opening another
    // solution, New Project and quitting.
    public const string SaveChangesTitle = "SaveChanges_Title";
    public const string SaveChangesMessageOne = "SaveChanges_MessageOne";
    public const string SaveChangesMessageMany = "SaveChanges_MessageMany";
    public const string SaveChangesSave = "SaveChanges_Save";
    public const string SaveChangesDontSave = "SaveChanges_DontSave";

    // Shown instead of closing the document when its save failed (a
    // read-only file, say): the text stays in the tab rather than being
    // lost, and the user is told why it was not saved.
    public const string DesignerSaveMultipleEdits = "Designer_SaveMultipleEdits";
    public const string DesignerSaveDiskConflict = "Designer_SaveDiskConflict";
    public const string DesignerSaveRecovery = "Designer_SaveRecovery";
    public const string WinFormsSaveReadOnly = "WinForms_SaveReadOnly";
    public const string SaveChangesReadOnlyFile = "SaveChanges_ReadOnlyFile";
    public const string SaveChangesSaveFailedTitle = "SaveChanges_SaveFailedTitle";
    public const string SaveChangesSaveFailedMessage = "SaveChanges_SaveFailedMessage";
    public const string DocumentCopySuggestedName = "DocumentCopy_SuggestedName";
    public const string DocumentCopyDestinationExists = "DocumentCopy_DestinationExists";

    // WinForms designer smart tag: the Visual Studio style glyph a selected control with
    // tasks shows at the top-right corner of its selection, and its "<Type> Tasks" flyout.
    public const string WinFormsSmartTagTasksHeader = "WinFormsSmartTag_TasksHeader";
    public const string WinFormsSmartTagInsertStandardItems = "WinFormsSmartTag_InsertStandardItems";
    public const string WinFormsSmartTagEditItems = "WinFormsSmartTag_EditItems";
    public const string WinFormsSmartTagDock = "WinFormsSmartTag_Dock";
    public const string WinFormsSmartTagDockInParent = "WinFormsSmartTag_DockInParent";
    public const string WinFormsSmartTagUndockInParent = "WinFormsSmartTag_UndockInParent";
    public const string WinFormsSmartTagSizeMode = "WinFormsSmartTag_SizeMode";
    public const string WinFormsSmartTagAddTab = "WinFormsSmartTag_AddTab";
    public const string WinFormsSmartTagRemoveTab = "WinFormsSmartTag_RemoveTab";

    // "Select Resource" dialog for Image, BackgroundImage, InitialImage, ErrorImage
    // and Icon properties: Visual Studio's Local resource / Project resource file choice.
    public const string WinFormsImageDialogTitle = "WinFormsImageDialog_Title";
    public const string WinFormsImageDialogLocalResource = "WinFormsImageDialog_LocalResource";
    public const string WinFormsImageDialogProjectResource = "WinFormsImageDialog_ProjectResource";
    public const string WinFormsImageDialogImport = "WinFormsImageDialog_Import";
    public const string WinFormsImageDialogClear = "WinFormsImageDialog_Clear";
    public const string WinFormsImageDialogImageFiles = "WinFormsImageDialog_ImageFiles";
    public const string WinFormsImageDialogImportFailed = "WinFormsImageDialog_ImportFailed";
    public const string WinFormsImageDialogInvalidFormat = "WinFormsImageDialog_InvalidFormat";
    public const string WinFormsImageDialogProjectImportFailed = "WinFormsImageDialog_ProjectImportFailed";

    // Project > Add Window… dialog: asks for the new window's class name,
    // namespace and title before writing the Avalonia window to disk.
    // (NewWindowTitle, NewWindowClassName, NewWindowNamespace and
    // NewWindowWindowTitle are declared once already, above.)
    public const string NewWindowHeading = "NewWindow_Heading";
    public const string NewWindowClassNamePlaceholder = "NewWindow_ClassNamePlaceholder";
    public const string NewWindowNamespacePlaceholder = "NewWindow_NamespacePlaceholder";
    public const string NewWindowWindowTitlePlaceholder = "NewWindow_WindowTitlePlaceholder";
    public const string NewWindowNameRequired = "NewWindow_NameRequired";
    public const string NewWindowNameInvalid = "NewWindow_NameInvalid";

    // Add New Item (Solution Explorer and Project), and the File > Open filter.
    public const string AddItemTitle = "AddItem_Title";
    public const string AddItemTemplates = "AddItem_Templates";
    public const string AddItemName = "AddItem_Name";
    public const string AddItemCreate = "AddItem_Create";
    public const string AddItemNameInvalid = "AddItem_NameInvalid";
    public const string AddItemClass = "AddItem_Class";
    public const string AddItemModule = "AddItem_Module";
    public const string AddItemInterface = "AddItem_Interface";
    public const string AddItemWindowsForm = "AddItem_WindowsForm";
    public const string AddItemUserControl = "AddItem_UserControl";
    public const string AddItemEmptyFile = "AddItem_EmptyFile";
    public const string OpenFilterSolutions = "Open_Filter_Solutions";

    // Project Properties dialog
    public const string ProjectPropertiesTitle = "ProjectProperties_Title";
    public const string ProjectPropertiesSave = "ProjectProperties_Save";
    // Project Properties: categories
    public const string ProjectPropertiesCategoryApplication = "ProjectProperties_Category_Application";
    public const string ProjectPropertiesCategoryCompile = "ProjectProperties_Category_Compile";
    public const string ProjectPropertiesCategoryAdvanced = "ProjectProperties_Category_Advanced";
    public const string ProjectPropertiesCategoryReferences = "ProjectProperties_Category_References";
    public const string ProjectPropertiesCategoryDebug = "ProjectProperties_Category_Debug";
    public const string ProjectPropertiesCategoryPublish = "ProjectProperties_Category_Publish";
    // Project Properties: fields
    public const string ProjectPropertiesAssemblyName = "ProjectProperties_AssemblyName";
    public const string ProjectPropertiesRootNamespace = "ProjectProperties_RootNamespace";
    public const string ProjectPropertiesRootNamespaceHelp = "ProjectProperties_RootNamespaceHelp";
    public const string ProjectPropertiesOutputType = "ProjectProperties_OutputType";
    public const string ProjectPropertiesStartupObject = "ProjectProperties_StartupObject";
    public const string ProjectPropertiesStartupObjectHelp = "ProjectProperties_StartupObjectHelp";
    public const string ProjectPropertiesTargetFramework = "ProjectProperties_TargetFramework";
    public const string ProjectPropertiesOptionStrict = "ProjectProperties_OptionStrict";
    public const string ProjectPropertiesOptionStrictHelp = "ProjectProperties_OptionStrictHelp";
    public const string ProjectPropertiesOptionExplicit = "ProjectProperties_OptionExplicit";
    public const string ProjectPropertiesOptionExplicitHelp = "ProjectProperties_OptionExplicitHelp";
    public const string ProjectPropertiesOptionInfer = "ProjectProperties_OptionInfer";
    public const string ProjectPropertiesOptionInferHelp = "ProjectProperties_OptionInferHelp";
    public const string ProjectPropertiesOptionCompare = "ProjectProperties_OptionCompare";
    public const string ProjectPropertiesOptionCompareHelp = "ProjectProperties_OptionCompareHelp";
    public const string ProjectPropertiesConditionalConstants = "ProjectProperties_ConditionalConstants";
    public const string ProjectPropertiesConditionalConstantsHelp = "ProjectProperties_ConditionalConstantsHelp";
    public const string ProjectPropertiesSuppressedWarnings = "ProjectProperties_SuppressedWarnings";
    public const string ProjectPropertiesSuppressedWarningsHelp = "ProjectProperties_SuppressedWarningsHelp";
    public const string ProjectPropertiesTreatWarningsAsErrors = "ProjectProperties_TreatWarningsAsErrors";
    public const string ProjectPropertiesGenerateXmlDocumentation = "ProjectProperties_GenerateXmlDocumentation";
    public const string ProjectPropertiesNullable = "ProjectProperties_Nullable";
    public const string ProjectPropertiesPackages = "ProjectProperties_Packages";
    public const string ProjectPropertiesPackageId = "ProjectProperties_PackageId";
    public const string ProjectPropertiesVersion = "ProjectProperties_Version";
    public const string ProjectPropertiesAddPackage = "ProjectProperties_AddPackage";
    public const string ProjectPropertiesRemovePackage = "ProjectProperties_RemovePackage";
    public const string ProjectPropertiesProjects = "ProjectProperties_Projects";
    public const string ProjectPropertiesCommandLineArguments = "ProjectProperties_CommandLineArguments";
    public const string ProjectPropertiesWorkingDirectory = "ProjectProperties_WorkingDirectory";
    public const string ProjectPropertiesApplicationUrl = "ProjectProperties_ApplicationUrl";
    public const string ProjectPropertiesApplicationUrlHelp = "ProjectProperties_ApplicationUrlHelp";
    public const string ProjectPropertiesLaunchBrowser = "ProjectProperties_LaunchBrowser";
    public const string ProjectPropertiesEnvironmentVariables = "ProjectProperties_EnvironmentVariables";
    public const string ProjectPropertiesEnvironmentVariablesHelp = "ProjectProperties_EnvironmentVariablesHelp";
    public const string ProjectPropertiesRuntimeIdentifier = "ProjectProperties_RuntimeIdentifier";
    public const string ProjectPropertiesRuntimeIdentifierHelp = "ProjectProperties_RuntimeIdentifierHelp";
    public const string ProjectPropertiesSelfContained = "ProjectProperties_SelfContained";
    public const string ProjectPropertiesSelfContainedHelp = "ProjectProperties_SelfContainedHelp";
    public const string ProjectPropertiesTrimUnusedCode = "ProjectProperties_TrimUnusedCode";
    // About window
    public const string AboutVersion = "About_Version";
    public const string AboutDescription = "About_Description";
    public const string AboutLicence = "About_Licence";
    public const string AboutCopyDetails = "About_CopyDetails";
    // Change Signature dialog
    public const string ChangeSignatureTitle = "ChangeSignature_Title";
    public const string ChangeSignatureAddParameter = "ChangeSignature_AddParameter";
    public const string ChangeSignatureApply = "ChangeSignature_Apply";
    public const string ChangeSignatureNamePlaceholder = "ChangeSignature_NamePlaceholder";
    public const string ChangeSignatureAdd = "ChangeSignature_Add";
    public const string ChangeSignaturePass = "ChangeSignature_Pass";
    // Breakpoint condition dialog
    public const string BreakpointConditionEveryTime = "BreakpointCondition_EveryTime";
    public const string BreakpointConditionStopWhenTrue = "BreakpointCondition_StopWhenTrue";
    public const string BreakpointConditionStopWhenTrueHelp = "BreakpointCondition_StopWhenTrueHelp";
    public const string BreakpointConditionHitCount = "BreakpointCondition_HitCount";
    public const string BreakpointConditionHitCountHelp = "BreakpointCondition_HitCountHelp";
    public const string BreakpointConditionEvaluates = "BreakpointCondition_Evaluates";
    // Breakpoint margin menu
    public const string BreakpointRemoveMenu = "Breakpoint_RemoveMenu";
    public const string BreakpointAddMenu = "Breakpoint_AddMenu";
    public const string BreakpointCondition = "Breakpoint_Condition";
    public const string BreakpointRunToHere = "Breakpoint_RunToHere";
    // Refactoring preview dialog
    public const string RefactoringPreviewDefaultTitle = "RefactoringPreview_DefaultTitle";
    public const string RefactoringPreviewApply = "RefactoringPreview_Apply";
    public const string DebugBannerStop = "Debug_BannerStop";

    // MainWindow: operations, designer and debug banner
    public const string OperationStopping = "Operation_Stopping";
    public const string DesignerCannotShow = "Designer_CannotShow";
    public const string DebugBannerPaused = "Debug_BannerPaused";
    public const string DebugBannerRunning = "Debug_BannerRunning";
    public const string DebugBannerException = "Debug_BannerException";
    public const string DebugOutputException = "Debug_OutputException";
    public const string DebugAttachTimedOut = "Debug_AttachTimedOut";
    public const string DebugExited = "Debug_Exited";
    public const string DebugTerminalExited = "Debug_TerminalExited";
    public const string DebugTheProgram = "Debug_TheProgram";
    // MainWindow: refactoring prompts
    public const string RefactorExtractPartialTitle = "Refactor_ExtractPartial_Title";
    public const string RefactorExtractPartialPrompt = "Refactor_ExtractPartial_Prompt";
    public const string RefactorExtractPartialName = "Refactor_ExtractPartial_Name";
    public const string RefactorExtractConstantTitle = "Refactor_ExtractConstant_Title";
    public const string RefactorExtractConstantPrompt = "Refactor_ExtractConstant_Prompt";
    public const string RefactorExtractConstantName = "Refactor_ExtractConstant_Name";
    public const string RefactorExtractMethodTitle = "Refactor_ExtractMethod_Title";
    public const string RefactorExtractMethodPrompt = "Refactor_ExtractMethod_Prompt";
    public const string RefactorExtractMethodName = "Refactor_ExtractMethod_Name";
    public const string RefactorExtractVariableTitle = "Refactor_ExtractVariable_Title";
    public const string RefactorExtractVariablePrompt = "Refactor_ExtractVariable_Prompt";
    public const string RefactorExtractVariableName = "Refactor_ExtractVariable_Name";
    public const string RefactorRenameTitle = "Refactor_Rename_Title";
    public const string RefactorRenamePrompt = "Refactor_Rename_Prompt";
    public const string EditorNeedsSubOrFunction = "Editor_NeedsSubOrFunction";
    public const string EditorMappedRegions = "Editor_MappedRegions";
    public const string EditorNoNameUnderCaret = "Editor_NoNameUnderCaret";
    public const string EditorPartialOnlyFromTemplate = "Editor_PartialOnlyFromTemplate";
    public const string EditorSelectMarkupFirst = "Editor_SelectMarkupFirst";
    public const string EditorTreatingAs = "Editor_TreatingAs";
    public const string EditorReopenedAs = "Editor_ReopenedAs";
    public const string RenameCaretOnNameFirst = "Rename_CaretOnNameFirst";
    public const string RenameNotWritten = "Rename_NotWritten";
    public const string RenameChanged = "Rename_Changed";
    public const string RenameUnsavedView = "Rename_UnsavedView";
    public const string TestNothingToRun = "Test_NothingToRun";
    public const string TestSelectSingleToDebug = "Test_SelectSingleToDebug";
    public const string TestDebugging = "Test_Debugging";
    public const string PluginLoaded = "Plugin_Loaded";
    public const string PluginDidNotLoad = "Plugin_DidNotLoad";
    public const string CommandNotImplemented = "Command_NotImplemented";
    // MainWindow: indentation, line endings, encoding, language
    public const string IndentTitle = "Indent_Title";
    public const string IndentUse = "Indent_Use";
    public const string IndentSpaces = "Indent_Spaces";
    public const string IndentTabs = "Indent_Tabs";
    public const string IndentLabel = "Indent_Label";
    public const string LineEndingTitle = "LineEnding_Title";
    public const string LineEndingPrompt = "LineEnding_Prompt";
    public const string EncodingReopenTitle = "Encoding_ReopenTitle";
    public const string EncodingReopenPrompt = "Encoding_ReopenPrompt";
    public const string LanguageTitle = "Language_Title";
    public const string LanguagePrompt = "Language_Prompt";
    public const string StatusCaret = "Status_Caret";
    public const string StatusLinkedEditorProject = "Status_LinkedEditorProject";
    public const string StatusLinkedEditorFramework = "Status_LinkedEditorFramework";
    public const string StatusLinkedEditorFrameworkPrompt = "Status_LinkedEditorFrameworkPrompt";
    public const string StatusCaretSelected = "Status_CaretSelected";
    // MainWindow: toolbar and dialog labels
    public const string ToolbarBuildPlatform = "Toolbar_BuildPlatform";
    public const string ToolbarBuildConfiguration = "Toolbar_BuildConfiguration";
    public const string ToolbarStartupProject = "Toolbar_StartupProject";
    public const string OpenFilterSqlite = "Open_Filter_Sqlite";
    public const string OpenFilterAllFiles = "Open_Filter_AllFiles";
    public const string RevertTitle = "Revert_Title";
    public const string RevertMessage = "Revert_Message";
    public const string RevertDiscard = "Revert_Discard";
    public const string DialogGo = "Dialog_Go";

    // Solution Explorer context menu
    public const string SolutionExplorerOpen = "SolutionExplorer_Open";
    public const string SolutionExplorerOpenInDesigner = "SolutionExplorer_OpenInDesigner";
    public const string SolutionExplorerNewFile = "SolutionExplorer_NewFile";
    public const string SolutionExplorerNewFolder = "SolutionExplorer_NewFolder";
    public const string SolutionExplorerRename = "SolutionExplorer_Rename";
    public const string SolutionExplorerDelete = "SolutionExplorer_Delete";
    public const string SolutionExplorerCopyPath = "SolutionExplorer_CopyPath";
    public const string SolutionExplorerCopyRelativePath = "SolutionExplorer_CopyRelativePath";
    public const string SolutionExplorerRefresh = "SolutionExplorer_Refresh";
    public const string SolutionExplorerProperties = "SolutionExplorer_Properties";
    // Code editor context menu
    public const string EditorMenuCut = "EditorMenu_Cut";
    public const string EditorMenuCopy = "EditorMenu_Copy";
    public const string EditorMenuPaste = "EditorMenu_Paste";
    public const string EditorMenuGoToDefinition = "EditorMenu_GoToDefinition";
    public const string EditorMenuFindReferences = "EditorMenu_FindReferences";
    public const string EditorMenuRename = "EditorMenu_Rename";
    public const string EditorMenuQuickActions = "EditorMenu_QuickActions";
    public const string EditorMenuExtractVariable = "EditorMenu_ExtractVariable";
    public const string EditorMenuExtractConstant = "EditorMenu_ExtractConstant";
    public const string EditorMenuInlineVariable = "EditorMenu_InlineVariable";
    public const string EditorMenuConvertConditional = "EditorMenu_ConvertConditional";
    public const string EditorMenuGenerateConstructor = "EditorMenu_GenerateConstructor";
    public const string EditorMenuGenerateProperty = "EditorMenu_GenerateProperty";
    public const string EditorMenuMoveTypeToFile = "EditorMenu_MoveTypeToFile";
    public const string EditorMenuChangeSignature = "EditorMenu_ChangeSignature";
    public const string EditorMenuExtractMethod = "EditorMenu_ExtractMethod";
    public const string EditorMenuAddImport = "EditorMenu_AddImport";
    public const string EditorMenuExtractPartial = "EditorMenu_ExtractPartial";
    public const string EditorMenuTidyImports = "EditorMenu_TidyImports";
    public const string EditorMenuFormatSelection = "EditorMenu_FormatSelection";
    public const string EditorMenuPreviewDataSetSchema = "Editor_MenuPreviewDataSetSchema";
    public const string DataSetSchemaTitle = "DataSetSchema_Title";
    public const string DataSetSchemaNote = "DataSetSchema_Note";
    public const string DataSetSchemaTable = "DataSetSchema_Table";
    public const string DataSetSchemaName = "DataSetSchema_Name";
    public const string DataSetSchemaColumn = "DataSetSchema_Column";
    public const string DataSetSchemaXmlType = "DataSetSchema_XmlType";
    public const string DataSetSchemaNullable = "DataSetSchema_Nullable";
    public const string DataSetSchemaMapping = "DataSetSchema_Mapping";
    public const string DataSetSchemaNotSummarized = "DataSetSchema_NotSummarized";
    public const string DataSetSchemaYes = "DataSetSchema_Yes";
    public const string DataSetSchemaNo = "DataSetSchema_No";
    public const string DataSetSchemaElement = "DataSetSchema_Element";
    public const string DataSetSchemaAttribute = "DataSetSchema_Attribute";
    public const string DataSetSchemaHidden = "DataSetSchema_Hidden";
    public const string DataSetSchemaColumnSummary = "DataSetSchema_ColumnSummary";
    public const string DataSetSchemaLoading = "DataSetSchema_Loading";
    public const string DataSetSchemaUnreadable = "DataSetSchema_Unreadable";
    public const string DataSetSchemaNoTables = "DataSetSchema_NoTables";
    public const string DataSetSchemaColumnCount = "DataSetSchema_ColumnCount";
    public const string DataSetSchemaNotDataSet = "DataSetSchema_NotDataSet";
    public const string DataSetSchemaInvalid = "DataSetSchema_Invalid";
    public const string DataSetSchemaUnsupported = "DataSetSchema_Unsupported";
    public const string DataSetSchemaTooLarge = "DataSetSchema_TooLarge";
    public const string EditorMenuFormatDocument = "EditorMenu_FormatDocument";
    public const string EditorMenuToggleBreakpoint = "EditorMenu_ToggleBreakpoint";
    public const string EditorMenuRunToHere = "EditorMenu_RunToHere";
    public const string EditorMenuExplainWithAssistant = "EditorMenu_ExplainWithAssistant";
    public const string EditorMenuAskAssistant = "EditorMenu_AskAssistant";
    // Terminal context menu
    public const string TerminalCopy = "Terminal_Copy";
    public const string TerminalPaste = "Terminal_Paste";
    public const string TerminalClear = "Terminal_Clear";
    public const string TerminalCloseTerminal = "Terminal_CloseTerminal";
    // Document tab context menu
    public const string DocumentTabClose = "DocumentTab_Close";
    public const string DocumentTabCloseOthers = "DocumentTab_CloseOthers";
    public const string DocumentTabCloseAll = "DocumentTab_CloseAll";
    public const string DocumentTabCloseToTheRight = "DocumentTab_CloseToTheRight";
    public const string DocumentTabCopyPath = "DocumentTab_CopyPath";
    public const string DocumentTabOpenContainingFolder = "DocumentTab_OpenContainingFolder";
    // Dock titles (the Id values stay as they are)
    public const string DockDocuments = "Dock_Documents";
    public const string DockLeft = "Dock_Left";
    public const string DockRightTop = "Dock_RightTop";
    public const string DockRightBottom = "Dock_RightBottom";
    public const string DockRight = "Dock_Right";
    public const string DockBottom = "Dock_Bottom";
    public const string DockRoot = "Dock_Root";
    // Status bar
    public const string LineEndingMixed = "LineEnding_Mixed";
    public const string ShortcutRecorderPlaceholder = "ShortcutRecorder_Placeholder";
    public const string ShortcutRecorderPending = "ShortcutRecorder_Pending";
    public const string ShortcutRecorderNavigationHint = "ShortcutRecorder_NavigationHint";
    public const string ShortcutRowTwoKeys = "ShortcutRow_TwoKeys";
    public const string ShortcutRowTwoKeysFor = "ShortcutRow_TwoKeysFor";
    public const string ShortcutRowRecordFor = "ShortcutRow_RecordFor";
    public const string ShortcutRowResetFor = "ShortcutRow_ResetFor";
    public const string ShortcutRowConflicts = "ShortcutRow_Conflicts";
    // Designer problems
    public const string DesignerCannotShowAt = "Designer_CannotShowAt";
    public const string DesignerCannotShowMessage = "Designer_CannotShowMessage";
    public const string DebugAdapterNotFound = "Debug_AdapterNotFound";

    // Change Signature: the preview row for a new parameter
    public const string ChangeSignatureNewParameter = "ChangeSignature_NewParameter";
    // Code editor and Output messages
    public const string EditorCopied = "Editor_Copied";
    public const string EditorRecoveryFound = "Editor_RecoveryFound";
    public const string EditorRecoveryMatching = "Editor_RecoveryMatching";
    public const string EditorRecoveryConflict = "Editor_RecoveryConflict";
    public const string EditorRecoveryTitle = "Editor_RecoveryTitle";
    public const string EditorRecoverySourceChanged = "Editor_RecoverySourceChanged";
    public const string EditorRecoveryExportFailed = "Editor_RecoveryExportFailed";
    public const string EditorRecoveryRestore = "Editor_RecoveryRestore";
    public const string EditorRecoveryRestored = "Editor_RecoveryRestored";
    public const string EditorRecoveryRestoreConflict = "Editor_RecoveryRestoreConflict";
    public const string EditorRecoveryCompare = "Editor_RecoveryCompare";
    public const string EditorRecoveryCompareDiskTitle = "Editor_RecoveryCompareDiskTitle";
    public const string EditorRecoveryCompareBaselineTitle = "Editor_RecoveryCompareBaselineTitle";
    public const string EditorRecoveryDiscard = "Editor_RecoveryDiscard";
    public const string EditorRecoveryDiscardConfirm = "Editor_RecoveryDiscardConfirm";
    public const string EditorRecoveryDiscardUnavailable = "Editor_RecoveryDiscardUnavailable";
    public const string EditorRecoveryWriteFailed = "Editor_RecoveryWriteFailed";
    public const string EditorRecoveryWriteFailedDetail = "Editor_RecoveryWriteFailedDetail";
    public const string EditorRecoveryWriteResumed = "Editor_RecoveryWriteResumed";
    public const string EditorRecoveryDesignerBackup = "Editor_RecoveryDesignerBackup";
    public const string EditorRecoveryDesignerBackups = "Editor_RecoveryDesignerBackups";
    public const string EditorRecoveryDesignerRestore = "Editor_RecoveryDesignerRestore";
    public const string EditorRecoveryDesignerPaths = "Editor_RecoveryDesignerPaths";
    public const string EditorRecoveryDesignerIncomplete = "Editor_RecoveryDesignerIncomplete";
    public const string EditorRecoveryDesignerDescription = "Editor_RecoveryDesignerDescription";
    public const string EditorRecoveryDesignerOpenFiles = "Editor_RecoveryDesignerOpenFiles";
    public const string EditorRecoveryDesignerConflict = "Editor_RecoveryDesignerConflict";
    public const string EditorRecoveryDesignerRestored = "Editor_RecoveryDesignerRestored";
    public const string EditorRecoveryDesignerFailed = "Editor_RecoveryDesignerFailed";
    public const string BreakpointConditionTitle = "BreakpointCondition_Title";
    // Theme names shown in Settings
    public const string ThemeLight = "Theme_Light";
    public const string ThemeDark = "Theme_Dark";
    public const string ThemeSystem = "Theme_System";
    public const string ThemeVisualStudioBlue = "Theme_VisualStudioBlue";
    public const string ThemeHighContrastLight = "Theme_HighContrastLight";
    public const string ThemeHighContrastDark = "Theme_HighContrastDark";
    public const string ThemeSolarizedLight = "Theme_SolarizedLight";
    public const string ThemeSolarizedDark = "Theme_SolarizedDark";

    public const string LanguagePlainText = "Language_PlainText";

    // Database client: the Explorer, the connection dialog, Table Data and Query documents.
    public const string DbMenu = "DatabaseClient_Menu";
    public const string DbExplorerTitle = "DatabaseClient_ExplorerTitle";
    public const string DbAddConnection = "DatabaseClient_AddConnection";
    public const string DbEditConnection = "DatabaseClient_EditConnection";
    public const string DbRemoveConnection = "DatabaseClient_RemoveConnection";
    public const string DbNewQuery = "DatabaseClient_NewQuery";
    public const string DbOpenData = "DatabaseClient_OpenData";
    public const string DbSelectTop = "DatabaseClient_SelectTop";
    public const string DbCopyName = "DatabaseClient_CopyName";
    public const string DbNoConnections = "DatabaseClient_NoConnections";
    public const string DbLoading = "DatabaseClient_Loading";
    public const string DbNotConnected = "DatabaseClient_NotConnected";
    public const string DbTablesGroup = "DatabaseClient_TablesGroup";
    public const string DbViewsGroup = "DatabaseClient_ViewsGroup";
    public const string DbColumnsGroup = "DatabaseClient_ColumnsGroup";
    public const string DbIndexesGroup = "DatabaseClient_IndexesGroup";
    public const string DbForeignKeysGroup = "DatabaseClient_ForeignKeysGroup";
    public const string DbPrimaryKeyMark = "DatabaseClient_PrimaryKeyMark";
    public const string DbNullableMark = "DatabaseClient_NullableMark";
    public const string DbNotNullMark = "DatabaseClient_NotNullMark";
    public const string DbUniqueMark = "DatabaseClient_UniqueMark";
    public const string DbPrimaryKeyIndexMark = "DatabaseClient_PrimaryKeyIndexMark";
    public const string DbForeignKeyLabel = "DatabaseClient_ForeignKeyLabel";
    public const string DbConnected = "DatabaseClient_Connected";
    public const string DbOpenFailed = "DatabaseClient_OpenFailed";
    public const string DbDisconnected = "DatabaseClient_Disconnected";
    public const string DbDialogAddTitle = "DatabaseClient_DialogAddTitle";
    public const string DbDialogEditTitle = "DatabaseClient_DialogEditTitle";
    public const string DbFieldName = "DatabaseClient_FieldName";
    public const string DbFieldProvider = "DatabaseClient_FieldProvider";
    public const string DbFieldFile = "DatabaseClient_FieldFile";
    public const string DbFieldBrowse = "DatabaseClient_FieldBrowse";
    public const string DbFieldServer = "DatabaseClient_FieldServer";
    public const string DbFieldPort = "DatabaseClient_FieldPort";
    public const string DbFieldDatabase = "DatabaseClient_FieldDatabase";
    public const string DbFieldIntegrated = "DatabaseClient_FieldIntegrated";
    public const string DbFieldUser = "DatabaseClient_FieldUser";
    public const string DbFieldPassword = "DatabaseClient_FieldPassword";
    public const string DbFieldEncrypt = "DatabaseClient_FieldEncrypt";
    public const string DbFieldTrustCertificate = "DatabaseClient_FieldTrustCertificate";
    public const string DbFieldSslMode = "DatabaseClient_FieldSslMode";
    public const string DbFieldAdvanced = "DatabaseClient_FieldAdvanced";
    public const string DbAdvancedHint = "DatabaseClient_AdvancedHint";
    public const string DbPasswordNote = "DatabaseClient_PasswordNote";
    public const string DbKindSqlite = "DatabaseClient_KindSqlite";
    public const string DbKindSqlServer = "DatabaseClient_KindSqlServer";
    public const string DbKindPostgreSql = "DatabaseClient_KindPostgreSql";
    public const string DbKindMySql = "DatabaseClient_KindMySql";
    public const string DbSslDisable = "DatabaseClient_SslDisable";
    public const string DbSslPrefer = "DatabaseClient_SslPrefer";
    public const string DbSslRequire = "DatabaseClient_SslRequire";
    public const string DbTestConnection = "DatabaseClient_TestConnection";
    public const string DbTesting = "DatabaseClient_Testing";
    public const string DbTestOk = "DatabaseClient_TestOk";
    public const string DbTestFailed = "DatabaseClient_TestFailed";
    public const string DbNameRequired = "DatabaseClient_NameRequired";
    public const string DbFileRequired = "DatabaseClient_FileRequired";
    public const string DbServerRequired = "DatabaseClient_ServerRequired";
    public const string DbDatabaseRequired = "DatabaseClient_DatabaseRequired";
    public const string DbOk = "DatabaseClient_Ok";
    public const string DbSave = "DatabaseClient_Save";
    public const string DbDiscard = "DatabaseClient_Discard";
    public const string DbSavedRows = "DatabaseClient_SavedRows";
    public const string DbDataTitle = "DatabaseClient_DataTitle";
    public const string DbFirst = "DatabaseClient_First";
    public const string DbPrevious = "DatabaseClient_Previous";
    public const string DbNext = "DatabaseClient_Next";
    public const string DbLast = "DatabaseClient_Last";
    public const string DbRowsRange = "DatabaseClient_RowsRange";
    public const string DbRowsRangeUnknown = "DatabaseClient_RowsRangeUnknown";
    public const string DbFilter = "DatabaseClient_Filter";
    public const string DbFilterHint = "DatabaseClient_FilterHint";
    public const string DbApply = "DatabaseClient_Apply";
    public const string DbNull = "DatabaseClient_Null";
    public const string DbSetNull = "DatabaseClient_SetNull";
    public const string DbAddRow = "DatabaseClient_AddRow";
    public const string DbDeleteRow = "DatabaseClient_DeleteRow";
    public const string DbPendingChanges = "DatabaseClient_PendingChanges";
    public const string DbSaveFirst = "DatabaseClient_SaveFirst";
    public const string DbExportCsv = "DatabaseClient_ExportCsv";
    public const string DbCopyWithHeaders = "DatabaseClient_CopyWithHeaders";
    public const string DbExported = "DatabaseClient_Exported";
    public const string DbCopied = "DatabaseClient_Copied";
    public const string DbCloseAskMessage = "DatabaseClient_CloseAskMessage";
    public const string DbSaveQueryTitle = "DatabaseClient_SaveQueryTitle";
    public const string DbSqlFilter = "DatabaseClient_SqlFilter";
    public const string DbQueryTitle = "DatabaseClient_QueryTitle";
    public const string DbConnection = "DatabaseClient_Connection";
    public const string DbChooseConnection = "DatabaseClient_ChooseConnection";
    public const string DbCancel = "DatabaseClient_Cancel";
    public const string DbResultTab = "DatabaseClient_ResultTab";
    public const string DbMessagesTab = "DatabaseClient_MessagesTab";
    public const string DbRowCount = "DatabaseClient_RowCount";
    public const string DbTruncated = "DatabaseClient_Truncated";
    public const string DbElapsed = "DatabaseClient_Elapsed";
    public const string DbRunning = "DatabaseClient_Running";
    public const string DbFailedAfter = "DatabaseClient_FailedAfter";
    public const string DbMessageLine = "DatabaseClient_MessageLine";
    public const string DbNoResultSets = "DatabaseClient_NoResultSets";
    public const string DbEditRefused = "DatabaseClient_EditRefused";
    public const string DbOpenedQuery = "DatabaseClient_OpenedQuery";
    public const string DbPasswordNotStored = "DatabaseClient_PasswordNotStored";
    public const string DbBadConnectionString = "DatabaseClient_BadConnectionString";
    public const string DbClearPassword = "DatabaseClient_ClearPassword";
    public const string DbSavedQuery = "DatabaseClient_SavedQuery";
    public const string DbResultFileName = "DatabaseClient_ResultFileName";
    public const string DbRemoveQuestion = "DatabaseClient_RemoveQuestion";
    public const string DbRemove = "DatabaseClient_Remove";
    public const string DbConnectionRemoved = "DatabaseClient_ConnectionRemoved";
    public const string DbConnectionChanged = "DatabaseClient_ConnectionChanged";
    public const string DbReconnectedKeepsEdits = "DatabaseClient_ReconnectedKeepsEdits";
    public const string DbReconnect = "DatabaseClient_Reconnect";
    public const string DbSettingsNotSaved = "DatabaseClient_SettingsNotSaved";
    public const string DbCloseFailed = "DatabaseClient_CloseFailed";
    public const string PackageVersionRequired = "Package_VersionRequired";
    public const string TestsRefresh = "Tests_Refresh";
    public const string TestDiscoveryFailed = "Test_DiscoveryFailed";
    public const string RenameConflictMember = "Rename_ConflictMember";
    public const string RenameConflictCompiler = "Rename_ConflictCompiler";
    public const string HoverLocalVariable = "Hover_LocalVariable";
    public const string HoverParameter = "Hover_Parameter";
    public const string HoverField = "Hover_Field";
    public const string HoverConstant = "Hover_Constant";
    public const string RenameBlockedByCSharpProject = "Rename_BlockedByCSharpProject";
    public const string RenameInvalidName = "Rename_InvalidName";
    public const string RenameFileNotInSolution = "Rename_FileNotInSolution";
    public const string RenameNothingAtPosition = "Rename_NothingAtPosition";
    public const string RenameImplicitSymbol = "Rename_ImplicitSymbol";
    public const string RenameExternalSymbol = "Rename_ExternalSymbol";
    public const string RenameNoChanges = "Rename_NoChanges";
    public const string RenamePreviewTitle = "Rename_PreviewTitle";
    public const string RefactoringConflictingLinkedEdits = "Refactoring_ConflictingLinkedEdits";
    public const string BreakpointConditionPreviewFailed = "Breakpoint_ConditionPreviewFailed";

    public const string RefactorExtractMethodYield = "Refactor_ExtractMethod_Yield";
    public const string RefactorExtractMethodAsyncByRef = "Refactor_ExtractMethod_AsyncByRef";
    public const string RefactorExtractMethodLambdaByRef = "Refactor_ExtractMethod_LambdaByRef";
    public const string MenuEditCut = "Menu_Edit_Cut";
    public const string MenuEditCopy = "Menu_Edit_Copy";
    public const string MenuEditPaste = "Menu_Edit_Paste";
    public const string MenuEditDelete = "Menu_Edit_Delete";
    public const string MenuEditSelectAll = "Menu_Edit_SelectAll";

    public const string MenuFormat = "Menu_Format";
    public const string MenuFormatAlign = "Menu_Format_Align";
    public const string MenuFormatMakeSameSize = "Menu_Format_MakeSameSize";
    public const string MenuFormatMakeSameWidth = "Menu_Format_MakeSameWidth";
    public const string MenuFormatMakeSameHeight = "Menu_Format_MakeSameHeight";
    public const string MenuFormatMakeSameBoth = "Menu_Format_MakeSameBoth";
    public const string MenuFormatHorizontalSpacing = "Menu_Format_HorizontalSpacing";
    public const string MenuFormatVerticalSpacing = "Menu_Format_VerticalSpacing";
    public const string MenuFormatMakeEqual = "Menu_Format_MakeEqual";
    public const string MenuFormatCenterInForm = "Menu_Format_CenterInForm";
    public const string MenuFormatCenterHorizontally = "Menu_Format_CenterHorizontally";
    public const string MenuFormatCenterVertically = "Menu_Format_CenterVertically";
    public const string MenuFormatOrder = "Menu_Format_Order";
    public const string MenuFormatLockControls = "Menu_Format_LockControls";
    public const string WinFormsDesignerAlignLeft = "WinFormsDesigner_AlignLeft";
    public const string WinFormsDesignerAlignCenter = "WinFormsDesigner_AlignCenter";
    public const string WinFormsDesignerAlignRight = "WinFormsDesigner_AlignRight";
    public const string WinFormsDesignerAlignTop = "WinFormsDesigner_AlignTop";
    public const string WinFormsDesignerAlignMiddle = "WinFormsDesigner_AlignMiddle";
    public const string WinFormsDesignerAlignBottom = "WinFormsDesigner_AlignBottom";
    public const string MenuEditDuplicateLine = "Menu_Edit_DuplicateLine";
    public const string StatusChordWaiting = "Status_ChordWaiting";
    public const string MenuBuildRebuildSolution = "Menu_Build_RebuildSolution";
    public const string MenuBuildCleanSolution = "Menu_Build_CleanSolution";
    public const string MenuBuildRestorePackages = "Menu_Build_RestorePackages";
    public const string StatusRestoringPackages = "Status_RestoringPackages";
    public const string StatusPackagesRestored = "Status_PackagesRestored";
    public const string StatusPackageRestoreFailed = "Status_PackageRestoreFailed";
    public const string StatusPackageRestoreStopped = "Status_PackageRestoreStopped";
    public const string StatusPackageRestoreSelectionChanged = "Status_PackageRestoreSelectionChanged";
    public const string StatusBuildSelectionChanged = "Status_BuildSelectionChanged";
    public const string MenuBuildBuildProject = "Menu_Build_BuildProject";
    public const string MenuBuildRebuildProject = "Menu_Build_RebuildProject";
    public const string MenuBuildCleanProject = "Menu_Build_CleanProject";
    public const string MenuBuildProjectFallback = "Menu_Build_ProjectFallback";
    public const string ProjectPropertiesStartupObjectNotSet = "ProjectProperties_StartupObjectNotSet";
    public const string MenuDebugAttachToProcess = "Menu_Debug_AttachToProcess";
    public const string MenuDebugExceptionSettings = "Menu_Debug_ExceptionSettings";
    public const string ExceptionSettingsTitle = "ExceptionSettings_Title";
    public const string ExceptionSettingsBreakWhenThrown = "ExceptionSettings_BreakWhenThrown";
    public const string ExceptionSettingsBreakWhenThrownHelp = "ExceptionSettings_BreakWhenThrownHelp";
    public const string ExceptionSettingsBreakUserUnhandled = "ExceptionSettings_BreakUserUnhandled";
    public const string ExceptionSettingsBreakUserUnhandledHelp = "ExceptionSettings_BreakUserUnhandledHelp";
    public const string AttachProcessTitle = "AttachProcess_Title";
    public const string AttachProcessColumnName = "AttachProcess_ColumnName";
    public const string AttachProcessColumnId = "AttachProcess_ColumnId";
    public const string AttachProcessColumnTitle = "AttachProcess_ColumnTitle";
    public const string AttachProcessAttach = "AttachProcess_Attach";
    public const string AttachProcessRefresh = "AttachProcess_Refresh";
    public const string AttachProcessLooking = "AttachProcess_Looking";
    public const string AttachProcessNone = "AttachProcess_None";
    public const string AttachProcessNote = "AttachProcess_Note";
    public const string DebugAttaching = "Debug_Attaching";
    public const string DebugDetached = "Debug_Detached";
    public const string DebugAlreadyDebugging = "Debug_AlreadyDebugging";
    public const string DebugOutputExceptionThrown = "Debug_OutputExceptionThrown";
    public const string DebugBannerExceptionThrown = "Debug_BannerExceptionThrown";
    public const string TestDebugAttachFailed = "Test_DebugAttachFailed";
    public const string DebugLaunchProfileInvalid = "Debug_LaunchProfileInvalid";
    public const string DebugTestRunInProgress = "Debug_TestRunInProgress";
    public const string TestDebugHostTimeout = "Test_DebugHostTimeout";
    public const string TestDebugMultiTarget = "Test_DebugMultiTarget";
    public const string TestDebugFrameworkTitle = "Test_DebugFrameworkTitle";
    public const string TestDebugFrameworkStart = "Test_DebugFrameworkStart";
    public const string TestDebugTestingPlatform = "Test_DebugTestingPlatform";
    public const string DbForeignKeyMark = "DatabaseClient_ForeignKeyMark";
    public const string DbFilterWatermark = "DatabaseClient_FilterWatermark";
    public const string DbFilterNoMatch = "DatabaseClient_FilterNoMatch";
    public const string DbFilteredGroup = "DatabaseClient_FilteredGroup";
    public const string DbScriptAs = "DatabaseClient_ScriptAs";
    public const string DbScriptSelect = "DatabaseClient_ScriptSelect";
    public const string DbScriptInsert = "DatabaseClient_ScriptInsert";
    public const string DbScriptUpdate = "DatabaseClient_ScriptUpdate";
    public const string DbScriptDelete = "DatabaseClient_ScriptDelete";
    public const string DbScriptCreate = "DatabaseClient_ScriptCreate";
    public const string DbScriptNoCreate = "DatabaseClient_ScriptNoCreate";
    public const string DbScriptFailed = "DatabaseClient_ScriptFailed";
    public const string DbHistory = "DatabaseClient_History";
    public const string DbHistoryEmpty = "DatabaseClient_HistoryEmpty";
    public const string DbHistoryToolTip = "DatabaseClient_HistoryToolTip";
    public const string DbObjectProperties = "DatabaseClient_ObjectProperties";
    public const string DbObjectPropertiesText = "DatabaseClient_ObjectPropertiesText";
    public const string DbObjectPropertiesFailed = "DatabaseClient_ObjectPropertiesFailed";
    public const string DbCountFailed = "DatabaseClient_CountFailed";
    public const string TableDesignerTableNameRequired = "TableDesigner_TableNameRequired";
    public const string TableDesignerNoColumns = "TableDesigner_NoColumns";
    public const string TableDesignerColumnNameRequired = "TableDesigner_ColumnNameRequired";
    public const string TableDesignerDuplicateColumn = "TableDesigner_DuplicateColumn";
    public const string TableDesignerTypeRequired = "TableDesigner_TypeRequired";
    public const string TableDesignerOneIdentity = "TableDesigner_OneIdentity";
    public const string TableDesignerIdentityNeedsKey = "TableDesigner_IdentityNeedsKey";
    public const string TableDesignerIndexDropped = "TableDesigner_IndexDropped";
    public const string TableDesignerForeignKeyDropped = "TableDesigner_ForeignKeyDropped";
    public const string TableDesignerRebuildLoses = "TableDesigner_RebuildLoses";
    public const string TableDesignerIdentityUnsupported = "TableDesigner_IdentityUnsupported";
    public const string TableDesignerForeignKeyViolation = "TableDesigner_ForeignKeyViolation";
    public const string TableDesignerTitle = "TableDesigner_Title";
    public const string TableDesignerNewTitle = "TableDesigner_NewTitle";
    public const string TableDesignerTableName = "TableDesigner_TableName";
    public const string TableDesignerColumnName = "TableDesigner_ColumnName";
    public const string TableDesignerColumnType = "TableDesigner_ColumnType";
    public const string TableDesignerColumnNullable = "TableDesigner_ColumnNullable";
    public const string TableDesignerColumnKey = "TableDesigner_ColumnKey";
    public const string TableDesignerColumnDefault = "TableDesigner_ColumnDefault";
    public const string TableDesignerColumnIdentity = "TableDesigner_ColumnIdentity";
    public const string TableDesignerAddColumn = "TableDesigner_AddColumn";
    public const string TableDesignerRemoveColumn = "TableDesigner_RemoveColumn";
    public const string TableDesignerSave = "TableDesigner_Save";
    public const string TableDesignerRevert = "TableDesigner_Revert";
    public const string TableDesignerReviewTitle = "TableDesigner_ReviewTitle";
    public const string TableDesignerApply = "TableDesigner_Apply";
    public const string TableDesignerScriptOnly = "TableDesigner_ScriptOnly";
    public const string TableDesignerNoChanges = "TableDesigner_NoChanges";
    public const string TableDesignerSaved = "TableDesigner_Saved";
    public const string TableDesignerSaveFailed = "TableDesigner_SaveFailed";
    public const string TableDesignerLoadFailed = "TableDesigner_LoadFailed";
    public const string TableDesignerNewColumn = "TableDesigner_NewColumn";
    public const string TableDesignerNewTableName = "TableDesigner_NewTableName";
    public const string TableDesignerNoTransaction = "TableDesigner_NoTransaction";
    public const string DbDesignTable = "DatabaseClient_DesignTable";
    public const string DbNewTable = "DatabaseClient_NewTable";
    public const string DbDiagram = "DatabaseClient_Diagram";
    public const string DiagramTitle = "DatabaseDiagram_Title";
    public const string DiagramEmpty = "DatabaseDiagram_Empty";
    public const string DiagramLoadFailed = "DatabaseDiagram_LoadFailed";
    public const string DiagramResetLayout = "DatabaseDiagram_ResetLayout";
    public const string DiagramHint = "DatabaseDiagram_Hint";
    public const string TableDesignerIndexUnsafe = "TableDesigner_IndexUnsafe";
    public const string TableDesignerTriggerUnsafe = "TableDesigner_TriggerUnsafe";
    public const string TableDesignerDeferrableAmbiguous = "TableDesigner_DeferrableAmbiguous";
    public const string TableDesignerRebuildComment = "TableDesigner_RebuildComment";
    public const string TableDesignerStale = "TableDesigner_Stale";
    public const string TableDesignerMySqlExtrasUnknown = "TableDesigner_MySqlExtrasUnknown";

    // Add New Item: categories, templates, search, name rules and project fit.
    public const string AddItemCategoryCode = "AddItem_Category_Code";
    public const string AddItemCategoryWindowsForms = "AddItem_Category_WindowsForms";
    public const string AddItemCategoryAvalonia = "AddItem_Category_Avalonia";
    public const string AddItemCategoryWeb = "AddItem_Category_Web";
    public const string AddItemCategoryRazor = "AddItem_Category_Razor";
    public const string AddItemCategoryData = "AddItem_Category_Data";
    public const string AddItemCategoryTesting = "AddItem_Category_Testing";
    public const string AddItemCategoryGeneral = "AddItem_Category_General";
    public const string AddItemCategories = "AddItem_Categories";
    public const string AddItemSearchPlaceholder = "AddItem_SearchPlaceholder";
    public const string AddItemNoMatches = "AddItem_NoMatches";
    public const string AddItemDescriptionHeader = "AddItem_DescriptionHeader";
    public const string AddItemPreviewHeader = "AddItem_PreviewHeader";
    public const string AddItemNameEmpty = "AddItem_NameEmpty";
    public const string AddItemNameFileInvalid = "AddItem_NameFileInvalid";
    public const string AddItemNameExists = "AddItem_NameExists";
    public const string AddItemNotForProject = "AddItem_NotForProject";
    public const string AddItemMisfitNote = "AddItem_MisfitNote";
    public const string AddItemMisfitWarning = "AddItem_MisfitWarning";
    public const string AddItemNeedsWeb = "AddItem_NeedsWeb";
    public const string AddItemNeedsWindowsForms = "AddItem_NeedsWindowsForms";
    public const string AddItemNeedsAvalonia = "AddItem_NeedsAvalonia";
    public const string AddItemNeedsXUnit = "AddItem_NeedsXUnit";
    public const string AddItemNeedsNUnit = "AddItem_NeedsNUnit";
    public const string AddItemNeedsMSTest = "AddItem_NeedsMSTest";
    public const string AddItemAdded = "AddItem_Added";
    public const string AddItemFilesHeader = "AddItem_FilesHeader";
    public const string AddItemTplClassDescription = "AddItem_Tpl_Class_Description";
    public const string AddItemTplModuleDescription = "AddItem_Tpl_Module_Description";
    public const string AddItemTplInterfaceDescription = "AddItem_Tpl_Interface_Description";
    public const string AddItemTplStructureName = "AddItem_Tpl_Structure_Name";
    public const string AddItemTplStructureDescription = "AddItem_Tpl_Structure_Description";
    public const string AddItemTplEnumName = "AddItem_Tpl_Enum_Name";
    public const string AddItemTplEnumDescription = "AddItem_Tpl_Enum_Description";
    public const string AddItemTplExceptionClassName = "AddItem_Tpl_ExceptionClass_Name";
    public const string AddItemTplExceptionClassDescription = "AddItem_Tpl_ExceptionClass_Description";
    public const string AddItemTplEmptyFileDescription = "AddItem_Tpl_EmptyFile_Description";
    public const string AddItemTplWindowsFormDescription = "AddItem_Tpl_WindowsForm_Description";
    public const string AddItemTplUserControlDescription = "AddItem_Tpl_UserControl_Description";
    public const string AddItemTplDialogName = "AddItem_Tpl_Dialog_Name";
    public const string AddItemTplDialogDescription = "AddItem_Tpl_Dialog_Description";
    public const string AddItemTplAboutBoxName = "AddItem_Tpl_AboutBox_Name";
    public const string AddItemTplAboutBoxDescription = "AddItem_Tpl_AboutBox_Description";
    public const string AddItemTplComponentName = "AddItem_Tpl_Component_Name";
    public const string AddItemTplComponentDescription = "AddItem_Tpl_Component_Description";
    public const string AddItemTplAvaloniaWindowName = "AddItem_Tpl_AvaloniaWindow_Name";
    public const string AddItemTplAvaloniaWindowDescription = "AddItem_Tpl_AvaloniaWindow_Description";
    public const string AddItemTplAvaloniaUserControlName = "AddItem_Tpl_AvaloniaUserControl_Name";
    public const string AddItemTplAvaloniaUserControlDescription = "AddItem_Tpl_AvaloniaUserControl_Description";
    public const string AddItemTplHtmlPageName = "AddItem_Tpl_HtmlPage_Name";
    public const string AddItemTplHtmlPageDescription = "AddItem_Tpl_HtmlPage_Description";
    public const string AddItemTplStyleSheetName = "AddItem_Tpl_StyleSheet_Name";
    public const string AddItemTplStyleSheetDescription = "AddItem_Tpl_StyleSheet_Description";
    public const string AddItemTplJavaScriptName = "AddItem_Tpl_JavaScript_Name";
    public const string AddItemTplJavaScriptDescription = "AddItem_Tpl_JavaScript_Description";
    public const string AddItemTplJsonFileName = "AddItem_Tpl_JsonFile_Name";
    public const string AddItemTplJsonFileDescription = "AddItem_Tpl_JsonFile_Description";
    public const string AddItemTplMvcViewName = "AddItem_Tpl_MvcView_Name";
    public const string AddItemTplMvcViewDescription = "AddItem_Tpl_MvcView_Description";
    public const string AddItemTplLayoutPageName = "AddItem_Tpl_LayoutPage_Name";
    public const string AddItemTplLayoutPageDescription = "AddItem_Tpl_LayoutPage_Description";
    public const string AddItemTplPartialViewName = "AddItem_Tpl_PartialView_Name";
    public const string AddItemTplPartialViewDescription = "AddItem_Tpl_PartialView_Description";
    public const string AddItemTplMvcControllerName = "AddItem_Tpl_MvcController_Name";
    public const string AddItemTplMvcControllerDescription = "AddItem_Tpl_MvcController_Description";
    public const string AddItemTplApiControllerName = "AddItem_Tpl_ApiController_Name";
    public const string AddItemTplApiControllerDescription = "AddItem_Tpl_ApiController_Description";
    public const string AddItemTplBlazorComponentName = "AddItem_Tpl_BlazorComponent_Name";
    public const string AddItemTplBlazorComponentDescription = "AddItem_Tpl_BlazorComponent_Description";
    public const string AddItemTplVbPageName = "AddItem_Tpl_VbPage_Name";
    public const string AddItemTplVbPageDescription = "AddItem_Tpl_VbPage_Description";
    public const string AddItemTplXmlFileName = "AddItem_Tpl_XmlFile_Name";
    public const string AddItemTplXmlFileDescription = "AddItem_Tpl_XmlFile_Description";
    public const string AddItemTplXmlSchemaName = "AddItem_Tpl_XmlSchema_Name";
    public const string AddItemTplXmlSchemaDescription = "AddItem_Tpl_XmlSchema_Description";
    public const string AddItemTplTextFileName = "AddItem_Tpl_TextFile_Name";
    public const string AddItemTplTextFileDescription = "AddItem_Tpl_TextFile_Description";
    public const string AddItemTplResourceFileName = "AddItem_Tpl_ResourceFile_Name";
    public const string AddItemTplResourceFileDescription = "AddItem_Tpl_ResourceFile_Description";
    public const string AddItemTplAppConfigName = "AddItem_Tpl_AppConfig_Name";
    public const string AddItemTplAppConfigDescription = "AddItem_Tpl_AppConfig_Description";
    public const string AddItemTplXUnitTestName = "AddItem_Tpl_XUnitTest_Name";
    public const string AddItemTplXUnitTestDescription = "AddItem_Tpl_XUnitTest_Description";
    public const string AddItemTplNUnitTestName = "AddItem_Tpl_NUnitTest_Name";
    public const string AddItemTplNUnitTestDescription = "AddItem_Tpl_NUnitTest_Description";
    public const string AddItemTplMSTestTestName = "AddItem_Tpl_MSTestTest_Name";
    public const string AddItemTplMSTestTestDescription = "AddItem_Tpl_MSTestTest_Description";
    public const string AddItemTplAnyFileName = "AddItem_Tpl_AnyFile_Name";
    public const string AddItemTplAnyFileDescription = "AddItem_Tpl_AnyFile_Description";
    public const string AddItemNameShadows = "AddItem_NameShadows";

    public const string SettingsCodeStyle = "Settings_CodeStyle";
    public const string CodeStyleIntro = "CodeStyle_Intro";
    public const string CodeStyleGroupFormatting = "CodeStyle_Group_Formatting";
    public const string CodeStyleIndentSize = "CodeStyle_IndentSize";
    public const string CodeStyleInsertSpaces = "CodeStyle_InsertSpaces";
    public const string CodeStylePrettyListing = "CodeStyle_PrettyListing";
    public const string CodeStylePrettyListingNote = "CodeStyle_PrettyListingNote";
    public const string CodeStyleEndOfLine = "CodeStyle_EndOfLine";
    public const string CodeStyleEndOfLineKeep = "CodeStyle_EndOfLine_Keep";
    public const string CodeStyleEndOfLineLf = "CodeStyle_EndOfLine_Lf";
    public const string CodeStyleEndOfLineCrLf = "CodeStyle_EndOfLine_CrLf";
    public const string CodeStyleTrimTrailing = "CodeStyle_TrimTrailing";
    public const string CodeStyleFinalNewline = "CodeStyle_FinalNewline";
    public const string CodeStyleSetByEditorConfig = "CodeStyle_SetByEditorConfig";
    public const string CodeStyleEditorConfigFound = "CodeStyle_EditorConfigFound";
    public const string CodeStyleNoSolution = "CodeStyle_NoSolution";
    public const string CodeStyleExportButton = "CodeStyle_Export";
    public const string CodeStyleExportNote = "CodeStyle_ExportNote";
    public const string CodeStyleExportTitle = "CodeStyle_Export_Title";
    public const string CodeStyleExportSummary = "CodeStyle_Export_Summary";
    public const string CodeStyleExportNewFile = "CodeStyle_Export_NewFile";
    public const string CodeStyleExportWrite = "CodeStyle_Export_Write";
    public const string CodeStyleExportNothing = "CodeStyle_Export_Nothing";
    public const string CodeStyleExportDone = "CodeStyle_Export_Done";
    public const string CodeStyleExportNoSolution = "CodeStyle_Export_NoSolution";
    public const string CodeStyleExportFailed = "CodeStyle_Export_Failed";
    public const string CodeStyleChangeAdded = "CodeStyle_Change_Added";
    public const string CodeStyleChangeUpdated = "CodeStyle_Change_Updated";
    public const string CodeStyleChangeRemoved = "CodeStyle_Change_Removed";
    public const string CodeStyleExportReadFailed = "CodeStyle_Export_ReadFailed";
    public const string CodeStyleSeverityLabel = "CodeStyle_SeverityLabel";
}
