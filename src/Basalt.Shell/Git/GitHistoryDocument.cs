using Basalt.Core.Localization;
using Basalt.Workspace;
using Basalt.Workspace.SourceControl;
using Dock.Model.Mvvm.Controls;

namespace Basalt.Shell.Git;

/// <summary>The Git History document: every branch and commit of the repository as a graph.</summary>
internal sealed class GitHistoryDocument : Document
{
    public GitHistoryDocument(GitSourceControlService repository)
    {
        Id = "git-history";
        Title = Localizer.Get(StringKeys.GitHistoryTitle);
        Repository = repository;
        Reader = new GitHistoryReader(repository.RepositoryPath);
        View = new GitHistoryView(Reader);
    }

    /// <summary>The repository this history shows, to tell when the solution moved to another.</summary>
    public GitSourceControlService Repository { get; }

    public GitHistoryReader Reader { get; }

    /// <summary>The content of the tab; see <see cref="GitDiffDocument.View"/> for why it is not Content.</summary>
    public GitHistoryView View { get; }
}
