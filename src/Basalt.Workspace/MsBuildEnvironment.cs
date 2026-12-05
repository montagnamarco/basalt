using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using Basalt.Core.Localization;
using Microsoft.Build.Locator;

namespace Basalt.Workspace;

/// <summary>
/// Registers the .NET SDK with MSBuildLocator. It must run exactly once and
/// before touching any MSBuild type or MSBuildWorkspace, otherwise loading the
/// MSBuild assemblies fails.
/// </summary>
public static class MsBuildEnvironment
{
    private static readonly Lock Gate = new();
    private static volatile bool _initialized;

    /// <summary>The locator instance, when registration used a discovered instance.</summary>
    public static VisualStudioInstance? Instance { get; private set; }

    public static void EnsureInitialized()
    {
        if (_initialized) return;
        lock (Gate)
        {
            if (_initialized) return;

            if (MSBuildLocator.IsRegistered)
            {
                _initialized = true;
                return;
            }

            var query = VisualStudioInstanceQueryOptions.Default;
            // The first dotnet root may belong to a different architecture on Windows.
            query.AllowAllDotnetLocations = OperatingSystem.IsWindows();
            var instances = MSBuildLocator.QueryVisualStudioInstances(query).ToList();
            if (instances.Count == 0)
                throw new InvalidOperationException(Localizer.Get(StringKeys.WorkspaceMsBuildNotFound));

            // The registration writes environment variables that only this
            // process may keep: see MsBuildChildEnvironment.
            var valuesBeforeRegistration = MsBuildChildEnvironment.ReadVariables();
            RegisterLatestCompatible(instances);
            MsBuildChildEnvironment.RecordRegistration(valuesBeforeRegistration);
            _initialized = true;
        }
    }

    private static void RegisterLatestCompatible(IEnumerable<VisualStudioInstance> instances)
    {
        var architecture = RuntimeInformation.ProcessArchitecture;
        foreach (var instance in instances.OrderByDescending(candidate => candidate.Version))
        {
            if (!OperatingSystem.IsWindows() || CanLoadWindowsMsBuild(instance.MSBuildPath, architecture))
            {
                MSBuildLocator.RegisterInstance(instance);
                Instance = instance;
                return;
            }

            if (instance.DiscoveryType != DiscoveryType.DotNetSdk) continue;

            // The locator can report only the first copy of a version shared by two SDK roots.
            var versionDirectory = Path.GetFileName(Path.TrimEndingDirectorySeparator(instance.MSBuildPath));
            var alternate = FindWindowsSdkCopy(versionDirectory, architecture, WindowsDotnetRoots());
            if (alternate is null) continue;

            MSBuildLocator.RegisterMSBuildPath(alternate);
            return;
        }

        throw new InvalidOperationException(Localizer.Get(StringKeys.WorkspaceMsBuildArchitectureMismatch, architecture));
    }

    private static IEnumerable<string> WindowsDotnetRoots()
    {
        var variables = new[]
        {
            Environment.GetEnvironmentVariable(IntPtr.Size == 4 ? "DOTNET_ROOT(x86)" : "DOTNET_ROOT"),
            Path.GetDirectoryName(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH")),
            Environment.GetEnvironmentVariable("DOTNET_MSBUILD_SDK_RESOLVER_CLI_DIR"),
        };
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        var entries = path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);

        return variables.Concat(entries).OfType<string>();
    }

    internal static string? FindWindowsSdkCopy(string versionDirectory, Architecture architecture,
        IEnumerable<string> roots)
    {
        foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Path.IsPathFullyQualified(root) || !File.Exists(Path.Combine(root, "dotnet.exe"))) continue;

            var directory = Path.Combine(root, "sdk", versionDirectory);
            if (File.Exists(Path.Combine(directory, "MSBuild.dll"))
                && File.Exists(Path.Combine(directory, "Microsoft.Build.dll"))
                && Directory.Exists(Path.Combine(directory, "Sdks"))
                && CanLoadWindowsMsBuild(directory, architecture))
                return directory;
        }

        return null;
    }

    internal static bool CanLoadWindowsMsBuild(string directory, Architecture processArchitecture)
    {
        try
        {
            using var stream = File.OpenRead(Path.Combine(directory, "Microsoft.Build.dll"));
            using var portable = new PEReader(stream);
            var headers = portable.PEHeaders;
            var machine = headers.CoffHeader.Machine;

            // An AnyCPU MSBuild assembly uses an I386 PE header without a native image or 32-bit requirement.
            if (machine == Machine.I386 && headers.CorHeader is { } managed
                && managed.ManagedNativeHeaderDirectory.Size == 0
                && (managed.Flags & (CorFlags.ILOnly | CorFlags.Requires32Bit)) == CorFlags.ILOnly)
                return true;

            return machine switch
            {
                Machine.I386 => processArchitecture == Architecture.X86,
                Machine.Amd64 => processArchitecture == Architecture.X64,
                Machine.Arm64 => processArchitecture == Architecture.Arm64,
                _ => true,
            };
        }
        catch (Exception exception) when (exception is IOException or BadImageFormatException or UnauthorizedAccessException)
        {
            // Leave an unreadable installation to the locator's normal diagnostics.
            return true;
        }
    }
}
