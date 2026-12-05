using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using Basalt.Workspace;

namespace Basalt.Tests;

public sealed class MsBuildArchitectureTests
{
    [Theory]
    [InlineData(Machine.Arm64, Architecture.X64, false)]
    [InlineData(Machine.Amd64, Architecture.Arm64, false)]
    [InlineData(Machine.Arm64, Architecture.Arm64, true)]
    [InlineData(Machine.Amd64, Architecture.X64, true)]
    [InlineData(Machine.I386, Architecture.X64, true)]
    [InlineData(Machine.I386, Architecture.Arm64, true)]
    public void ReadsTheCandidatePeWithoutLoadingIt(Machine machine, Architecture process, bool compatible)
    {
        var root = Directory.CreateTempSubdirectory("basalt-msbuild-architecture-");
        try
        {
            WriteCandidateAssembly(root.FullName, machine);
            Assert.Equal(compatible, MsBuildEnvironment.CanLoadWindowsMsBuild(root.FullName, process));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void FindsTheCompatibleCopyOfTheExactSdkVersion()
    {
        var root = Directory.CreateTempSubdirectory("basalt-msbuild-duplicates-");
        try
        {
            const string version = "10.0.401";
            var armRoot = Path.Combine(root.FullName, "arm64");
            var x64Root = Path.Combine(root.FullName, "x64");
            WriteSdk(armRoot, version, Machine.Arm64);
            WriteSdk(x64Root, "10.0.404", Machine.Amd64);

            Assert.Null(MsBuildEnvironment.FindWindowsSdkCopy(version, Architecture.X64, [armRoot, x64Root]));

            var compatible = WriteSdk(x64Root, version, Machine.Amd64);
            Assert.Equal(compatible, MsBuildEnvironment.FindWindowsSdkCopy(version, Architecture.X64, [armRoot, x64Root]));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static string WriteSdk(string root, string version, Machine machine)
    {
        var directory = Path.Combine(root, "sdk", version);
        Directory.CreateDirectory(Path.Combine(directory, "Sdks"));
        File.WriteAllBytes(Path.Combine(root, "dotnet.exe"), []);
        File.WriteAllBytes(Path.Combine(directory, "MSBuild.dll"), []);
        WriteCandidateAssembly(directory, machine);
        return directory;
    }

    private static void WriteCandidateAssembly(string directory, Machine machine)
    {
        var candidate = Path.Combine(directory, "Microsoft.Build.dll");
        File.Copy(typeof(MsBuildArchitectureTests).Assembly.Location, candidate);

        using var stream = File.Open(candidate, FileMode.Open, FileAccess.ReadWrite);
        using var reader = new BinaryReader(stream);
        using var writer = new BinaryWriter(stream);
        stream.Position = 0x3c;
        var peOffset = reader.ReadInt32();
        stream.Position = peOffset + sizeof(int);
        writer.Write((ushort)machine);
    }
}
