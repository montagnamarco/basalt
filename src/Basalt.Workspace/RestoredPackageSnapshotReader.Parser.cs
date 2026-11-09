using System.Collections.Immutable;
using System.Text.Json;

namespace Basalt.Workspace;

public static partial class RestoredPackageSnapshotReader
{
    // The view formats dependency labels on selection, so both parsed indices and emitted records need limits.
    private const int MaximumSnapshotRecords = 100_000;
    private const int MaximumLibraryEntries = 100_000;
    private const int MaximumTargets = 256;
    private const int MaximumFrameworks = 256;
    private const int MaximumTargetEntries = 4096;
    private const int MaximumFrameworkDependencies = 4096;
    private const int MaximumObjectProperties = 4096;
    private const int MaximumPackageDependencies = 512;
    private const int MaximumDisplayValueLength = 256;

    private static RestoredPackageSnapshotResult ParseSnapshot(
        JsonElement root, string requestedProjectPath, string projectPath, string assetsPath, CancellationToken cancellationToken)
    {
        if (!TryProperty(root, "version", out var versionValue)
            || versionValue.ValueKind != JsonValueKind.Number
            || !versionValue.TryGetInt32(out var version) || version is not (3 or 4)
            || !TryObject(root, "targets", out var targets)
            || !TryObject(root, "libraries", out var libraries)
            || !TryObject(root, "project", out var project)
            || !TryObject(project, "restore", out var restore)
            || !TryString(restore, "projectPath", out var owner) || !Path.IsPathFullyQualified(owner))
            return Unavailable(RestoredPackageSnapshotUnavailableReason.Unsupported);
        if (!string.Equals(owner, projectPath, StringComparison.Ordinal)
            && !string.Equals(owner, requestedProjectPath, StringComparison.Ordinal))
            return Unavailable(RestoredPackageSnapshotUnavailableReason.NotOwned);
        if (!TryLibraries(libraries, cancellationToken, out var packageLibraries))
            return Unavailable(RestoredPackageSnapshotUnavailableReason.Unsupported);
        if (!OptionalObject(project, "frameworks", out var frameworks))
            return Unavailable(RestoredPackageSnapshotUnavailableReason.Unsupported);

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var parsedTargets = ImmutableArray.CreateBuilder<RestoredPackageTarget>();
        var targetCount = 0;
        var remainingRecords = MaximumSnapshotRecords;
        var classificationCache = new Dictionary<string, Dictionary<string, RestoredPackageKind>?>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in targets.EnumerateObject())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++targetCount > MaximumTargets) return Unavailable(RestoredPackageSnapshotUnavailableReason.Unsupported);
            if (!names.Add(target.Name) || target.Value.ValueKind != JsonValueKind.Object
                || !ValidTargetName(target.Name))
                return Unavailable(RestoredPackageSnapshotUnavailableReason.Unsupported);
            var frameworkName = target.Name.Split('/')[0];
            if (!classificationCache.TryGetValue(frameworkName, out var classifications))
            {
                var framework = FindFramework(frameworks, frameworkName, version, cancellationToken);
                classifications = Classifications(framework, cancellationToken);
                classificationCache.Add(frameworkName, classifications);
            }
            if (!TryPackages(target.Value, packageLibraries, classifications, cancellationToken, ref remainingRecords, out var packages))
                return Unavailable(RestoredPackageSnapshotUnavailableReason.Unsupported);
            parsedTargets.Add(new RestoredPackageTarget(target.Name, packages));
        }
        return new RestoredPackageSnapshotResult(
            new RestoredPackageSnapshot(projectPath, assetsPath, parsedTargets.ToImmutable()),
            RestoredPackageSnapshotUnavailableReason.None);
    }

    private static bool TryLibraries(JsonElement libraries, CancellationToken cancellationToken, out HashSet<string> packages)
    {
        packages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var libraryCount = 0;
        foreach (var library in libraries.EnumerateObject())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++libraryCount > MaximumLibraryEntries || !names.Add(library.Name) || library.Value.ValueKind != JsonValueKind.Object
                || !TryString(library.Value, "type", out var type)) return false;
            if (!type.Equals("package", StringComparison.OrdinalIgnoreCase)) continue;
            if (!TryIdentity(library.Name, out _, out _)) return false;
            packages.Add(library.Name);
        }
        return true;
    }

    private static bool TryPackages(
        JsonElement target, HashSet<string> libraries, Dictionary<string, RestoredPackageKind>? classifications,
        CancellationToken cancellationToken, ref int remainingRecords, out ImmutableArray<RestoredPackage> packages)
    {
        packages = [];
        var entries = new List<(string Id, string Version, JsonElement Metadata)>();
        var entryCount = 0;
        var versions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in target.EnumerateObject())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++entryCount > MaximumTargetEntries || !names.Add(entry.Name) || entry.Value.ValueKind != JsonValueKind.Object
                || !TryString(entry.Value, "type", out var type)) return false;
            if (!type.Equals("package", StringComparison.OrdinalIgnoreCase)) continue;
            if (--remainingRecords < 0 || !TryIdentity(entry.Name, out var id, out var version) || !libraries.Contains(entry.Name)
                || !versions.TryAdd(id, version)) return false;
            entries.Add((id, version, entry.Value));
        }
        var result = ImmutableArray.CreateBuilder<RestoredPackage>();
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryDependencies(entry.Metadata, versions, cancellationToken, ref remainingRecords, out var dependencies)) return false;
            var kind = classifications is null ? RestoredPackageKind.Unknown
                : classifications.GetValueOrDefault(entry.Id, RestoredPackageKind.Transitive);
            result.Add(new RestoredPackage(entry.Id, entry.Version, kind, dependencies));
        }
        packages = result.ToImmutable();
        return true;
    }

    private static bool TryDependencies(
        JsonElement package, Dictionary<string, string> versions, CancellationToken cancellationToken,
        ref int remainingRecords, out ImmutableArray<RestoredPackageDependency> dependencies)
    {
        dependencies = [];
        if (!OptionalObject(package, "dependencies", out var values)) return false;
        if (values is null) return true;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = ImmutableArray.CreateBuilder<RestoredPackageDependency>();
        var dependencyCount = 0;
        foreach (var dependency in values.Value.EnumerateObject())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (--remainingRecords < 0 || ++dependencyCount > MaximumPackageDependencies || !SafeDependencyName(dependency.Name) || !names.Add(dependency.Name)
                || dependency.Value.ValueKind != JsonValueKind.String) return false;
            var requested = dependency.Value.GetString();
            if (!SafeVersion(requested, allowRange: true)) return false;
            versions.TryGetValue(dependency.Name, out var resolved);
            result.Add(new RestoredPackageDependency(dependency.Name, requested, resolved));
        }
        dependencies = result.ToImmutable();
        return true;
    }

    private static JsonElement? FindFramework(
        JsonElement? frameworks, string target, int version, CancellationToken cancellationToken)
    {
        if (frameworks is null) return null;
        JsonElement? exact = null;
        JsonElement? aliasMatch = null;
        var exactCount = 0;
        var aliasCount = 0;
        var conflictingAlias = false;
        var frameworkCount = 0;
        foreach (var framework in frameworks.Value.EnumerateObject())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++frameworkCount > MaximumFrameworks) return null;
            if (string.Equals(framework.Name, target, StringComparison.OrdinalIgnoreCase))
            {
                exactCount++;
                if (framework.Value.ValueKind == JsonValueKind.Object) exact = framework.Value;
            }
            if (version == 3 && framework.Value.ValueKind == JsonValueKind.Object
                && TryString(framework.Value, "targetAlias", out var alias)
                && string.Equals(alias, target, StringComparison.OrdinalIgnoreCase))
            {
                aliasCount++;
                if (!string.Equals(framework.Name, target, StringComparison.OrdinalIgnoreCase))
                    conflictingAlias = true;
                aliasMatch = framework.Value;
            }
        }
        if (exactCount != 0) return exactCount == 1 && !conflictingAlias ? exact : null;
        return aliasCount == 1 ? aliasMatch : null;
    }

    private static Dictionary<string, RestoredPackageKind>? Classifications(
        JsonElement? framework, CancellationToken cancellationToken)
    {
        if (framework is null || !OptionalObject(framework.Value, "dependencies", out var dependencies)) return null;
        var result = new Dictionary<string, RestoredPackageKind>(StringComparer.OrdinalIgnoreCase);
        if (dependencies is null) return result;
        var dependencyCount = 0;
        foreach (var dependency in dependencies.Value.EnumerateObject())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++dependencyCount > MaximumFrameworkDependencies) return null;
            var kind = DependencyKind(dependency.Value);
            if (!result.TryAdd(dependency.Name, kind)) result[dependency.Name] = RestoredPackageKind.Unknown;
        }
        return result;
    }

    private static RestoredPackageKind DependencyKind(JsonElement dependency)
    {
        if (dependency.ValueKind != JsonValueKind.Object
            || !TryString(dependency, "target", out var target)
            || !target.Equals("Package", StringComparison.OrdinalIgnoreCase)) return RestoredPackageKind.Unknown;
        var automaticProperties = dependency.EnumerateObject()
            .Where(property => property.NameEquals("autoReferenced"))
            .Take(2)
            .ToArray();
        if (automaticProperties.Length == 0) return RestoredPackageKind.Direct;
        if (automaticProperties.Length != 1) return RestoredPackageKind.Unknown;
        var automatic = automaticProperties[0].Value;
        return automatic.ValueKind switch
        {
            JsonValueKind.True => RestoredPackageKind.Implicit,
            JsonValueKind.False => RestoredPackageKind.Direct,
            _ => RestoredPackageKind.Unknown
        };
    }

    private static bool ValidTargetName(string name)
    {
        var parts = name.Split('/');
        return parts.Length is 1 or 2 && parts.All(SafeTargetPart);
    }

    private static bool TryIdentity(string identity, out string id, out string version)
    {
        id = "";
        version = "";
        var separator = identity.IndexOf('/');
        if (separator <= 0 || separator != identity.LastIndexOf('/') || separator == identity.Length - 1) return false;
        id = identity[..separator];
        version = identity[(separator + 1)..];
        return SafeIdentifier(id) && SafeVersion(version, allowRange: false);
    }

    private static bool SafeIdentifier(string value) =>
        value.Length is > 0 and <= MaximumDisplayValueLength
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_');

    private static bool SafeDependencyName(string value) =>
        value.Length is > 0 and <= MaximumDisplayValueLength
        && value.All(character => char.IsLetterOrDigit(character) || character is '.' or '-' or '_' or ' ');

    private static bool SafeTargetPart(string value) =>
        value.Length is > 0 and <= MaximumDisplayValueLength
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_' or ',' or '=');

    private static bool SafeVersion(string? value, bool allowRange) =>
        value is { Length: > 0 and <= MaximumDisplayValueLength }
        && value.All(character => char.IsAsciiLetterOrDigit(character)
            || character is '.' or '-' or '+' or '*'
            || (allowRange && character is '[' or ']' or '(' or ')' or ',' or ' '));

    private static bool TryObject(JsonElement parent, string name, out JsonElement value) =>
        TryProperty(parent, name, out value) && value.ValueKind == JsonValueKind.Object;

    private static bool OptionalObject(JsonElement parent, string name, out JsonElement? value)
    {
        value = null;
        if (parent.ValueKind != JsonValueKind.Object) return false;
        var matches = parent.EnumerateObject().Take(4097).ToArray();
        if (matches.Length > MaximumFrameworkDependencies) return false;
        matches = matches.Where(property => property.NameEquals(name)).ToArray();
        if (matches.Length == 0) return true;
        if (matches.Length != 1 || matches[0].Value.ValueKind != JsonValueKind.Object) return false;
        value = matches[0].Value;
        return true;
    }

    private static bool TryString(JsonElement parent, string name, out string value)
    {
        value = "";
        if (!TryProperty(parent, name, out var property) || property.ValueKind != JsonValueKind.String) return false;
        value = property.GetString() ?? "";
        return value.Length > 0;
    }

    private static bool TryProperty(JsonElement parent, string name, out JsonElement value)
    {
        value = default;
        if (parent.ValueKind != JsonValueKind.Object) return false;
        var found = false;
        var propertyCount = 0;
        foreach (var property in parent.EnumerateObject())
        {
            if (++propertyCount > MaximumObjectProperties) return false;
            if (!property.NameEquals(name)) continue;
            if (found) return false;
            found = true;
            value = property.Value;
        }
        return found;
    }
}
