using Basalt.Workspace.SourceControl;

namespace Basalt.Shell.Git;

/// <summary>A commit together with where the graph puts it.</summary>
internal sealed record HistoryEntry(HistoryCommit Commit, HistoryGraphRow Graph);
