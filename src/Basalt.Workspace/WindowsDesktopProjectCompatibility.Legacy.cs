using System.Xml.Linq;

namespace Basalt.Workspace;

public static partial class WindowsDesktopProjectCompatibility
{
    private sealed class WindowsProjectDeclarations
    {
        internal List<string> LegacyProjects { get; } = [];
        internal List<string> ComProjects { get; } = [];
        internal List<string> WpfProjects { get; } = [];
        internal bool HasPotentialNativeRequirements { get; set; }
    }

    private static WindowsProjectDeclarations FindWindowsProjectDeclarations(string path)
    {
        var declarations = new WindowsProjectDeclarations();
        var visited = new HashSet<string>(PathComparison.Comparer);
        foreach (var project in ProjectsOf(path))
        {
            CollectWindowsProjectDeclarations(project, visited, declarations);
        }

        return declarations;
    }

    private static void CollectWindowsProjectDeclarations(
        string projectPath, HashSet<string> visited, WindowsProjectDeclarations declarations)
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

        if (!isSdkProject && targetsFramework && referencesForms) declarations.LegacyProjects.Add(projectPath);
        if (DeclaresComReferences(root)) declarations.ComProjects.Add(projectPath);
        if (DeclaresWpf(root)) declarations.WpfProjects.Add(projectPath);

        if (!declarations.HasPotentialNativeRequirements)
        {
            declarations.HasPotentialNativeRequirements = ContainsNativeRequirements(root)
                || HasMatchingImports(projectPath, root, ContainsNativeRequirements, ContainsNativeRequirements);
        }

        foreach (var reference in ReferencedProjects(projectPath, root))
            CollectWindowsProjectDeclarations(reference, visited, declarations);
    }

    private static bool DeclaresWpf(XElement root)
    {
        var property = root.Elements()
            .Where(group => group.Name.LocalName == "PropertyGroup" && group.Attribute("Condition") is null)
            .SelectMany(group => group.Elements())
            .LastOrDefault(element => element.Name.LocalName == "UseWPF" && element.Attribute("Condition") is null);

        return property is not null && IsEnabledProperty(property, "UseWPF");
    }

    private static bool DeclaresComReferences(XElement root) =>
        root.Elements()
            .Where(group => group.Name.LocalName == "ItemGroup" && group.Attribute("Condition") is null)
            .SelectMany(group => group.Elements())
            .Any(item => IsComItem(item)
                && item.Attribute("Condition") is null
                && !string.IsNullOrWhiteSpace((string?)item.Attribute("Include")));

    private static bool ContainsNativeRequirements(XElement root) =>
        root.Descendants().Any(element => IsComItem(element) || IsEnabledProperty(element, "UseWPF"));

    private static bool IsComItem(XElement element) =>
        element.Name.LocalName is "COMReference" or "COMFileReference";

    private static bool IsWindowsFormsReference(string? include)
    {
        if (string.IsNullOrWhiteSpace(include)) return false;

        var assemblyName = include.Split(',')[0].Trim();
        return assemblyName.Equals("System.Windows.Forms", StringComparison.OrdinalIgnoreCase);
    }
}
