using Avalonia.Controls;
using Basalt.Shell.Docking;
using Basalt.Shell.Git;
using Basalt.Workspace;
using Dock.Model.Core;

namespace Basalt.Shell;

/// <summary>
/// The Git diff tabs and the Git History document: documents in the document
/// area rather than panels.
/// </summary>
/// <remarks>
/// What they do lives in <c>Basalt.Shell.Git</c>; this file connects them to the
/// window: where their content is looked up, what a closed tab releases, and
/// that a repository refresh reaches them.
/// </remarks>
public partial class MainWindow
{
    private GitDiffTabs _gitDiffTabs = null!;
    private GitHistoryDocument? _gitHistoryDocument;

    private void BuildGitDocuments()
    {
        _gitDiffTabs = new GitDiffTabs(
            _factory,
            () => ViewModel.Repository,
            AttachDocumentContent,
            ReleaseDocumentContent,
            ViewModel.WriteOutput,
            RefreshGitAsync);

        _factory.DockableClosed += (_, args) => ForgetGitDocument(args.Dockable);
        Closed += (_, _) => _gitDiffTabs.Dispose();
    }

    /// <summary>The dock layout, to tell a document from a panel. For the tests.</summary>
    internal IdeDockFactory DockFactoryForTests => _factory;

    /// <summary>The diff tabs. For the tests.</summary>
    internal GitDiffTabs GitDiffTabsForTests => _gitDiffTabs;

    /// <summary>The Git History document, once opened. For the tests.</summary>
    internal GitHistoryDocument? GitHistoryDocumentForTests => _gitHistoryDocument;

    /// <summary>Tells the dock which control a document tab shows.</summary>
    private void AttachDocumentContent(IDockable document, Control content) => _contents[document] = content;

    private void ReleaseDocumentContent(IDockable document)
    {
        _contents.Remove(document);
        _headed.Remove(document);
    }

    /// <summary>
    /// Opens the Git History document, or brings the open one to the front, and
    /// makes sure it is reading the repository.
    /// </summary>
    private async Task ShowGitHistoryAsync()
    {
        ViewModel.WelcomeDismissed = true;

        if (ViewModel.Repository is not GitSourceControlService git)
        {
            // Without a repository the Changes panel is where the offer to start one is.
            ShowTool(_factory.GitChanges);
            return;
        }

        if (_gitHistoryDocument is { } stale && !ReferenceEquals(stale.Repository, git))
            CloseGitHistoryDocument();

        var document = _gitHistoryDocument ??= OpenGitHistoryDocument(git);

        _factory.ShowDocument(document);

        await document.View.LoadAsync();
    }

    private GitHistoryDocument OpenGitHistoryDocument(GitSourceControlService git)
    {
        var document = new GitHistoryDocument(git);

        document.View.FileDiffRequested += (_, request) => Guarded.Run(
            () => _gitDiffTabs.OpenCommitFileAsync(request.Commit, request.File, document.Reader),
            ViewModel.WriteOutput,
            "git");

        document.View.Failed += (_, message) => ViewModel.WriteOutput(message);

        AttachDocumentContent(document, document.View);

        return document;
    }

    /// <summary>
    /// Reads the history again if it is open and something moved; cheap when
    /// nothing did. A history of another repository, left over from the
    /// previous solution, is closed rather than shown under the new one.
    /// </summary>
    private void ReloadGitHistoryDocument()
    {
        if (_gitHistoryDocument is not { } document) return;

        if (!ReferenceEquals(document.Repository, ViewModel.Repository))
        {
            CloseGitHistoryDocument();
            return;
        }

        Guarded.Run(() => document.View.LoadAsync(), ViewModel.WriteOutput, "git");
    }

    /// <summary>Releases what a closed git tab held. Called for every closed document.</summary>
    private void ForgetGitDocument(IDockable? dockable)
    {
        if (dockable is GitDiffDocument)
        {
            _gitDiffTabs.Forget(dockable);
            return;
        }

        if (dockable is not GitHistoryDocument history || !ReferenceEquals(history, _gitHistoryDocument)) return;

        _gitHistoryDocument = null;
        ReleaseDocumentContent(history);
        history.View.Dispose();
    }

    private void CloseGitHistoryDocument()
    {
        if (_gitHistoryDocument is not { } document) return;

        _factory.CloseDockable(document);
        ForgetGitDocument(document);
    }

    /// <summary>Closes the diff tabs and the history, for a solution that has no repository.</summary>
    private void CloseGitDocuments()
    {
        _gitDiffTabs.CloseAll();
        CloseGitHistoryDocument();
    }

    /// <summary>Puts the open git tabs into the document area of a rebuilt layout.</summary>
    private void RestoreGitDocumentsAfterReset()
    {
        _gitDiffTabs.RestoreAfterReset();

        if (_gitHistoryDocument is { } document && _factory.DocumentArea is { } area)
            _factory.AddDockable(area, document);
    }
}
