using System.Collections.Concurrent;
using System.Security;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Basalt.Workspace.Projects;

/// <summary>
/// The projects a solution lists, read from the solution file itself.
///
/// A solution is not the folder around it. Visual Studio's Outer.sln in one
/// folder can list a project in a sibling folder and leave out one that sits
/// beside it, so the folder tree and the solution disagree. Both formats are
/// read: the classic .sln, whose project lines carry a type GUID, and .slnx,
/// whose Project elements may sit inside Folder groups, nested to any depth.
/// </summary>
public static partial class SolutionFile
{
    /// <summary>
    /// The type GUID of a solution folder. Folders group projects in the
    /// solution file; they are not projects and have no project file of their own.
    /// </summary>
    private const string SolutionFolderTypeId = "2150E333-8FDC-42A3-9474-1A3956D46DE8";

    /// <summary>How paths compare on this system: ignoring case on Windows and macOS.</summary>
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

    /// <summary>
    /// The parsed entries of each solution file, keyed by its full path and
    /// reused while the file keeps the same write time and length. Opening a
    /// solution and refreshing its tree both ask for the list; neither should
    /// parse the file again unless it changed.
    /// </summary>
    private static readonly ConcurrentDictionary<string, CachedListing> Cache = new(PathComparer);

    private sealed record CachedListing(DateTime WriteTimeUtc, long Length, IReadOnlyList<string> Entries);

    /// <summary>
    /// The extensions of the solution and project files the IDE opens. File &gt; Open
    /// offers exactly these, and a path outside them is refused.
    /// </summary>
    public static IReadOnlyList<string> OpenableExtensions { get; } = [".sln", ".slnx", ".csproj", ".vbproj"];

    /// <summary>The <see cref="OpenableExtensions"/> as the patterns of a file picker.</summary>
    public static IReadOnlyList<string> OpenablePatterns { get; } = OpenableExtensions.Select(extension => "*" + extension).ToList();

    /// <summary>Whether File &gt; Open, a recent entry or the command line may open this path.</summary>
    public static bool IsOpenable(string path) =>
        OpenableExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    public static bool IsSolutionFile(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".sln" or ".slnx";

    public static IReadOnlyDictionary<string, IReadOnlyDictionary<string, (string Configuration, string Platform)>>
        ProjectBuildConfigurationsOf(string path)
    {
        if (!IsSolutionFile(path))
            return new Dictionary<string, IReadOnlyDictionary<string, (string Configuration, string Platform)>>();

        MsBuildEnvironment.EnsureInitialized();
        return ReadProjectBuildConfigurations(path);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IReadOnlyDictionary<string, IReadOnlyDictionary<string, (string Configuration, string Platform)>>
        ReadProjectBuildConfigurations(string path)
    {
        var mappings = new Dictionary<string, IReadOnlyDictionary<string, (string Configuration, string Platform)>>(
            PathIdentity.Comparer);
        try
        {
            var solution = Microsoft.Build.Construction.SolutionFile.Parse(Path.GetFullPath(path));
            foreach (var project in solution.ProjectsInOrder)
            {
                if (!IsProjectFile(project.RelativePath)) continue;

                mappings[project.AbsolutePath] = project.ProjectConfigurations.ToDictionary(
                    entry => entry.Key,
                    entry => (entry.Value.ConfigurationName,
                        entry.Value.PlatformName.Equals("Any CPU", StringComparison.OrdinalIgnoreCase)
                            ? "AnyCPU"
                            : entry.Value.PlatformName),
                    StringComparer.OrdinalIgnoreCase);
            }
        }
        catch (Microsoft.Build.Exceptions.InvalidProjectFileException)
        {
            // Explorer may still open a partial solution that MSBuild cannot build.
            mappings.Clear();
        }

        return mappings;
    }

    /// <summary>Reads the build configurations declared by a Visual Studio solution.</summary>
    public static IReadOnlyList<(string Configuration, string Platform)> BuildConfigurationsOf(string path) =>
        Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".sln" => ReadSlnBuildConfigurations(path),
            ".slnx" => ReadSlnxBuildConfigurations(path),
            _ => []
        };

    private static IReadOnlyList<(string Configuration, string Platform)> ReadSlnxBuildConfigurations(string path)
    {
        var configurations = LoadSlnx(path)?.Root?.Elements()
            .FirstOrDefault(element => element.Name.LocalName == "Configurations");
        if (configurations is null) return [];

        var buildTypes = ReadNames("BuildType");
        var platforms = ReadNames("Platform");
        if (buildTypes.Length == 0) buildTypes = ["Debug", "Release"];
        if (platforms.Length == 0) platforms = ["Any CPU"];

        return (from buildType in buildTypes
                from platform in platforms
                select (buildType, platform)).ToArray();

        string[] ReadNames(string localName) => configurations.Elements()
            .Where(element => element.Name.LocalName == localName)
            .Select(element => (string?)element.Attribute("Name") ?? "")
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static IReadOnlyList<(string Configuration, string Platform)> ReadSlnBuildConfigurations(string path)
    {
        var configurations = new List<(string Configuration, string Platform)>();
        var inConfigurations = false;
        try
        {
            foreach (var line in File.ReadLines(path))
            {
                var entry = line.Trim();
                if (!inConfigurations)
                {
                    if (entry.StartsWith("GlobalSection(SolutionConfigurationPlatforms)", StringComparison.Ordinal))
                        inConfigurations = true;
                    continue;
                }

                if (entry == "EndGlobalSection") break;
                var separator = entry.IndexOf('|');
                var assignment = entry.IndexOf('=');
                if (separator <= 0 || assignment <= separator) continue;

                var configuration = entry[..separator].Trim();
                var platform = entry[(separator + 1)..assignment].Trim();
                if (configuration.Length > 0 && platform.Length > 0)
                    configurations.Add((configuration, platform));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        return configurations;
    }

    /// <summary>
    /// The project files a solution or project path stands for, as full paths
    /// in the order the solution lists them. For a project path, that project.
    /// Entries whose file does not exist are left out, and each file is listed once.
    /// </summary>
    public static IReadOnlyList<string> ProjectsOf(string solutionOrProjectPath)
    {
        var full = Path.GetFullPath(solutionOrProjectPath);
        var listed = Path.GetExtension(full).ToLowerInvariant() switch
        {
            ".sln" or ".slnx" => ListedEntries(full),
            _ => [full],
        };

        var seen = new HashSet<string>(PathComparer);
        var projects = new List<string>();
        foreach (var project in listed)
        {
            if (!IsProjectFile(project) || !File.Exists(project)) continue;
            if (seen.Add(project)) projects.Add(project);
        }
        return projects;
    }

    /// <summary>Whether a path names an MSBuild project file (.vbproj, .csproj and the rest).</summary>
    public static bool IsProjectFile(string path) =>
        Path.GetExtension(path).EndsWith("proj", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The entries of a solution file as full paths, reread only when the file
    /// changed. A file that cannot be read or parsed lists nothing.
    /// </summary>
    private static IReadOnlyList<string> ListedEntries(string solution)
    {
        DateTime writeTime;
        long length;
        try
        {
            var info = new FileInfo(solution);
            writeTime = info.LastWriteTimeUtc;
            length = info.Length;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        if (Cache.TryGetValue(solution, out var cached)
            && cached.WriteTimeUtc == writeTime && cached.Length == length)
            return cached.Entries;

        var entries = Path.GetExtension(solution).Equals(".slnx", StringComparison.OrdinalIgnoreCase)
            ? ReadSlnx(solution)
            : ReadSln(solution);

        Cache[solution] = new CachedListing(writeTime, length, entries);
        return entries;
    }

    private static IReadOnlyList<string> ReadSln(string solution)
    {
        string text;
        try { text = File.ReadAllText(solution); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }

        var directory = Path.GetDirectoryName(solution)!;
        var entries = new List<string>();
        foreach (Match match in SolutionProjectLine().Matches(text))
        {
            if (string.Equals(match.Groups["type"].Value, SolutionFolderTypeId, StringComparison.OrdinalIgnoreCase))
                continue;

            if (TryResolve(directory, match.Groups["path"].Value) is { } resolved) entries.Add(resolved);
        }
        return entries;
    }

    private static IReadOnlyList<string> ReadSlnx(string solution)
    {
        var document = LoadSlnx(solution);
        if (document is null) return [];

        // Descendants covers Project elements inside Folder groups, nested to any depth.
        var directory = Path.GetDirectoryName(solution)!;
        var entries = new List<string>();
        foreach (var project in document.Descendants().Where(e => e.Name.LocalName == "Project"))
        {
            var relative = (string?)project.Attribute("Path");
            if (!string.IsNullOrWhiteSpace(relative) && TryResolve(directory, relative) is { } resolved)
                entries.Add(resolved);
        }
        return entries;
    }

    private static XDocument? LoadSlnx(string solution)
    {
        try { return XDocument.Load(solution); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            return null;
        }
    }

    /// <summary>
    /// Resolves one entry of a solution file, or null when the entry cannot be
    /// a file path at all. A web-site entry such as http://localhost:50123 or
    /// an entry with a character no path may hold is one bad line, not a
    /// reason to refuse the whole solution: the others still open.
    /// </summary>
    private static string? TryResolve(string directory, string relative)
    {
        try
        {
            return Resolve(directory, relative);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>
    /// Solution files written on Windows use backslashes, which are ordinary
    /// characters in a file name on macOS and Linux. They are separators here.
    /// </summary>
    private static string Resolve(string directory, string relative) =>
        Path.GetFullPath(Path.Combine(directory, relative.Trim().Replace('\\', Path.DirectorySeparatorChar)));

    internal static string RewriteMovedProjectPaths(string solutionPath, string text, string oldPath, string newPath)
    {
        var directory = Path.GetDirectoryName(solutionPath)!;
        var oldPrefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(oldPath)) + Path.DirectorySeparatorChar;
        if (solutionPath.EndsWith(".sln", StringComparison.OrdinalIgnoreCase))
        {
            return SolutionProjectLine().Replace(text, match =>
            {
                if (string.Equals(match.Groups["type"].Value, SolutionFolderTypeId, StringComparison.OrdinalIgnoreCase))
                    return match.Value;

                var path = match.Groups["path"];
                var replacement = Replacement(path.Value);
                return replacement is null ? match.Value : match.Value[..(path.Index - match.Index)]
                    + replacement + match.Value[(path.Index - match.Index + path.Length)..];
            });
        }

        const string tags = """
            <!--.*?-->|<!\[CDATA\[.*?\]\]>|<\?.*?\?>|(?<tag><Project(?=[\s/>])(?:[^<>"']|"[^"]*"|'[^']*')*>)
            """;
        const string attributes = """
            (?<name>[\w:.-]+)\s*=\s*(?<quote>["'])(?<value>.*?)\k<quote>
            """;
        return Regex.Replace(text, tags, tag =>
        {
            if (!tag.Groups["tag"].Success) return tag.Value;

            return Regex.Replace(tag.Value, attributes, attribute =>
            {
                if (attribute.Groups["name"].Value != "Path") return attribute.Value;

                var value = attribute.Groups["value"];
                var replacement = Replacement(System.Net.WebUtility.HtmlDecode(value.Value));
                if (replacement is null) return attribute.Value;

                var offset = value.Index - attribute.Index;
                return attribute.Value[..offset] + SecurityElement.Escape(replacement)
                    + attribute.Value[(offset + value.Length)..];
            }, RegexOptions.Singleline | RegexOptions.CultureInvariant);
        }, RegexOptions.Singleline | RegexOptions.CultureInvariant);

        string? Replacement(string path)
        {
            if (TryResolve(directory, path) is not { } absolute
                || !absolute.StartsWith(oldPrefix, PathIdentity.Comparison)
                || !IsProjectFile(absolute))
                return null;

            var destination = Path.Combine(newPath, absolute[oldPrefix.Length..]);
            var relative = Path.GetRelativePath(directory, destination);
            return path.Contains('\\') ? relative.Replace('/', '\\') : relative.Replace('\\', '/');
        }
    }

    // Project line of a classic solution: Project("{type}") = "name", "path", "{guid}".
    [GeneratedRegex("""^\s*Project\("\{(?<type>[^}]+)\}"\)\s*=\s*"[^"]*"\s*,\s*"(?<path>[^"]+)"\s*,""", RegexOptions.Multiline)]
    private static partial Regex SolutionProjectLine();
}
