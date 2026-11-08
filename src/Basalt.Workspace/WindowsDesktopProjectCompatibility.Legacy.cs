using System.Xml.Linq;

namespace Basalt.Workspace;

public static partial class WindowsDesktopProjectCompatibility
{
    private static IReadOnlyList<string> FindLegacyWindowsFormsProjects(string path)
    {
        var projects = new List<string>();
        var visited = new HashSet<string>(PathComparison.Comparer);
        foreach (var project in ProjectsOf(path))
        {
            CollectLegacyWindowsFormsProjects(project, visited, projects);
        }

        return projects;
    }

    private static void CollectLegacyWindowsFormsProjects(
        string projectPath, HashSet<string> visited, List<string> projects)
    {
        if (!projectPath.EndsWith("proj", StringComparison.OrdinalIgnoreCase)) return;
        if (!visited.Add(projectPath) || !File.Exists(projectPath)) return;

        XDocument document;
        try
        {
            document = XDocument.Load(projectPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            return;
        }

        var root = document.Root;
        if (root is null) return;

        var isSdkProject = root.Attribute("Sdk") is not null
            || root.Descendants().Any(element => element.Name.LocalName == "Sdk"
                || (element.Name.LocalName == "Import" && element.Attribute("Sdk") is not null));
        var targetsFramework = root.Descendants().Any(element =>
            element.Name.LocalName == "TargetFrameworkVersion" && !string.IsNullOrWhiteSpace(element.Value));
        var referencesForms = root.Descendants().Any(element =>
            element.Name.LocalName == "Reference" && IsWindowsFormsReference((string?)element.Attribute("Include")));

        if (!isSdkProject && targetsFramework && referencesForms) projects.Add(projectPath);

        var directory = Path.GetDirectoryName(projectPath)!;
        foreach (var reference in root.Descendants().Where(element => element.Name.LocalName == "ProjectReference"))
        {
            var include = (string?)reference.Attribute("Include");
            if (string.IsNullOrWhiteSpace(include) || include.Contains("$(", StringComparison.Ordinal)) continue;

            CollectLegacyWindowsFormsProjects(Resolve(directory, include), visited, projects);
        }
    }

    private static bool IsWindowsFormsReference(string? include)
    {
        if (string.IsNullOrWhiteSpace(include)) return false;

        var assemblyName = include.Split(',')[0].Trim();
        return assemblyName.Equals("System.Windows.Forms", StringComparison.OrdinalIgnoreCase);
    }
}
