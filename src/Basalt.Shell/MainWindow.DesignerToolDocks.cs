using Avalonia.Controls;
using Avalonia.Threading;
using Basalt.Designer;
using Basalt.Core.Localization;
using Basalt.Shell.Controls;
using Dock.Model.Core;

namespace Basalt.Shell;

public partial class MainWindow
{
    private readonly ContentControl _designerToolboxDock = new();
    private readonly ContentControl _designerPropertiesDock = new();
    private readonly EmptyState _toolboxWithoutDesign = new(
        Localizer.Get(StringKeys.ToolboxNoDesign), IconKind.Toolbox);
    private readonly EmptyState _propertiesWithoutDesign = new(
        Localizer.Get(StringKeys.PropertiesNoDesign), IconKind.Properties);

    private void InitializeDesignerToolDocks()
    {
        _contents[_factory.Toolbox] = _designerToolboxDock;
        _contents[_factory.Properties] = _designerPropertiesDock;
        RefreshDesignerToolDocks();
    }

    private IDock? DefaultDockForTool(IDockable tool)
    {
        if (tool == _factory.Properties)
            return _factory.DesignerToolsArea;
        if (tool == _factory.Toolbox)
            return _factory.ToolboxArea;

        // Everything else that is not already anchored elsewhere (Solution
        // Explorer and the Git panels at top right) opens in the bottom
        // strip the first time it is asked for: Search, References, Object
        // Browser, Tests, Database, the Git history and diff, and the debug
        // tools now open on demand rather than crowding it from the start.
        if (tool == _factory.SolutionExplorer || tool == _factory.GitChanges || tool == _factory.GitBranches)
            return null;

        return _factory.BottomArea;
    }

    private void FocusAvaloniaDesignerProperties(DesignerSession session)
    {
        ShowTool(_factory.Properties);
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(ViewModel.ActiveDesigner, session))
                _properties?.FocusPropertySearch();
        }, DispatcherPriority.Loaded);
    }

    private void CancelInactivePropertyFocus(Control? nextProperties)
    {
        if (_designerPropertiesDock.Content is WinFormsPropertyPanel previous
            && !ReferenceEquals(previous, nextProperties))
            previous.CancelSelectedPropertyFocusRequest();
    }

    private void RefreshDesignerToolDocks()
    {
        ViewModel.DesignerUndoRequested = null;
        ViewModel.DesignerRedoRequested = null;
        var document = ViewModel.ActiveDocument;
        var host = document is not null
            && _documents.TryGetValue(document, out var dockable)
            && _contents.TryGetValue(dockable, out var content)
                ? content as DesignerHost : null;

        // A companion editor can replace the markup while this tab is in the background.
        host?.RefreshVisibleDesigner();

        // Stable dock hosts preserve floating windows and docking positions
        // while their document-specific controls follow the active designer.
        if (host is { ShowingDesigner: true, DesignerView: WinFormsDesignerView forms })
        {
            ViewModel.ActiveDesigner = null;
            ViewModel.DesignerUndoRequested = forms.UndoDesignerEdit;
            ViewModel.DesignerRedoRequested = forms.RedoDesignerEdit;
            CancelInactivePropertyFocus(forms.PropertiesContent);
            _designerToolboxDock.Content = forms.ToolboxContent;
            _designerPropertiesDock.Content = forms.PropertiesContent;
            _elementTree?.Show(null);
            return;
        }

        CancelInactivePropertyFocus(null);
        // Commands and docks must follow the actual surface. Asking the
        // model to parse here could create a session the host never displayed.
        var session = host is { ShowingDesigner: true, DesignerView: DesignSurface { Session: { } visibleSession } }
            && ViewModel.IsCurrentDesignerSession(host.Document, visibleSession)
                ? visibleSession
                : null;
        ViewModel.ActiveDesigner = session;
        if (session is not null)
        {
            ViewModel.DesignerUndoRequested = () =>
                ApplyAvaloniaHistoryEdit(session, session.History.CanUndo, session.Undo);
            ViewModel.DesignerRedoRequested = () =>
                ApplyAvaloniaHistoryEdit(session, session.History.CanRedo, session.Redo);
        }

        _designerToolboxDock.Content = session is null ? _toolboxWithoutDesign : _toolbox;
        _designerPropertiesDock.Content = session is null ? _propertiesWithoutDesign : _properties;
        _properties?.Show(session);
        _events?.Show(session);
        _elementTree?.Show(session);
    }

    private void ApplyAvaloniaHistoryEdit(DesignerSession session, bool canEdit, Action edit)
    {
        if (!canEdit) return;

        edit();
        if (!ReferenceEquals(ViewModel.ActiveDesigner, session)) return;

        _properties?.Show(session);
        _events?.Show(session);
    }
}
