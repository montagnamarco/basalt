using System.Runtime.InteropServices;

namespace Basalt.Workspace.Ai.Install;

/// <summary>
/// The operating system and processor a downloaded component must be built for,
/// spelled the way GitHub release assets spell them.
/// </summary>
/// <param name="Os"><c>darwin</c>, <c>linux</c> or <c>win32</c>.</param>
/// <param name="Architecture"><c>x64</c> or <c>arm64</c>; anything else means no component exists.</param>
/// <param name="IsMusl">Whether the C library is musl (Alpine), which has its own Linux builds.</param>
public sealed record ComponentPlatform(string Os, string Architecture, bool IsMusl = false)
{
    /// <summary>The machine the IDE is running on.</summary>
    public static ComponentPlatform Current { get; } = Detect();

    /// <summary>Whether executables carry an <c>.exe</c> suffix.</summary>
    public bool IsWindows => Os == "win32";

    private static ComponentPlatform Detect()
    {
        var os = OperatingSystem.IsWindows() ? "win32"
            : OperatingSystem.IsMacOS() ? "darwin"
            : "linux";

        var architecture = RuntimeInformation.ProcessArchitecture switch
        {
            System.Runtime.InteropServices.Architecture.X64 => "x64",
            System.Runtime.InteropServices.Architecture.Arm64 => "arm64",
            _ => "unsupported"
        };

        return new ComponentPlatform(os, architecture, os == "linux" && UsesMusl());
    }

    /// <summary>
    /// Alpine ships its loader as <c>/lib/ld-musl-*</c>; the glibc builds do not run there.
    /// </summary>
    private static bool UsesMusl()
    {
        try
        {
            return Directory.Exists("/lib")
                   && Directory.EnumerateFiles("/lib", "ld-musl-*").Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
