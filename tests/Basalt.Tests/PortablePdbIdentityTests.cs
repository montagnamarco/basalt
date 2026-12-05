using Basalt.Workspace.Debugging;

namespace Basalt.Tests;

public sealed class PortablePdbIdentityTests
{
    [Fact]
    public async Task SymbolStoreIdentityMatchesOnlyTheAssociatedBuild()
    {
        var root = Directory.CreateTempSubdirectory("basalt-symbol-identity-").FullName;
        try
        {
            var framework = $"net{Environment.Version.Major}.0";
            const string firstSource = "Module Program\n    Sub Main()\n    End Sub\nEnd Module\n";
            var (_, _, firstAssembly) = await NetCoreDebugTargets.BuildAsync(
                Path.Combine(root, "first"), "Probe", firstSource, framework: framework);
            var (_, _, otherAssembly) = await NetCoreDebugTargets.BuildAsync(
                Path.Combine(root, "other"), "Probe", firstSource + "' Another build", framework: framework);

            var identity = Assert.IsType<PortablePdbIdentity>(PortablePdbIdentity.Read(firstAssembly));
            var otherIdentity = Assert.IsType<PortablePdbIdentity>(PortablePdbIdentity.Read(otherAssembly));
            Assert.Matches("^Probe[.]pdb/[0-9a-f]{32}FFFFFFFF/Probe[.]pdb$", identity.SymbolStorePath);
            Assert.NotEqual(identity.SymbolStorePath, otherIdentity.SymbolStorePath);

            using var matching = File.OpenRead(Path.ChangeExtension(firstAssembly, ".pdb"));
            using var wrong = File.OpenRead(Path.ChangeExtension(otherAssembly, ".pdb"));
            using var invalid = new MemoryStream("invalid PDB response"u8.ToArray());

            Assert.True(identity.Matches(matching));
            Assert.False(identity.Matches(wrong));
            Assert.False(identity.Matches(invalid));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
