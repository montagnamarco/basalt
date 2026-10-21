using Basalt.Shell.ViewModels;

namespace Basalt.Shell.Controls;

/// <summary>
/// The icon a Solution Explorer node calls for.
///
/// Containers are named by their kind and files by their name (IdeIcons.ForFile). Two things come from the node:
/// a .vb file is a form when the explorer found its companion .Designer.vb, which is the one signal it has (no
/// second parser reads the file to find out), and a project file is told apart by its language. A project node,
/// the one built from a folder of the solution, keeps the project box: it is a container, as the folder it replaces.
/// </summary>
public static class ExplorerIcons
{
    public static IconKind For(SolutionTreeNode? node)
    {
        if (node is null) return IconKind.None;

        return node.Kind switch
        {
            NodeKind.Solution => IconKind.Solution,
            NodeKind.Project => ForProject(node),
            NodeKind.Folder => IconKind.Folder,
            _ => node.IsForm ? IconKind.VisualBasicFormFile : IdeIcons.ForFile(node.Path)
        };
    }

    /// <summary>
    /// A project node is the plain project box. A project file listed as a file (the one a project opened on its own
    /// stands for, or one in the solution's own folder) wears the mark of its language, as the file it is.
    /// </summary>
    private static IconKind ForProject(SolutionTreeNode node)
    {
        if (node.FolderPath is not null) return IconKind.Project;

        return IdeIcons.ForFile(node.Path) switch
        {
            IconKind.VisualBasicProjectFile => IconKind.VisualBasicProjectFile,
            IconKind.CSharpProjectFile => IconKind.CSharpProjectFile,
            _ => IconKind.Project
        };
    }
}
