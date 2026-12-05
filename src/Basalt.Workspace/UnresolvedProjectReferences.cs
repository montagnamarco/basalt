using Microsoft.CodeAnalysis;

namespace Basalt.Workspace;

/// <summary>
/// Finds loaded projects whose design-time build is missing framework or portable WinForms references.
/// </summary>
/// <remarks>
/// Such a project opens without any error, yet every framework and package
/// type is unknown to Roslyn, so completion, colouring and quick actions go
/// quiet with nothing to explain why. Measured with .NET SDK 11.0.100 beside
/// SDK 10.0.401: a net10.0 project that was never restored loaded with 0
/// metadata references, and with 167 after "dotnet restore", because that SDK
/// takes the net10.0 targeting pack from the NuGet cache rather than from the
/// packs installed with it.
/// </remarks>
internal static class UnresolvedProjectReferences
{
    /// <summary>Returns each affected project path once.</summary>
    internal static IReadOnlyList<string> FindProjectPaths(Solution solution, bool usesPackagedWinForms = false)
    {
        var projectPaths = new List<string>();

        foreach (var project in solution.Projects)
        {
            if (project.FilePath is null) continue;
            if (project.MetadataReferences.Count > 0 && !MissingPackagedWinForms(project, usesPackagedWinForms))
                continue;

            // A project with several target frameworks is loaded once per framework.
            if (projectPaths.Contains(project.FilePath, PathIdentity.Comparer)) continue;

            projectPaths.Add(project.FilePath);
        }

        return projectPaths;
    }

    private static bool MissingPackagedWinForms(Project project, bool usesPackagedWinForms)
    {
        if (!usesPackagedWinForms) return false;

        // The targeting pack can resolve on a cold open even when the retargeted NuGet package does not.
        var hasForms = project.MetadataReferences
            .OfType<PortableExecutableReference>()
            .Any(reference => string.Equals(Path.GetFileName(reference.FilePath), "System.Windows.Forms.dll",
                StringComparison.OrdinalIgnoreCase));
        return !hasForms && WindowsDesktopProjectCompatibility.NeedsRetargeting(project.FilePath!);
    }
}
