using System.Xml.Linq;
using Basalt.Core.Platform;

namespace Basalt.Workspace;

public static partial class WindowsDesktopProjectCompatibility
{
    private static bool HasWindowsDesktopSettings(XElement root)
    {
        if (((string?)root.Attribute("Sdk"))?.Contains("WindowsDesktop", StringComparison.OrdinalIgnoreCase) == true)
        {
            return true;
        }

        foreach (var element in root.Descendants())
        {
            var name = element.Name.LocalName;
            if (name == "Sdk" && ((string?)element.Attribute("Name"))?.Contains("WindowsDesktop", StringComparison.OrdinalIgnoreCase) == true)
            {
                return true;
            }

            if (name == "UseWindowsForms" && element.Value.Trim().Equals("true", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (name is "TargetFramework" or "TargetFrameworks"
                && element.Value.Contains("-windows", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasWindowsDesktopImports(string projectPath, XElement root)
    {
        var visitedImports = new HashSet<string>(PathComparison.Comparer) { projectPath };
        var directory = Path.GetDirectoryName(projectPath)!;
        var props = FindDirectoryBuildProps(directory);
        if (props is not null && ImportedFileUsesWindowsDesktop(props, visitedImports))
        {
            return true;
        }

        return ImportsUseWindowsDesktop(root, directory, visitedImports);
    }

    private static string? FindDirectoryBuildProps(string directory)
    {
        for (var current = new DirectoryInfo(directory); current is not null; current = current.Parent)
        {
            var props = Path.Combine(current.FullName, "Directory.Build.props");
            if (File.Exists(props))
            {
                return props;
            }
        }

        return null;
    }

    private static bool ImportedFileUsesWindowsDesktop(string path, HashSet<string> visitedImports)
    {
        var firstVisit = visitedImports.Add(path);
        if (!firstVisit)
        {
            return false;
        }

        XDocument document;
        try
        {
            document = XDocument.Load(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            return false;
        }

        return document.Root is { } root
            && (HasWindowsDesktopSettings(root)
                || ImportsUseWindowsDesktop(root, Path.GetDirectoryName(path)!, visitedImports));
    }

    private static bool ImportsUseWindowsDesktop(XElement root, string directory, HashSet<string> visitedImports)
    {
        foreach (var import in root.Descendants().Where(element => element.Name.LocalName == "Import"))
        {
            var include = (string?)import.Attribute("Project");
            if (string.IsNullOrWhiteSpace(include))
            {
                continue;
            }

            // This intrinsic has a known value without executing property functions
            // or requiring an SDK evaluation before retargeting can be decided.
            include = include.Replace("$(MSBuildThisFileDirectory)",
                Path.EndsInDirectorySeparator(directory) ? directory : directory + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase);
            if (include.Contains("$(", StringComparison.Ordinal) || include.IndexOfAny(['*', '?']) >= 0)
            {
                continue;
            }

            if (ImportedFileUsesWindowsDesktop(Resolve(directory, include), visitedImports))
            {
                return true;
            }
        }

        return false;
    }
}
