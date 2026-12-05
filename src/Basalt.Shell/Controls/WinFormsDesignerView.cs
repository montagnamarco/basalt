using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using System.ComponentModel;
using System.IO.Ports;
using Basalt.Core.Localization;
using Basalt.Designer.Toolbox;
using Basalt.Shell.ViewModels;
using Basalt.Workspace;
using Forms = System.Windows.Forms;

namespace Basalt.Shell.Controls;

/// <summary>The Forms designer owns its toolbox and properties independently of XAML sessions.</summary>
internal sealed partial class WinFormsDesignerView : UserControl, IDisposable
{
    private readonly EditorDocumentViewModel _document;
    private readonly WinFormsDesignSurface _surface = new();
    private readonly WinFormsPropertyPanel _properties = new();
    private readonly WinFormsEventPanel _events = new();
    private readonly Func<string, Task<EditorDocumentViewModel>>? _openCode;
    private readonly Func<string, EditorDocumentViewModel?>? _findCode;
    private readonly Func<string, Task<EditorDocumentViewModel>>? _getCode;
    private readonly Func<string, string, Task<EditorDocumentViewModel>>? _createCode;
    private readonly Func<Task<string?>>? _importImageFile;
    private readonly Dictionary<string, IReadOnlyDictionary<string, string>> _handlers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ToolboxList _toolboxPanel = new();
    private ListBox _toolbox => _toolboxPanel.List;
    private readonly TextBlock _status = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private WinFormsDesignerSession? _session;
    private bool _busy;
    private bool _attached;
    private string _selectedName = "Me";
    private string[] _editSelectionNames = [];
    private bool _rebuildingSurface;

    internal string? RecoveryDirectory { get; init; }

    public WinFormsDesignerView(EditorDocumentViewModel document,
        Func<string, Task<EditorDocumentViewModel>>? openCode = null,
        Func<string, EditorDocumentViewModel?>? findCode = null,
        Func<string, Task<EditorDocumentViewModel>>? getCode = null,
        Func<string, string, int, string, Task<Basalt.Workspace.Refactoring.RefactoringPreview>>? rename = null,
        bool dockTools = false,
        Func<string, string, Task<EditorDocumentViewModel>>? createCode = null,
        Func<Task<string?>>? importImageFile = null,
        Func<Action<string, string?, long>, IDisposable>? subscribeToBuilds = null,
        Action<string>? writeOutput = null,
        Func<string, long, bool>? isDesignerBuildInvalidated = null)
    {
        _document = document;
        _openCode = openCode;
        _findCode = findCode;
        _getCode = getCode;
        _createCode = createCode;
        _importImageFile = importImageFile;
        _subscribeToBuilds = subscribeToBuilds;
        _isDesignerBuildInvalidated = isDesignerBuildInvalidated;
        _writeOutput = writeOutput;
        _rename = rename;
        var undo = new Button { Content = Localizer.Get(StringKeys.MenuEditUndo) };
        var redo = new Button { Content = Localizer.Get(StringKeys.MenuEditRedo) };
        undo.Click += (_, _) => RunEditAsync(() => _session!.UndoAsync());
        redo.Click += (_, _) => RunEditAsync(() => _session!.RedoAsync());
        var toolbar = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            Spacing = 6,
            Children = { undo, redo, _layoutToolbar }
        };
        RebuildToolbox();
        _toolboxPanel.ItemActivated += (_, activated) => AddTool(activated as WinFormsToolboxItem);
        var body = CreateDesignerBody(dockTools);
        var layout = new DockPanel { Margin = new Thickness(8), Children = { toolbar, _status, body } };
        DockPanel.SetDock(toolbar, Avalonia.Controls.Dock.Top);
        DockPanel.SetDock(_status, Avalonia.Controls.Dock.Bottom);
        Content = layout;

        _surface.SelectionChanged += ShowProperties;
        InitializeInlineMenuEditor();
        InitializeInlineToolStripEditor();
        InitializeSmartTag();
        WinFormsToolboxDrag.Attach(_toolbox);
        _surface.ControlDropRequested += drop => RunEditAsync(() => PlaceControlAsync(drop));
        InitializeExtendedDesigner();
        InitializeZOrderActions();
        InitializeClipboardCommands();
        _properties.ObjectSelectionRequested += name =>
        {
            if (_session?.FindComponent(name) is { } component) ShowComponentProperties(component);
            else if (_session?.FindControl(name) is { } control) _surface.Select(control);
        };
        _surface.BoundsEdited += (control, _, bounds) => RunEditAsync(() => _session!.SetBoundsAsync(control, bounds));
        _surface.BoundsEdits += edits => RunEditAsync(() => _session!.SetBoundsBatchAsync(edits));
        _surface.DeleteRequested += control => RunEditAsync(() => DeleteSelectedControlsAsync(_surface.SelectedControls.ToArray()));
    }

    public static bool IsDesignerPath(string path) => path.EndsWith(".Designer.vb", StringComparison.OrdinalIgnoreCase);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs args)
    {
        base.OnAttachedToVisualTree(args);
        _attached = true;
        _document.PropertyChanged += DesignerDocumentChanged;
        SubscribeToBuilds();
        AttachDesignerSession();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs args)
    {
        _attached = false;
        _document.PropertyChanged -= DesignerDocumentChanged;
        UnsubscribeFromBuilds();
        ++_loadGeneration;
        TrackResourceBuffer(null);
        StopObservingCultureBuffers();
        _retainedSelectionNames = _session is null ? []
            : _surface.SelectedControls.Select(_session.NameOf).ToArray();
        _surface.RootForm = null;
        base.OnDetachedFromVisualTree(args);
    }

    private void SessionChanged()
    {
        if (_session is null) return;

        // A control that failed while it was placed reaches Output now, not at the next build.
        LogUserCodeFailures();
        var selected = _selectedName;
        _document.Text = _session.Document.Source;
        ReplaceSurfaceRoot();
        _tray.Show(_session.Document.Components);
        if (_session.FindComponent(selected) is { } component)
        {
            _tray.Select(selected);
            ShowComponentProperties(component);
        }
        else if (_editSelectionNames.Contains(selected, StringComparer.OrdinalIgnoreCase))
        {
            var controls = _editSelectionNames.Select(_session.FindControl).OfType<Forms.Control>().ToArray();
            if (controls.Length > 0) _surface.SelectControls(controls);
            else _surface.Select(_session.Form);
        }
        else _surface.Select(_session.FindControl(selected) ?? _session.Form);
        ShowProblems();
    }

    private void ShowProperties(Forms.Control? control)
    {
        if (control is null && (_rebuildingSurface || !_attached))
        {
            return;
        }

        InvalidateMenuItemProperties();
        InvalidateToolStripItemProperties();
        InvalidateDropDownItemProperties();
        if (_session is null || control is null)
        {
            _properties.Show(null);
            _events.Show(null);
            return;
        }
        _tray.Select(null);
        _layoutToolbar.SelectedCount = _surface.SelectedControls.Count;
        _selectedName = _session.NameOf(control);
        UpdateObjectSelector();
        if (_surface.SelectedControls.Count > 1)
        {
            ShowGroupProperties(_surface.SelectedControls.ToArray());
            return;
        }
        _properties.Show(control, name => _session.ExplicitValue(control, name),
            (name, value) => RunEditAsync(() => SetGridPropertyAsync(control, name, value)),
            collection => OpenCollectionEditor(control, collection),
            ReferenceEquals(control, _session.Form) ? null : _selectedName,
            (property, value) => RunEditAsync(() => _session.SetNestedPropertyAsync(control, property.ParentName!, property.Name, value)),
            property => OpenPropertyEditor(control, property),
            _session.ReferenceNames, name => _session.SourceValueState(control, name),
            name => _session.CanResetResourceProperty(control, name),
            formRows: ReferenceEquals(control, _session.Form) ? FormDesignRows() : null);
        var fieldName = _selectedName;
        _events.Show(control, name => _handlers.GetValueOrDefault(fieldName)?.GetValueOrDefault(name),
            (name, handler) => RunEditAsync(() => SetHandlerAsync(control, fieldName, name, handler)),
            name => (fieldName == "Me" ? _session.Document.ClassName : fieldName) + "_" + name);
    }

    private string CompanionPath => _document.FilePath[..^".Designer.vb".Length] + ".vb";

    // The item the toolbox reports, not its selection: Enter in the filter box
    // activates the first match while the list may still hold an older selection.
    private void AddTool(WinFormsToolboxItem? item)
    {
        if (_session is null || item is null) return;

        // Pointer places nothing: choosing it cancels whatever control was
        // about to be placed and leaves the toolbox on plain selection, as
        // VB6 and Visual Studio do when Pointer is clicked after a control.
        if (item == WinFormsToolboxCatalog.Pointer) return;

        RunEditAsync(async () =>
        {
            var session = _session!;
            var originalNames = session.Document.DeclaredNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (typeof(Forms.Control).IsAssignableFrom(item.ControlType) && item.ControlType != typeof(Forms.ContextMenuStrip))
            {
                var parent = WinFormsDesignerDrop.FindContainer(_surface.SelectedControl) ?? session.Form;
                await session.AddControlAsync(item.ControlType, session.NameOf(parent));
            }
            else await session.AddComponentAsync(item.ControlType);
            var added = session.Document.DeclaredNames.FirstOrDefault(name => !originalNames.Contains(name));
            if (added is not null && session.FindComponent(added) is { } component) ShowComponentProperties(component);
            else if (added is not null && session.FindControl(added) is { } control) _surface.Select(control);
        });
    }

    private async void RunEditAsync(Func<Task> edit) => await RunEditCoreAsync(edit);

    /// <summary>The edit as a task, for the designer's tests, which hold an edit open to show what waits for it.</summary>
    internal Task RunEditForTestsAsync(Func<Task> edit) => RunEditCoreAsync(edit);

    /// <remarks>
    /// The view is busy from the first await of the edit until it completes. A design context loaded meanwhile
    /// waits, and is applied in the finally block, once the view is idle again (see ApplyPendingDesignContext).
    /// </remarks>
    private async Task RunEditCoreAsync(Func<Task> edit)
    {
        if (_busy || _session is null) return;
        _editSelectionNames = _surface.SelectedControls.Select(_session.NameOf).ToArray();

        // Disabling the view below takes keyboard focus away from whatever in it had it, and
        // re-enabling does not give it back: after dragging a control the arrow keys, Delete and
        // the clipboard shortcuts went nowhere until the form was clicked again.
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Control;
        Visual[] disabled = [this, _toolboxPanel, _properties, _events];
        var refocus = focused is not null && disabled.Any(panel => panel.IsVisualAncestorOf(focused)) ? focused : null;

        _busy = true;
        IsEnabled = false;
        _toolboxPanel.IsEnabled = false;
        _properties.IsEnabled = false;
        _events.IsEnabled = false;
        try { await edit(); }
        catch (Exception exception) { ShowError(exception); }
        finally
        {
            _busy = false;
            _editSelectionNames = [];
            IsEnabled = true;
            _toolboxPanel.IsEnabled = true;
            _properties.IsEnabled = true;
            _events.IsEnabled = true;
            // Only when nothing else took focus meanwhile: an edit that opens the code (a
            // double-clicked event) leaves it in the editor, where the user goes on typing.
            var focusedNow = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
            if (focusedNow is null && refocus is { IsEffectivelyVisible: true }) refocus.Focus();

            // The edit has written its result to the session; a context loaded meanwhile is swapped in now.
            ApplyPendingDesignContext();
        }
    }

    private void ShowProblems()
    {
        var problems = (_session?.PreviewProblems ?? []).AsEnumerable();
        if (_resourceProblem is not null) problems = problems.Prepend(_resourceProblem);
        var details = string.Join("; ", problems);
        _status.Text = details.Length > 0 ? Localizer.Get(StringKeys.WinFormsDesignerPreviewProblems, details) : "";
    }
    private void ShowError(Exception exception) => _status.Text = Localizer.Get(StringKeys.WinFormsDesignerError, exception.GetBaseException().Message);
}
