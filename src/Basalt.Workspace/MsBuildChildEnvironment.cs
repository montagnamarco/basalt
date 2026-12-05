namespace Basalt.Workspace;

/// <summary>
/// Keeps the MSBuild the IDE loaded for itself out of the processes it starts.
/// </summary>
/// <remarks>
/// MSBuildLocator points this process at one SDK by writing three environment
/// variables, and every child process inherits them. A "dotnet" child picks
/// its SDK on its own (the newest installed, or the one global.json names), so
/// when that is not the SDK the IDE registered the two disagree.
///
/// Measured with the IDE on SDK 10.0.401 and "dotnet" resolving SDK 11.0.100:
/// with MSBUILD_EXE_PATH inherited, a build that needs a second node starts
/// MSBuild 10 nodes the MSBuild 11 scheduler cannot talk to, reports "build
/// failed" with no error and leaves the nodes behind (10 for a two-project
/// build, 180 for one WinForms project); with MSBuildSDKsPath inherited, a
/// net11.0 project fails with NETSDK1045 although SDK 11 is the one running.
/// Without the three variables both builds succeed. Under "dotnet test" the
/// test host already inherits MSBuildSDKsPath of SDK 10 from the command
/// itself, and a child that kept only that one reported the tools path of
/// SDK 11 with the analyzers of SDK 10.
/// </remarks>
public static class MsBuildChildEnvironment
{
    internal static readonly string[] VariableNames =
    [
        "MSBUILD_EXE_PATH",
        "MSBuildExtensionsPath",
        "MSBuildSDKsPath"
    ];

    /// <summary>A registered value and the environment to restore for a child.</summary>
    internal sealed record ReplacedVariable(
        string Name, string? InheritedValue, string RegisteredValue, string? InheritedToolchainPath = null);

    // Replaced as a whole, so a start on another thread reads either the
    // list from before the registration or the complete one.
    private static volatile IReadOnlyList<ReplacedVariable> _replacedVariables = [];
    private static readonly Lock RegistrationGate = new();
    private static volatile bool _registrationAttempted;

    /// <summary>The values the three variables have right now.</summary>
    internal static IReadOnlyDictionary<string, string?> ReadVariables()
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var name in VariableNames)
            values[name] = Environment.GetEnvironmentVariable(name);

        return values;
    }

    /// <summary>
    /// Remembers which variables the registration changed and what the user's
    /// environment held before, given the values read just before it.
    /// </summary>
    internal static void RecordRegistration(IReadOnlyDictionary<string, string?> valuesBeforeRegistration)
    {
        _replacedVariables = FindReplacedVariables(valuesBeforeRegistration, ReadVariables());
    }

    /// <summary>
    /// The variables the registration set, each with the value a child gets
    /// back. A standard installed SDK path may belong to the "dotnet" command
    /// that started the IDE, even when the IDE registered a different SDK.
    /// Keeping those paths would mix one SDK's engine with another's targets.
    /// </summary>
    internal static IReadOnlyList<ReplacedVariable> FindReplacedVariables(
        IReadOnlyDictionary<string, string?> valuesBeforeRegistration,
        IReadOnlyDictionary<string, string?> valuesAfterRegistration)
    {
        var replacedVariables = new List<ReplacedVariable>();
        foreach (var name in VariableNames)
        {
            var registeredValue = valuesAfterRegistration[name];
            var inheritedValue = valuesBeforeRegistration[name];
            if (registeredValue is null) continue;

            var inheritedToolchainPath = SamePath(registeredValue, inheritedValue)
                || IsInstalledSdkPath(name, inheritedValue);
            var valueForChildren = inheritedToolchainPath ? null : inheritedValue;
            replacedVariables.Add(new ReplacedVariable(name, valueForChildren, registeredValue,
                inheritedToolchainPath ? inheritedValue : null));
        }

        return replacedVariables;
    }

    /// <summary>
    /// Gives a child process the values the IDE itself was started with. A
    /// variable the caller already changed is left alone: only the value the
    /// registration wrote is taken back.
    /// </summary>
    public static void Restore(IDictionary<string, string?> childEnvironment)
    {
        EnsureRegistrationAttempted();
        Restore(childEnvironment, _replacedVariables);
    }

    private static void EnsureRegistrationAttempted()
    {
        if (_registrationAttempted) return;
        lock (RegistrationGate)
        {
            if (_registrationAttempted) return;

            // The first terminal or build can start before a solution is opened.
            try
            {
                MsBuildEnvironment.EnsureInitialized();
            }
            catch (InvalidOperationException)
            {
                // A missing SDK should not stop an unrelated terminal from opening.
            }

            // Other starts must wait until the replacement paths have been recorded.
            _registrationAttempted = true;
        }
    }

    internal static void Restore(
        IDictionary<string, string?> childEnvironment,
        IReadOnlyList<ReplacedVariable> replacedVariables)
    {
        foreach (var variable in replacedVariables)
        {
            if (!childEnvironment.TryGetValue(variable.Name, out var childValue)) continue;
            // ProcessStartInfo can capture the environment before registration completes.
            if (!SamePath(childValue, variable.RegisteredValue)
                && !SamePath(childValue, variable.InheritedToolchainPath))
                continue;

            if (variable.InheritedValue is null)
                childEnvironment.Remove(variable.Name);
            else
                childEnvironment[variable.Name] = variable.InheritedValue;
        }
    }

    private static bool IsInstalledSdkPath(string variable, string? value)
    {
        if (value is null || !Path.IsPathFullyQualified(value)) return false;

        var path = Path.TrimEndingDirectorySeparator(value);
        var name = Path.GetFileName(path);
        var sdkDirectory = variable switch
        {
            "MSBuildExtensionsPath" => path,
            "MSBuildSDKsPath" when name.Equals("Sdks", StringComparison.OrdinalIgnoreCase) =>
                Path.GetDirectoryName(path),
            "MSBUILD_EXE_PATH" when name.Equals("MSBuild.dll", StringComparison.OrdinalIgnoreCase)
                || name.Equals("MSBuild", StringComparison.OrdinalIgnoreCase) =>
                Path.GetDirectoryName(path),
            _ => null
        };
        if (sdkDirectory is null) return false;

        var parent = Path.GetDirectoryName(sdkDirectory);
        if (!string.Equals(Path.GetFileName(parent), "sdk", StringComparison.OrdinalIgnoreCase))
            return false;

        var version = Path.GetFileName(sdkDirectory).AsSpan();
        var prereleaseSeparator = version.IndexOf('-');
        if (prereleaseSeparator >= 0)
            version = version[..prereleaseSeparator];

        return Version.TryParse(version, out _);
    }

    // The "dotnet" command writes MSBuildExtensionsPath with a trailing
    // separator and the locator without one (measured: ".../sdk/10.0.401/"
    // against ".../sdk/10.0.401").
    private static bool SamePath(string? first, string? second)
    {
        if (first is null || second is null) return false;

        // Windows paths differ in case without naming different folders.
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        return string.Equals(
            Path.TrimEndingDirectorySeparator(first),
            Path.TrimEndingDirectorySeparator(second),
            comparison);
    }
}
