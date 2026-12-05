using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Build.Framework;
using Microsoft.Build.Logging;

namespace Basalt.Workspace;

/// <summary>Describes why a project cannot provide a verified settings output.</summary>
public enum VisualBasicSettingsMetadataUnavailableReason
{
    None,
    NotOwned,
    Unsupported,
    Ambiguous,
    EvaluationFailed
}

/// <summary>A resolved output or an unavailable reason.</summary>
public sealed record VisualBasicSettingsMetadataResult(
    VisualBasicSettingsMetadataResolved? Resolved,
    VisualBasicSettingsMetadataUnavailableReason UnavailableReason);

/// <summary>Verified settings output paths and their evaluation provenance.</summary>
public sealed record VisualBasicSettingsMetadataResolved(
    string ProjectPath,
    string SettingsPath,
    string DesignerPath,
    string Configuration,
    string TargetFramework,
    string RootNamespace,
    string? AppConfigPath,
    ImmutableArray<string> CompilePaths,
    VisualBasicSettingsMetadataProvenance Provenance);

/// <summary>Identifies the evaluation that must be repeated before publication.</summary>
public sealed class VisualBasicSettingsMetadataProvenance
{
    internal VisualBasicSettingsMetadataProvenance(string projectPath, string settingsPath, string configuration,
        ImmutableDictionary<string, string> globalProperties, string fingerprint)
    {
        ProjectPath = projectPath;
        SettingsPath = settingsPath;
        Configuration = configuration;
        GlobalProperties = globalProperties;
        Fingerprint = fingerprint;
    }

    internal string ProjectPath { get; }
    internal string SettingsPath { get; }
    internal string Configuration { get; }
    internal ImmutableDictionary<string, string> GlobalProperties { get; }
    internal string Fingerprint { get; }
}

/// <summary>Resolves standard SDK settings outputs without executing project targets.</summary>
public static class VisualBasicSettingsMetadata
{
    private const string HelperProject = """
        <Project>
          <UsingTask TaskName="FindAppConfigFile" AssemblyFile="$(MSBuildToolsPath)/Microsoft.Build.Tasks.Core.dll" />
          <Target Name="ReadInputs">
            <ReadLinesFromFile File="$(PrimaryFile)"><Output TaskParameter="Lines" ItemName="Primary" /></ReadLinesFromFile>
            <ReadLinesFromFile File="$(SecondaryFile)"><Output TaskParameter="Lines" ItemName="Secondary" /></ReadLinesFromFile>
            <WriteLinesToFile File="$(PrimaryOutput)" Lines="@(Primary)" Overwrite="true" />
            <WriteLinesToFile File="$(SecondaryOutput)" Lines="@(Secondary)" Overwrite="true" />
          </Target>
          <Target Name="Select" DependsOnTargets="ReadInputs" Returns="@(Chosen)">
            <FindAppConfigFile PrimaryList="@(Primary)" SecondaryList="@(Secondary)" TargetPath="settings.config">
              <Output TaskParameter="AppConfigFile" ItemName="Chosen" />
            </FindAppConfigFile>
          </Target>
        </Project>
        """;

    /// <summary>Resolves a project using evaluation only and an isolated SDK task.</summary>
    public static Task<VisualBasicSettingsMetadataResult> ResolveAsync(
        string projectPath, string settingsPath, string configuration, CancellationToken cancellationToken = default) =>
        ResolveAsync(projectPath, settingsPath, configuration,
            ImmutableDictionary<string, string>.Empty.Add("Configuration", configuration), cancellationToken);

    /// <summary>Resolves using the global properties captured for the language-service workspace.</summary>
    public static async Task<VisualBasicSettingsMetadataResult> ResolveAsync(
        string projectPath, string settingsPath, string configuration,
        IReadOnlyDictionary<string, string> globalProperties, CancellationToken cancellationToken = default)
    {
        try
        {
            var capturedProperties = globalProperties.ToImmutableDictionary(StringComparer.OrdinalIgnoreCase);
            if (!SupportedGlobalProperties(capturedProperties, configuration))
                return Unavailable(VisualBasicSettingsMetadataUnavailableReason.Unsupported);
            return await ResolveCoreAsync(projectPath, settingsPath, configuration, capturedProperties, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return Unavailable(VisualBasicSettingsMetadataUnavailableReason.EvaluationFailed);
        }
    }

    /// <summary>Repeats the resolution and verifies its inputs have not changed.</summary>
    public static async Task<bool> RevalidateAsync(
        VisualBasicSettingsMetadataProvenance provenance, CancellationToken cancellationToken = default)
    {
        var current = await ResolveAsync(
            provenance.ProjectPath, provenance.SettingsPath, provenance.Configuration, provenance.GlobalProperties, cancellationToken).ConfigureAwait(false);
        return current.Resolved?.Provenance.Fingerprint == provenance.Fingerprint;
    }

    private static async Task<VisualBasicSettingsMetadataResult> ResolveCoreAsync(
        string projectPath, string settingsPath, string configuration, ImmutableDictionary<string, string> globalProperties,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(configuration)
            || configuration.Any(character => !(char.IsLetterOrDigit(character) || character is ' ' or '_' or '-' or '.')))
            return Unavailable(VisualBasicSettingsMetadataUnavailableReason.Unsupported);

        projectPath = Path.GetFullPath(projectPath);
        var originalSettingsPath = Path.GetFullPath(settingsPath);
        settingsPath = PathIdentity.Canonical(originalSettingsPath);
        var projectDirectory = Path.GetDirectoryName(projectPath)!;
        if (!File.Exists(projectPath) || !File.Exists(settingsPath))
            return Unavailable(VisualBasicSettingsMetadataUnavailableReason.EvaluationFailed);
        var projectXml = XDocument.Load(projectPath, LoadOptions.None);
        if (!SupportedProjectExpressions(projectXml)
            || projectXml.Descendants().Any(element => string.Equals(element.Parent?.Name.LocalName, "ItemGroup", StringComparison.OrdinalIgnoreCase)
                && element.Name.LocalName is "ProjectReference" or "PackageReference"))
            return Unavailable(VisualBasicSettingsMetadataUnavailableReason.Unsupported);

        var tempDirectory = Path.Combine(Path.GetTempPath(), "basalt-settings-metadata-" + Guid.NewGuid().ToString("N"));
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(tempDirectory);
        else
            Directory.CreateDirectory(tempDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            return await EvaluateAsync(projectPath, settingsPath, originalSettingsPath, configuration, globalProperties, projectDirectory, tempDirectory, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            try { Directory.Delete(tempDirectory, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task<VisualBasicSettingsMetadataResult> EvaluateAsync(
        string projectPath, string settingsPath, string originalSettingsPath, string configuration,
        ImmutableDictionary<string, string> globalProperties, string projectDirectory,
        string tempDirectory, CancellationToken cancellationToken)
    {
        var binlog = Path.Combine(tempDirectory, "evaluation.binlog");
        var arguments = new[]
        {
            "msbuild", projectPath, "-noAutoResponse", "-verbosity:quiet",
            "-getProperty:AppConfig,RootNamespace,Configuration,TargetFramework,TargetFrameworks,MSBuildToolsPath,MSBuildVersion,MSBuildSDKsPath,NETCoreSdkVersion,UsingMicrosoftNETSdk",
            "-getItem:None,Content,Compile,EmbeddedResource,AppConfigWithTargetPath,ProjectReference,PackageReference,Reference,Analyzer,AdditionalFiles",
            "-binaryLogger:" + binlog + ";ProjectImports=None;OmitInitialInfo"
        };
        var propertyArguments = globalProperties.Select(property =>
            "-property:" + property.Key + "=" + WindowsDesktopProjectCompatibility.Escape(property.Value));
        var evaluationText = await RunAsync(projectDirectory, arguments.Concat(propertyArguments).ToArray(), cancellationToken)
            .ConfigureAwait(false);
        using var evaluation = JsonDocument.Parse(evaluationText);
        var root = evaluation.RootElement;
        var properties = root.GetProperty("Properties");
        var items = root.GetProperty("Items");
        string Property(string name) => properties.GetProperty(name).GetString() ?? "";
        if (!string.Equals(Property("Configuration"), configuration, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(Property("UsingMicrosoftNETSdk"), "true", StringComparison.OrdinalIgnoreCase)
            || Property("TargetFramework").Length == 0 || Property("TargetFrameworks").Length != 0
            || Property("AppConfig").Length != 0
            || items.GetProperty("AppConfigWithTargetPath").GetArrayLength() != 0
            || items.GetProperty("ProjectReference").GetArrayLength() != 0
            || items.GetProperty("PackageReference").GetArrayLength() != 0
            || items.GetProperty("Reference").EnumerateArray().Any(reference =>
                !string.Equals(ItemValue(reference, "Private"), "false", StringComparison.OrdinalIgnoreCase))
            || HasUnsupportedCopiedConfiguration(items))
            return Unavailable(VisualBasicSettingsMetadataUnavailableReason.Unsupported);

        var toolsPath = PathIdentity.Canonical(Property("MSBuildToolsPath"));
        if (HasUnsupportedCompilerInputs(items, toolsPath))
            return Unavailable(VisualBasicSettingsMetadataUnavailableReason.Unsupported);
        if (!string.Equals(Path.GetFileName(toolsPath), Property("NETCoreSdkVersion"), StringComparison.Ordinal))
            return Unavailable(VisualBasicSettingsMetadataUnavailableReason.Unsupported);
        MsBuildEnvironment.EnsureInitialized();
        var imports = ReadImports(binlog, cancellationToken);
        if (imports.Count == 0)
            return Unavailable(VisualBasicSettingsMetadataUnavailableReason.EvaluationFailed);
        var physicalProjectPath = PathIdentity.Canonical(projectPath);
        imports.Add(physicalProjectPath);
        var sourceFingerprint = await AuditAndFingerprintAsync(imports, physicalProjectPath, toolsPath, cancellationToken).ConfigureAwait(false);
        if (sourceFingerprint is null)
            return Unavailable(VisualBasicSettingsMetadataUnavailableReason.Unsupported);

        var candidates = items.GetProperty("None").EnumerateArray()
            .Concat(items.GetProperty("EmbeddedResource").EnumerateArray())
            .Where(item => SameItem(item, settingsPath)).ToArray();
        if (candidates.Length == 0)
            return Unavailable(VisualBasicSettingsMetadataUnavailableReason.NotOwned);
        if (candidates.Length != 1)
            return Unavailable(VisualBasicSettingsMetadataUnavailableReason.Ambiguous);
        var settings = candidates[0];
        var generator = ItemValue(settings, "Generator");
        var lastOutput = ItemValue(settings, "LastGenOutput");
        var toolNamespace = ItemValue(settings, "CustomToolNamespace");
        if (!string.Equals(generator, "SettingsSingleFileGenerator", StringComparison.Ordinal)
            || (toolNamespace.Length != 0 && toolNamespace != "My")
            || Path.GetFileName(Path.GetDirectoryName(settingsPath)) != "My Project"
            || lastOutput.Length == 0 || Path.GetFileName(lastOutput) != lastOutput)
            return Unavailable(VisualBasicSettingsMetadataUnavailableReason.Unsupported);

        var designerPath = PathIdentity.Canonical(Path.Combine(Path.GetDirectoryName(settingsPath)!, lastOutput));
        if (!IsContained(projectDirectory, settingsPath) || !IsContained(projectDirectory, designerPath)
            || !File.Exists(designerPath))
            return Unavailable(VisualBasicSettingsMetadataUnavailableReason.Unsupported);
        var compilePaths = items.GetProperty("Compile").EnumerateArray()
            .Select(item => PathIdentity.Canonical(ItemValue(item, "FullPath")))
            .ToImmutableArray();
        var compiled = compilePaths.Count(path => string.Equals(path, designerPath, StringComparison.Ordinal));
        if (compiled != 1)
            return Unavailable(VisualBasicSettingsMetadataUnavailableReason.Unsupported);

        var primary = ItemIdentities(items.GetProperty("None"));
        var secondary = ItemIdentities(items.GetProperty("Content"));
        if (primary is null || secondary is null)
            return Unavailable(VisualBasicSettingsMetadataUnavailableReason.Unsupported);
        var selected = await SelectAppConfigAsync(projectDirectory, tempDirectory, primary, secondary, properties, cancellationToken)
            .ConfigureAwait(false);
        if (!selected.Success)
            return Unavailable(VisualBasicSettingsMetadataUnavailableReason.Unsupported);
        string? appConfigPath = null;
        if (selected.Identity is not null)
        {
            appConfigPath = PathIdentity.Canonical(Path.GetFullPath(selected.Identity, projectDirectory));
            if (!IsContained(projectDirectory, appConfigPath) || !File.Exists(appConfigPath))
                return Unavailable(VisualBasicSettingsMetadataUnavailableReason.Unsupported);
        }

        var fingerprint = await FingerprintAsync(
            NormalizeEvaluation(evaluationText) + sourceFingerprint + selected.Identity + JsonSerializer.Serialize(compilePaths), [settingsPath, designerPath, .. appConfigPath is null ? Array.Empty<string>() : new[] { appConfigPath }], cancellationToken)
            .ConfigureAwait(false);
        var provenance = new VisualBasicSettingsMetadataProvenance(projectPath, originalSettingsPath, configuration, globalProperties, fingerprint);
        var resolved = new VisualBasicSettingsMetadataResolved(
            projectPath, settingsPath, designerPath, configuration, Property("TargetFramework"), Property("RootNamespace"), appConfigPath, compilePaths, provenance);
        return new VisualBasicSettingsMetadataResult(resolved, VisualBasicSettingsMetadataUnavailableReason.None);
    }

    private static bool HasUnsupportedCompilerInputs(JsonElement items, string toolsPath)
    {
        foreach (var name in new[] { "Analyzer", "AdditionalFiles" })
        {
            foreach (var item in items.GetProperty(name).EnumerateArray())
            {
                var path = ItemValue(item, "FullPath");
                var definingProject = ItemValue(item, "DefiningProjectFullPath");
                if (path.Length == 0 || definingProject.Length == 0)
                    return true;
                if (!IsContained(toolsPath, PathIdentity.Canonical(path))
                    || !IsContained(toolsPath, PathIdentity.Canonical(definingProject)))
                    return true;
            }
        }
        return false;
    }

    private static bool HasUnsupportedCopiedConfiguration(JsonElement items)
    {
        foreach (var name in new[] { "None", "Content", "Compile", "EmbeddedResource" })
        {
            foreach (var item in items.GetProperty(name).EnumerateArray())
            {
                var output = ItemValue(item, "CopyToOutputDirectory");
                var publish = ItemValue(item, "CopyToPublishDirectory");
                if (!SupportedCopyMode(output) || !SupportedCopyMode(publish))
                    return true;
                if (!Copies(output) && !Copies(publish))
                    continue;

                var identity = ItemValue(item, "Identity");
                var target = ItemValue(item, "TargetPath");
                var link = ItemValue(item, "Link");
                if (!CertainCopyPath(identity, required: true)
                    || !CertainCopyPath(target, required: false)
                    || !CertainCopyPath(link, required: false)
                    || IsConfigurationPath(identity) || IsConfigurationPath(target) || IsConfigurationPath(link))
                    return true;
            }
        }
        return false;
    }

    private static bool SupportedCopyMode(string value) => value.Length == 0
        || value.Equals("Never", StringComparison.OrdinalIgnoreCase)
        || value.Equals("Always", StringComparison.OrdinalIgnoreCase)
        || value.Equals("PreserveNewest", StringComparison.OrdinalIgnoreCase)
        || value.Equals("IfDifferent", StringComparison.OrdinalIgnoreCase);

    private static bool Copies(string value) => value.Length != 0
        && !value.Equals("Never", StringComparison.OrdinalIgnoreCase);

    private static bool CertainCopyPath(string path, bool required)
    {
        if (path.Length == 0)
            return !required;
        if (!TryDecodeEscapes(path, out var decoded))
            return false;
        return decoded == decoded.Trim() && decoded.IndexOfAny(['\r', '\n', '\0', '*', '?']) < 0
            && !decoded.Contains("$(", StringComparison.Ordinal)
            && !decoded.Contains("@(", StringComparison.Ordinal)
            && !decoded.Contains("%(", StringComparison.Ordinal);
    }

    private static bool IsConfigurationPath(string path) =>
        !TryDecodeEscapes(path, out var decoded) || decoded.EndsWith(".config", StringComparison.OrdinalIgnoreCase);

    private static bool TryDecodeEscapes(string value, out string decoded)
    {
        for (var pass = 0; pass < 16; pass++)
        {
            decoded = Uri.UnescapeDataString(value);
            if (decoded == value)
                return true;
            value = decoded;
        }
        decoded = "";
        return false;
    }

    private static bool SupportedGlobalProperties(ImmutableDictionary<string, string> properties, string configuration)
    {
        if (!properties.TryGetValue("Configuration", out var actualConfiguration)
            || !string.Equals(actualConfiguration, configuration, StringComparison.Ordinal))
            return false;
        var supported = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Configuration", "RestoreAdditionalProjectSources", "DirectoryBuildPropsPath",
            "BeforeMicrosoftNETSdkTargets", "CustomAfterMicrosoftCommonTargets", "BasaltSourceRoot", "BasaltWinFormsVersion"
        };
        return properties.All(property => supported.Contains(property.Key)
            && property.Value is not null && property.Value.IndexOfAny(['\r', '\n', '\0']) < 0);
    }

    private static string NormalizeEvaluation(string evaluationText)
    {
        var document = JsonNode.Parse(evaluationText)!;
        foreach (var group in document["Items"]!.AsObject())
        {
            foreach (var item in group.Value!.AsArray())
                item!.AsObject().Remove("AccessedTime");
        }
        return document.ToJsonString();
    }

    private static async Task<(bool Success, string? Identity)> SelectAppConfigAsync(
        string projectDirectory, string tempDirectory, string[] primary, string[] secondary,
        JsonElement properties, CancellationToken cancellationToken)
    {
        var helper = Path.Combine(tempDirectory, "selector.proj");
        var primaryFile = Path.Combine(tempDirectory, "primary.txt");
        var secondaryFile = Path.Combine(tempDirectory, "secondary.txt");
        var primaryOutput = Path.Combine(tempDirectory, "primary-roundtrip.txt");
        var secondaryOutput = Path.Combine(tempDirectory, "secondary-roundtrip.txt");
        await File.WriteAllTextAsync(helper, HelperProject, cancellationToken).ConfigureAwait(false);
        await File.WriteAllLinesAsync(primaryFile, primary, cancellationToken).ConfigureAwait(false);
        await File.WriteAllLinesAsync(secondaryFile, secondary, cancellationToken).ConfigureAwait(false);
        await File.WriteAllTextAsync(primaryOutput, "", cancellationToken).ConfigureAwait(false);
        await File.WriteAllTextAsync(secondaryOutput, "", cancellationToken).ConfigureAwait(false);
        var arguments = new[]
        {
            "msbuild", helper, "-noAutoResponse", "-verbosity:quiet",
            "-getProperty:MSBuildToolsPath,MSBuildVersion,MSBuildSDKsPath",
            "-getTargetResult:Select",
            "-property:PrimaryFile=" + primaryFile, "-property:SecondaryFile=" + secondaryFile,
            "-property:PrimaryOutput=" + primaryOutput, "-property:SecondaryOutput=" + secondaryOutput
        };
        var output = await RunAsync(projectDirectory, arguments, cancellationToken).ConfigureAwait(false);
        using var parsed = JsonDocument.Parse(output);
        var helperProperties = parsed.RootElement.GetProperty("Properties");
        foreach (var name in new[] { "MSBuildToolsPath", "MSBuildVersion", "MSBuildSDKsPath" })
        {
            if (helperProperties.GetProperty(name).GetString() != properties.GetProperty(name).GetString())
                return (false, null);
        }
        var results = parsed.RootElement.GetProperty("TargetResults");
        string[] ResultItems(string name) => results.GetProperty(name).GetProperty("Items").EnumerateArray()
            .Select(item => item.GetProperty("Identity").GetString() ?? "").ToArray();
        var primaryRoundtrip = await File.ReadAllLinesAsync(primaryOutput, cancellationToken).ConfigureAwait(false);
        var secondaryRoundtrip = await File.ReadAllLinesAsync(secondaryOutput, cancellationToken).ConfigureAwait(false);
        if (!primary.SequenceEqual(primaryRoundtrip, StringComparer.Ordinal)
            || !secondary.SequenceEqual(secondaryRoundtrip, StringComparer.Ordinal))
            return (false, null);
        var selected = ResultItems("Select");
        if (selected.Length > 1 || (selected.Length == 1 && !primary.Contains(selected[0], StringComparer.Ordinal)
            && !secondary.Contains(selected[0], StringComparer.Ordinal)))
            return (false, null);
        return (true, selected.SingleOrDefault());
    }

    private static string[]? ItemIdentities(JsonElement items)
    {
        var identities = new List<string>();
        foreach (var item in items.EnumerateArray())
        {
            var identity = ItemValue(item, "Identity");
            if (identity.Length == 0 || identity != identity.Trim() || identity.IndexOfAny(['\r', '\n', '\0']) >= 0)
                return null;
            identities.Add(identity);
        }
        return identities.ToArray();
    }

    private static bool SameItem(JsonElement item, string path) =>
        string.Equals(PathIdentity.Canonical(ItemValue(item, "FullPath")), path, StringComparison.Ordinal);

    private static string ItemValue(JsonElement item, string name) =>
        item.TryGetProperty(name, out var property) ? property.GetString() ?? "" : "";

    private static bool IsContained(string directory, string path)
    {
        var canonicalDirectory = PathIdentity.Canonical(directory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return path.StartsWith(canonicalDirectory, StringComparison.Ordinal);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static List<string> ReadImports(string binlog, CancellationToken cancellationToken)
    {
        var paths = new List<string>();
        var droppedRecordCount = 0;
        var replay = ForwardCompatibleBuildLog.CreateReplay(onDroppedRecord: () => droppedRecordCount++);
        replay.AnyEventRaised += (_, entry) =>
        {
            if (entry is ProjectImportedEventArgs imported && !imported.ImportIgnored
                && !string.IsNullOrEmpty(imported.ImportedProjectFile))
                paths.Add(PathIdentity.Canonical(imported.ImportedProjectFile));
        };
        replay.Replay(binlog, cancellationToken);

        // The import list feeds the audit of what the project pulls in, so it
        // must be complete: a dropped record could have been an import. No
        // imports makes the caller report that the evaluation failed.
        if (droppedRecordCount > 0) return [];

        return paths;
    }

    private static async Task<string?> AuditAndFingerprintAsync(
        List<string> imports, string projectPath, string toolsPath, CancellationToken cancellationToken)
    {
        var sdkDirectory = Path.GetDirectoryName(toolsPath);
        var dotnetRoot = sdkDirectory is not null && Path.GetFileName(sdkDirectory) == "sdk"
            ? Path.GetDirectoryName(sdkDirectory)
            : null;
        if (dotnetRoot is null)
            return null;
        var manifestRoot = PathIdentity.Canonical(Path.Combine(dotnetRoot, "sdk-manifests"));
        if (!IsContained(dotnetRoot, manifestRoot))
            return null;
        var paths = imports.Distinct(StringComparer.Ordinal).OrderBy(path => path, StringComparer.Ordinal).ToArray();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var path in paths)
        {
            var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
            hash.AppendData(Encoding.UTF8.GetBytes(path));
            hash.AppendData(bytes);
            var manifestName = Path.GetFileName(path);
            var installedManifest = IsContained(manifestRoot, path)
                && (manifestName == "WorkloadManifest.targets" || manifestName == "WorkloadManifest.props");
            if (path != projectPath && (IsContained(toolsPath, path) || installedManifest))
                continue;
            using var stream = new MemoryStream(bytes);
            var xml = XDocument.Load(stream, LoadOptions.None);
            var project = xml.Root;
            if (project is null || project.Name.LocalName != "Project" || project.Attribute("InitialTargets") is not null)
                return null;
            if (path == projectPath && (string?)project.Attribute("Sdk") != "Microsoft.NET.Sdk")
                return null;
            if (!SupportedProjectExpressions(xml))
                return null;
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static bool SupportedProjectExpressions(XDocument xml)
    {
        var hostProperties = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "DesignTimeBuild", "BuildingInsideVisualStudio", "BuildingProject", "SkipCompilerExecution",
            "ProvideCommandLineArgs", "BuildProjectReferences", "IsCrossTargetingBuild", "VisualStudioVersion",
            "UseHostCompilerIfAvailable", "GenerateFullPaths", "UseSharedCompilation"
        };
        var itemNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "None", "Content", "Compile", "EmbeddedResource", "Reference", "FrameworkReference",
            "ProjectReference", "PackageReference", "Analyzer", "AdditionalFiles"
        };
        foreach (var element in xml.Descendants())
        {
            var name = element.Name.LocalName;
            if (name.Equals("Target", StringComparison.OrdinalIgnoreCase)
                || name.Equals("UsingTask", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Sdk", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith("DependsOn", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("CustomBefore", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("CustomAfter", StringComparison.OrdinalIgnoreCase)
                || (string.Equals(element.Parent?.Name.LocalName, "PropertyGroup", StringComparison.OrdinalIgnoreCase) && hostProperties.Contains(name))
                || (string.Equals(element.Parent?.Name.LocalName, "ItemGroup", StringComparison.OrdinalIgnoreCase) && !itemNames.Contains(name)))
                return false;
            if (!SupportedExpression(element.Value))
                return false;
            foreach (var attribute in element.Attributes().Where(attribute => !attribute.IsNamespaceDeclaration))
            {
                if (!SupportedExpression(attribute.Value))
                    return false;
                if (attribute.Name.LocalName.Equals("Condition", StringComparison.OrdinalIgnoreCase) && !SupportedCondition(attribute.Value))
                    return false;
            }
        }
        return true;
    }

    private static bool SupportedExpression(string value)
    {
        if (!TryDecodeEscapes(value, out var decoded))
            return false;
        value = decoded;
        if (value.Contains("@(", StringComparison.Ordinal) || value.Contains("%(", StringComparison.Ordinal))
            return false;
        var supported = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Configuration", "Platform", "TargetFramework", "RootNamespace", "MSBuildProjectDirectory",
            "MSBuildProjectName", "MSBuildThisFileDirectory", "BasaltSourceRoot"
        };
        for (var index = 0; index < value.Length; index++)
        {
            if (value[index] != '$')
                continue;
            if (index + 2 >= value.Length || value[index + 1] != '(')
                return false;
            var end = value.IndexOf(')', index + 2);
            if (end < 0 || !supported.Contains(value[(index + 2)..end]))
                return false;
            index = end;
        }
        return true;
    }

    private static bool SupportedCondition(string condition) => Regex.IsMatch(
        condition,
        "^(?:\\s+|'[^']*'|\"[^\"]*\"|==|!=|\\(|\\)|!|[Aa][Nn][Dd]|[Oo][Rr]|[Ee][Xx][Ii][Ss][Tt][Ss])*$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static async Task<string> FingerprintAsync(string content, string[] files, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(content));
        foreach (var path in files)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(path));
            hash.AppendData(await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false));
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static async Task<string> RunAsync(string directory, string[] arguments, CancellationToken cancellationToken)
    {
        var start = DotnetProcess.CreateStartInfo(directory);
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException();
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var errors = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            await errors.ConfigureAwait(false);
            if (process.ExitCode != 0)
                throw new InvalidOperationException();
            return await output.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    private static VisualBasicSettingsMetadataResult Unavailable(VisualBasicSettingsMetadataUnavailableReason reason) =>
        new(null, reason);
}
