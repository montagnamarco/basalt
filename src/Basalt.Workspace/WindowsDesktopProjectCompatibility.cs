using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Basalt.Core.Platform;

namespace Basalt.Workspace;

/// <summary>
/// Lets Basalt open, build and run Visual Basic WinForms projects made by
/// Visual Studio on Windows, on macOS and Linux, without touching the user's
/// project files.
///
/// Such a project targets <c>net6.0-windows</c> and sets
/// <c>UseWindowsForms</c>; the SDK refuses it off Windows. Basalt.Forms
/// implements the same API on plain <c>net10.0</c>, so at build time the
/// project is retargeted onto it through MSBuild global properties that name
/// three files shipped beside the IDE (<c>WindowsDesktop/</c>):
/// <list type="bullet">
/// <item>the props file isolates <c>obj</c> and <c>bin</c> to <c>obj/basalt</c>
/// and <c>bin/basalt</c> for every project outside the Basalt source tree;</item>
/// <item>the retarget file maps any project that uses Windows Forms or targets a
/// <c>-windows</c> framework to the supported portable .NET 10 or .NET 11 targets;</item>
/// <item>the targets file references Basalt.Forms and drops the Windows-only
/// System.Drawing.Common package, which would make System.Drawing ambiguous.</item>
/// </list>
/// The same properties must reach restore, build, run (so <c>dotnet run
/// --no-build</c> looks in <c>bin/basalt</c>) and Roslyn's design-time load.
/// On Windows nothing is returned: the real WinForms is used.
///
/// Detection reads project XML, the nearest Directory.Build.props and resolvable
/// file imports. Arbitrary MSBuild property expressions are not evaluated.
/// </summary>
public static partial class WindowsDesktopProjectCompatibility
{
    /// <summary>The folder, beside the application, that holds the MSBuild files.</summary>
    public static string FilesDirectory => Path.Combine(AppContext.BaseDirectory, "WindowsDesktop");

    /// <summary>
    /// The global properties that retarget the projects of the solution or
    /// project at <paramref name="path"/>; empty on Windows, when the path holds
    /// no Windows desktop project, or when the Basalt.Forms sources cannot be found.
    /// </summary>
    public static IReadOnlyDictionary<string, string> GetGlobalProperties(string path) =>
        Resolve(path).Properties;

    /// <summary>
    /// Like <see cref="GetGlobalProperties(string)"/>, and also says when the
    /// retargeting is needed but cannot be done because the Basalt.Forms
    /// sources are missing. Reads the solution and project files and walks the
    /// disk: call it off the interface thread (see
    /// <see cref="WindowsDesktopCompatibilitySession"/>, which does).
    /// </summary>
    public static WindowsDesktopRetargeting Resolve(string path)
    {
        var result = Resolve(path, OperatingSystem.IsWindows(), BasaltSourceRoot.TryFind(), BasaltWinFormsPackages.TryFind());
        return result.SourcesMissing
            ? result with { MissingPackageArchive = BasaltWinFormsPackages.MissingArchiveInPartialFeed() }
            : result;
    }

    internal static IReadOnlyDictionary<string, string> GetGlobalProperties(
        string path, bool isWindows, string? sourceRoot) =>
        Resolve(path, isWindows, sourceRoot, packages: null).Properties;

    internal static WindowsDesktopRetargeting Resolve(string path, bool isWindows, string? sourceRoot) =>
        Resolve(path, isWindows, sourceRoot, packages: null);

    internal static WindowsDesktopRetargeting Resolve(
        string path, bool isWindows, string? sourceRoot, BasaltWinFormsPackages? packages,
        string? compatibilityFilesDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return WindowsDesktopRetargeting.None;

        // A project that references the Basalt.WinForms package (the WinForms
        // template, without sources) needs the folder of the shipped packages as
        // an extra restore source, on every system. The project does not say
        // where it is: it would be a path of this machine.
        var properties = new Dictionary<string, string>();
        if (packages is not null && UsesWinFormsPackage(path))
            properties["RestoreAdditionalProjectSources"] = packages.Source;

        if (isWindows) return new WindowsDesktopRetargeting(properties, SourcesMissing: false);

        var declarations = FindWindowsProjectDeclarations(path);
        var available = new WindowsDesktopRetargeting(properties, SourcesMissing: false)
        {
            LegacyWindowsFormsProjects = declarations.LegacyProjects,
            ProjectsDeclaringComReferences = declarations.ComProjects,
            ProjectsDeclaringWpf = declarations.WpfProjects,
        };
        var reference = BasaltWinFormsReference.Resolve(sourceRoot, packages);
        var filesDirectory = compatibilityFilesDirectory ?? FilesDirectory;
        var targets = Path.Combine(filesDirectory, "Basalt.WindowsDesktop.targets");
        if (!NeedsRetargeting(path, reference.SourceRoot))
            return WithNativeDiagnostics(available);

        var props = Path.Combine(filesDirectory, "Basalt.WindowsDesktop.props");
        var retarget = Path.Combine(filesDirectory, "Basalt.WindowsDesktop.Retarget.targets");
        // The build imports these companion targets after the initial retargeting imports.
        var requiredFiles = new[] { props, retarget, targets,
            Path.Combine(filesDirectory, "Basalt.WindowsDesktop.Late.targets"),
            Path.Combine(filesDirectory, "Basalt.WindowsDesktop.References.targets") };
        var missingFile = requiredFiles.FirstOrDefault(file => !File.Exists(file));
        if (missingFile is not null) return available with { MissingCompatibilityFile = missingFile };

        if (!reference.IsAvailable)
            return WithNativeDiagnostics(available with { SourcesMissing = true });

        properties["DirectoryBuildPropsPath"] = props;
        properties["BeforeMicrosoftNETSdkTargets"] = retarget;
        properties["CustomAfterMicrosoftCommonTargets"] = targets;
        if (reference.UsesSources)
        {
            properties["BasaltSourceRoot"] = reference.SourceRoot!;
        }
        else
        {
            // The targets file emits a PackageReference of this version.
            properties["BasaltWinFormsVersion"] = reference.Packages!.Version;
            properties["BasaltWinFormsCacheKey"] = reference.Packages.CacheKey();
            properties["RestoreAdditionalProjectSources"] = reference.Packages.Source;
        }
        return available;

        WindowsDesktopRetargeting WithNativeDiagnostics(WindowsDesktopRetargeting result)
        {
            if (!declarations.HasPotentialNativeRequirements) return result;
            if (!File.Exists(targets)) return result with { MissingCompatibilityFile = targets };

            properties["CustomAfterMicrosoftCommonTargets"] = targets;
            properties["_BasaltStandaloneNativeDiagnostics"] = "true";
            return result;
        }
    }

    /// <summary>
    /// Whether a project in the build graph references the Basalt.WinForms
    /// package, judged on the project XML.
    /// </summary>
    private static bool UsesWinFormsPackage(string path)
    {
        var visited = new HashSet<string>(PathComparison.Comparer);
        return ProjectsOf(path).Any(project => UsesWinFormsPackage(project, visited));
    }

    private static bool UsesWinFormsPackage(string projectPath, HashSet<string> visited)
    {
        if (!projectPath.EndsWith("proj", StringComparison.OrdinalIgnoreCase)
            || !visited.Add(projectPath) || !File.Exists(projectPath))
            return false;

        XDocument project;
        try { project = XDocument.Load(projectPath); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            return false;
        }

        var root = project.Root;
        if (root is null) return false;

        return UsesPackageInProject(root)
            || HasMatchingImports(projectPath, root, UsesPackageInProject, UsesPackageInProject);

        // MSBuild resolves an item Include relative to its project even when an import declares it.
        bool UsesPackageInProject(XElement projectContent) =>
            HasWinFormsPackageReference(projectContent)
            || ReferencedProjects(projectPath, projectContent).Any(reference => UsesWinFormsPackage(reference, visited));
    }

    private static bool HasWinFormsPackageReference(XElement root)
    {
        var references = root.Descendants()
            .Where(element => element.Name.LocalName == "PackageReference");
        return references.Any(reference => string.Equals(
                (string?)reference.Attribute("Include") ?? (string?)reference.Attribute("Update"),
                BasaltWinFormsPackages.PackageId, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Properties as <c>-p:Name=Value</c> arguments for the dotnet CLI.
    /// The command line unescapes MSBuild escapes, so <c>%</c>, <c>;</c> and
    /// <c>,</c> in a value (a path may hold any of them) are escaped.
    /// </summary>
    public static IReadOnlyList<string> ToArguments(IReadOnlyDictionary<string, string> properties) =>
        [.. properties.Select(p => $"-p:{p.Key}={Escape(p.Value)}")];

    /// <summary>Selects the portable framework of the build output for dotnet run.</summary>
    public static async Task<IReadOnlyList<string>> WithBuiltFrameworkAsync(
        IReadOnlyList<string> compatibilityArguments, string assemblyPath)
    {
        if (!compatibilityArguments.Any(argument =>
            argument.StartsWith("-p:BeforeMicrosoftNETSdkTargets=", StringComparison.Ordinal)))
            return compatibilityArguments;

        var framework = await ReadBuiltFrameworkAsync(assemblyPath).ConfigureAwait(false)
            ?? Path.GetFileName(Path.GetDirectoryName(assemblyPath));
        if (framework is not ("net10.0" or "net11.0"))
            return compatibilityArguments;

        return [.. compatibilityArguments, "--framework", framework];
    }

    internal static async Task<string?> ReadBuiltFrameworkAsync(string assemblyPath)
    {
        try
        {
            var runtimeConfig = Path.ChangeExtension(assemblyPath, ".runtimeconfig.json");
            var json = await File.ReadAllTextAsync(runtimeConfig).ConfigureAwait(false);
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("runtimeOptions", out var options)
                && options.ValueKind == JsonValueKind.Object
                && options.TryGetProperty("tfm", out var framework)
                && framework.ValueKind == JsonValueKind.String)
                return framework.GetString();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            // Older or incomplete build outputs may still name the TFM in their directory.
        }

        return null;
    }

    /// <summary>
    /// True when the solution or project at <paramref name="path"/> has a project
    /// that needs the retargeting, judged on project and imported XML (so the
    /// answer does not depend on the operating system).
    /// </summary>
    public static bool NeedsRetargeting(string path) => NeedsRetargeting(path, sourceRoot: null);

    private static bool NeedsRetargeting(string path, string? sourceRoot)
    {
        var visited = new HashSet<string>(PathComparison.Comparer);
        foreach (var project in ProjectsOf(path))
            if (IsWindowsDesktop(project, sourceRoot, visited)) return true;
        return false;
    }

    /// <summary>The projects a solution lists, or the project itself.</summary>
    private static IEnumerable<string> ProjectsOf(string path)
    {
        var full = Path.GetFullPath(path);
        var extension = Path.GetExtension(full);
        if (extension.Equals(".sln", StringComparison.OrdinalIgnoreCase)) return SolutionProjects(full);
        if (extension.Equals(".slnx", StringComparison.OrdinalIgnoreCase)) return SlnxProjects(full);
        return [full];
    }

    private static IEnumerable<string> SolutionProjects(string solution)
    {
        string text;
        try { text = File.ReadAllText(solution); }
        catch (IOException) { yield break; }
        catch (UnauthorizedAccessException) { yield break; }

        var directory = Path.GetDirectoryName(solution)!;
        foreach (Match match in SolutionProjectLine().Matches(text))
            yield return Resolve(directory, match.Groups["path"].Value);
    }

    private static IEnumerable<string> SlnxProjects(string solution)
    {
        XDocument document;
        try { document = XDocument.Load(solution); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            yield break;
        }

        var directory = Path.GetDirectoryName(solution)!;
        foreach (var project in document.Descendants().Where(e => e.Name.LocalName == "Project"))
        {
            var relative = (string?)project.Attribute("Path");
            if (!string.IsNullOrEmpty(relative)) yield return Resolve(directory, relative);
        }
    }

    // Solution files written on Windows use backslashes.
    private static string Resolve(string directory, string relative) =>
        Path.GetFullPath(Path.Combine(directory, relative.Replace('\\', Path.DirectorySeparatorChar)));

    /// <summary>
    /// Whether a project file uses Windows Forms, targets a <c>-windows</c>
    /// framework or uses the WindowsDesktop SDK, or references a project that does.
    /// Conditions are ignored: a Visual Studio project that mentions any of
    /// these in a configuration still cannot build here without the retargeting.
    /// </summary>
    private static bool IsWindowsDesktop(string projectPath, string? sourceRoot, HashSet<string> visited)
    {
        if (!projectPath.EndsWith("proj", StringComparison.OrdinalIgnoreCase)) return false;
        if (!visited.Add(projectPath) || !File.Exists(projectPath)) return false;
        if (IsUnder(projectPath, sourceRoot)) return false;

        XDocument project;
        try { project = XDocument.Load(projectPath); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            return false;
        }

        var root = project.Root;
        if (root is null) return false;

        return RequiresRetargeting(root)
            || HasMatchingImports(projectPath, root, RequiresRetargeting, RequiresDesktopDiagnostics);

        // Even a portable startup project needs the hooks when a referenced project targets Windows.
        bool RequiresRetargeting(XElement projectContent) =>
            HasWindowsDesktopSettings(projectContent) || ReferencesWindowsDesktop(projectContent);

        // Late WPF settings can be diagnosed at execution time, after framework evaluation.
        bool RequiresDesktopDiagnostics(XElement projectContent) =>
            projectContent.Descendants().Any(element =>
                IsEnabledProperty(element, "UseWPF") || IsEnabledProperty(element, "UseWindowsForms"))
            || ReferencesWindowsDesktop(projectContent);

        bool ReferencesWindowsDesktop(XElement projectContent) =>
            ReferencedProjects(projectPath, projectContent)
                .Any(reference => IsWindowsDesktop(reference, sourceRoot, visited));
    }

    private static IEnumerable<string> ReferencedProjects(string projectPath, XElement root)
    {
        var directory = Path.GetDirectoryName(projectPath)!;
        foreach (var reference in root.Descendants().Where(e => e.Name.LocalName == "ProjectReference"))
        {
            var include = (string?)reference.Attribute("Include");
            if (string.IsNullOrWhiteSpace(include)) continue;

            foreach (var item in include.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (item.Contains("$(", StringComparison.Ordinal)
                    || item.Contains("@(", StringComparison.Ordinal)
                    || item.Contains("%(", StringComparison.Ordinal)
                    || item.IndexOfAny(['*', '?']) >= 0)
                    continue;

                yield return Resolve(directory, item);
            }
        }
    }

    private static bool IsUnder(string path, string? root)
    {
        if (string.IsNullOrEmpty(root)) return false;
        var prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, PathComparison.Comparison);
    }

    /// <summary>
    /// MSBuild escaping. The percent sign goes first, or the escapes added for
    /// the other characters would be escaped again.
    /// </summary>
    internal static string Escape(string value) =>
        value.Replace("%", "%25", StringComparison.Ordinal)
            .Replace(";", "%3B", StringComparison.Ordinal)
            .Replace(",", "%2C", StringComparison.Ordinal);

    private static readonly IReadOnlyDictionary<string, string> Empty = new Dictionary<string, string>();

    [GeneratedRegex("""^\s*Project\("\{[^}]+\}"\)\s*=\s*"[^"]*"\s*,\s*"(?<path>[^"]+)"\s*,""", RegexOptions.Multiline)]
    private static partial Regex SolutionProjectLine();
}

/// <summary>
/// What the compatibility layer decided for a solution or project: the MSBuild
/// global properties to pass everywhere (empty when nothing is retargeted) and
/// whether the retargeting was needed but impossible.
/// </summary>
/// <param name="Properties">Properties for restore, build, clean, run, test and Roslyn.</param>
/// <param name="SourcesMissing">
/// A Windows desktop project is present, but neither the Basalt.Forms sources
/// nor the shipped Basalt.WinForms packages were found, so the build will fail
/// with NETSDK1100 unless the user sets <c>BASALT_FORMS_PATH</c>.
/// </param>
public sealed record WindowsDesktopRetargeting(
    IReadOnlyDictionary<string, string> Properties, bool SourcesMissing)
{
    public static WindowsDesktopRetargeting None { get; } =
        new(new Dictionary<string, string>(), SourcesMissing: false);

    /// <summary>Legacy Windows Forms projects requiring migration to SDK-style .NET.</summary>
    public IReadOnlyList<string> LegacyWindowsFormsProjects { get; init; } = [];

    /// <summary>Projects with direct, unconditional COM declarations on a portable host.</summary>
    public IReadOnlyList<string> ProjectsDeclaringComReferences { get; init; } = [];

    /// <summary>Projects with direct, unconditional UseWPF settings on a portable host.</summary>
    public IReadOnlyList<string> ProjectsDeclaringWpf { get; init; } = [];

    /// <summary>The first missing retargeting file for a project that requires it.</summary>
    public string? MissingCompatibilityFile { get; init; }

    /// <summary>The missing archive when the WinForms package feed contains only one of the paired packages.</summary>
    public string? MissingPackageArchive { get; init; }

    /// <summary>The properties as dotnet CLI arguments.</summary>
    public IReadOnlyList<string> Arguments => WindowsDesktopProjectCompatibility.ToArguments(Properties);
}

/// <summary>
/// How paths compare on this system: exactly on a case-sensitive file system
/// (Linux), ignoring case on the two whose default file systems do (Windows,
/// macOS). The MSBuild props file makes the same choice for the source-root test.
/// </summary>
internal static class PathComparison
{
    public static StringComparison Comparison { get; } =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    public static StringComparer Comparer { get; } =
        Comparison == StringComparison.OrdinalIgnoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
}
