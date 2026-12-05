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

            if (IsEnabledProperty(element, "UseWindowsForms") || IsEnabledProperty(element, "UseWPF"))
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

    private static bool IsEnabledProperty(XElement element, string propertyName) =>
        element.Name.LocalName == propertyName
        && element.Value.Trim().Equals("true", StringComparison.OrdinalIgnoreCase);

    private static bool HasMatchingImports(
        string projectPath, XElement root, Func<XElement, bool> matches,
        Func<XElement, bool>? matchesDirectoryTargets = null)
    {
        var visitedImports = new HashSet<string>(PathComparison.Comparer) { projectPath };
        var projectDirectory = Path.GetDirectoryName(projectPath)!;
        var props = FindDirectoryBuildFile(projectDirectory, "Directory.Build.props");
        if (props is not null && ImportedFileMatches(props, projectDirectory, visitedImports, matches))
        {
            return true;
        }

        if (ImportsMatch(root, projectDirectory, projectDirectory, visitedImports, matches))
            return true;

        if (matchesDirectoryTargets is null) return false;

        var targets = FindDirectoryBuildFile(projectDirectory, "Directory.Build.targets");
        return targets is not null && ImportedFileMatches(targets, projectDirectory, visitedImports, matchesDirectoryTargets);
    }

    private static string? FindDirectoryBuildFile(string directory, string name)
    {
        for (var current = new DirectoryInfo(directory); current is not null; current = current.Parent)
        {
            var path = Path.Combine(current.FullName, name);
            if (File.Exists(path))
            {
                return path;
            }
        }

        return null;
    }

    private static bool ImportedFileMatches(
        string path, string projectDirectory, HashSet<string> visitedImports, Func<XElement, bool> matches)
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
            && (matches(root) || ImportsMatch(root, Path.GetDirectoryName(path)!, projectDirectory, visitedImports, matches));
    }

    private static bool ImportsMatch(
        XElement root, string directory, string projectDirectory, HashSet<string> visitedImports, Func<XElement, bool> matches)
    {
        foreach (var import in root.Descendants().Where(element => element.Name.LocalName == "Import"))
        {
            var include = (string?)import.Attribute("Project");
            if (string.IsNullOrWhiteSpace(include))
            {
                continue;
            }

            // MSBuildProjectDirectory stays fixed as imports move between directories.
            include = include
                .Replace("$(MSBuildThisFileDirectory)",
                    Path.EndsInDirectorySeparator(directory) ? directory : directory + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase)
                .Replace("$(MSBuildProjectDirectory)", projectDirectory, StringComparison.OrdinalIgnoreCase);
            if (include.Contains("$(", StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var importedFile in ImportFiles(directory, include))
            {
                if (ImportedFileMatches(importedFile, projectDirectory, visitedImports, matches))
                    return true;
            }
        }

        return false;
    }

    private static IEnumerable<string> ImportFiles(string directory, string include)
    {
        var firstWildcard = include.IndexOfAny(['*', '?']);
        if (firstWildcard < 0) return [Resolve(directory, include)];

        var prefixSeparator = Math.Max(include.LastIndexOf('/', firstWildcard), include.LastIndexOf('\\', firstWildcard));
        var parent = prefixSeparator < 0 ? directory : Resolve(directory, include[..(prefixSeparator + 1)]);
        var segments = include[(prefixSeparator + 1)..].Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        return MatchImportFiles(parent, segments, 0);
    }

    private static IEnumerable<string> MatchImportFiles(string directory, string[] segments, int index)
    {
        var segment = segments[index];
        if (index == segments.Length - 1)
        {
            foreach (var file in GlobEntries(directory, segment, directories: false))
                yield return file;
            yield break;
        }

        if (segment == "**")
        {
            foreach (var file in MatchImportFiles(directory, segments, index + 1))
                yield return file;
            foreach (var child in GlobEntries(directory, "*", directories: true))
                foreach (var file in MatchImportFiles(child, segments, index))
                    yield return file;
            yield break;
        }

        var children = segment.IndexOfAny(['*', '?']) < 0
            ? [Path.Combine(directory, segment)]
            : GlobEntries(directory, segment, directories: true);
        foreach (var child in children)
            foreach (var file in MatchImportFiles(child, segments, index + 1))
                yield return file;
    }

    private static string[] GlobEntries(string directory, string pattern, bool directories)
    {
        // Recursive wildcards must not follow directory symlinks back into the same tree.
        var options = new EnumerationOptions
        {
            AttributesToSkip = directories ? FileAttributes.ReparsePoint : 0,
            IgnoreInaccessible = true,
            MatchType = MatchType.Simple,
        };
        try
        {
            return directories
                ? Directory.GetDirectories(directory, pattern, options)
                : Directory.GetFiles(directory, pattern, options);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
