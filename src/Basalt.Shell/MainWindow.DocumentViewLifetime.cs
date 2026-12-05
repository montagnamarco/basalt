using Basalt.Shell.Docking;
using Basalt.Shell.ViewModels;
using Dock.Model.Core;

namespace Basalt.Shell;

public partial class MainWindow
{
    private bool _activatingDockDocument;

    private void InitializeDocumentViewLifetime()
    {
        _factory.ActiveDockableChanged += (_, args) => ActivateDockDocument(args.Dockable);
        _factory.FocusedDockableChanged += (_, args) => ActivateDockDocument(args.Dockable);

        ViewModel.OpenDocuments.CollectionChanged += (_, _) =>
        {
            foreach (var document in _documents.Keys.Where(document => !ViewModel.OpenDocuments.Contains(document)).ToArray())
            {
                ReleaseDocumentView(document);
            }
        };
        _factory.DockableClosed += (_, args) =>
        {
            // A closed terminal tab takes its shell with it. Its view used to
            // stay in _contents, alive and attached to a shell nobody could
            // see or reach again, until the window closed.
            if (args.Dockable is TerminalTool terminal)
            {
                if (_contents.Remove(terminal, out var view)) (view as IDisposable)?.Dispose();
                return;
            }

            if (args.Dockable is not IdeDocument dockable || !ViewModel.OpenDocuments.Contains(dockable.Document))
            {
                return;
            }

            if (ReferenceEquals(ViewModel.ActiveDocument, dockable.Document))
            {
                ViewModel.CloseActiveDocument();
            }
            else
            {
                ViewModel.CloseDocument(dockable.Document);
            }
        };
    }

    private void ActivateDockDocument(IDockable? dockable)
    {
        if (_activatingDockDocument || dockable is not IdeDocument tab
            || ReferenceEquals(ViewModel.ActiveDocument, tab.Document)
            || !_documents.TryGetValue(tab.Document, out var currentTab)
            || !ReferenceEquals(currentTab, tab))
            return;

        _activatingDockDocument = true;
        try
        {
            ViewModel.ActivateFromTabSelection(tab.Document);
        }
        finally
        {
            _activatingDockDocument = false;
        }
    }

    private void ReleaseDocumentTabs()
    {
        foreach (var tab in _documents.Values)
            tab.Dispose();

        _documents.Clear();
    }

    private IdeDocument GetOrAddDocumentTab(IDock area, EditorDocumentViewModel document)
    {
        if (_documents.TryGetValue(document, out var dockable))
            return dockable;

        dockable = new IdeDocument(document);
        _documents.Add(document, dockable);
        _factory.AddDockable(area, dockable);
        return dockable;
    }

    private void RestoreDocumentTabsAfterReset(EditorDocumentViewModel? activeDocument, IDockable? selectedTab)
    {
        if (_factory.DocumentArea is not { } area) return;

        foreach (var document in ViewModel.OpenDocuments)
            GetOrAddDocumentTab(area, document);

        RestoreDatabaseDocumentsAfterReset();
        RestoreGitDocumentsAfterReset();

        if (selectedTab is not null and not IdeDocument
            && area.VisibleDockables?.Contains(selectedTab) == true)
        {
            if (activeDocument is not null && _documents.TryGetValue(activeDocument, out var fileTab))
                ActivateDockDocument(fileTab);

            _factory.SetActiveDockable(selectedTab);
            _factory.SetFocusedDockable(area, selectedTab);
            return;
        }

        if (activeDocument is not null && _documents.ContainsKey(activeDocument))
            ViewModel.ActivateFromTabSelection(activeDocument);
    }

    private void ReleaseDocumentView(EditorDocumentViewModel document)
    {
        if (!_documents.Remove(document, out var dockable))
        {
            return;
        }

        if (_contents.Remove(dockable, out var content))
        {
            (content as IDisposable)?.Dispose();
        }

        _headed.Remove(dockable);
        dockable.Dispose();
        RefreshDesignerToolDocks();
        // Removing the model may originate from Close All or opening another solution.
        // Close the visual tab too; the closed event observes an already removed model.
        if (dockable.Owner is IDock owner && owner.VisibleDockables?.Contains(dockable) == true)
        {
            _factory.CloseDockable(dockable);
        }
    }
}
