using Basalt.Core.Localization;
using Basalt.Workspace;
using Microsoft.CodeAnalysis;

namespace Basalt.Tests;

public sealed class UnresolvedProjectReferencesTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "basalt-unresolved-references", Guid.NewGuid().ToString("N"));
    private readonly RoslynLanguageService _service = new();

    public UnresolvedProjectReferencesTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        _service.Dispose();
        ScratchFolder.Delete(_root);
    }

    [Fact]
    public async Task AProjectLoadedWithoutAnyReferenceSaysSoInTheLoadWarnings()
    {
        // Without the implicit framework reference the design-time build
        // resolves nothing on every machine, which is what an unrestored
        // project does only where the SDK needs a targeting pack from NuGet.
        var projectPath = Path.Combine(_root, "Bare.vbproj");
        await File.WriteAllTextAsync(projectPath, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Library</OutputType>
                <TargetFramework>net10.0</TargetFramework>
                <DisableImplicitFrameworkReferences>true</DisableImplicitFrameworkReferences>
              </PropertyGroup>
            </Project>
            """);
        var sourcePath = Path.Combine(_root, "Bare.vb");
        await File.WriteAllTextAsync(sourcePath, "Public Class Bare\n    Public Property Value As Integer\nEnd Class\n");

        await _service.OpenSolutionAsync(projectPath);

        var project = Assert.Single(_service.CurrentSolution!.Projects);
        Assert.Empty(project.MetadataReferences);
        Assert.Contains(Localizer.Get(StringKeys.WorkspaceReferencesUnresolved, projectPath,
            Localizer.Get(StringKeys.MenuBuildRestorePackages), Localizer.Get(StringKeys.MenuBuild)), _service.LoadWarnings);
        Assert.Empty(await _service.GetDiagnosticsAsync(sourcePath));

        var invalidSource = "Public Class Bare\n    Public Sub Broken(\nEnd Class\n";
        var syntax = await _service.GetDiagnosticsAsync(sourcePath, invalidSource);
        Assert.Contains(syntax, diagnostic => diagnostic.Id == "BC30198");
    }

    [Fact]
    public void PackagedWinFormsWithoutItsRuntimeReferenceIsUnresolvedEvenWithFrameworkReferences()
    {
        using var workspace = new AdhocWorkspace();
        var formsPath = Path.Combine(_root, "Forms.vbproj");
        var portablePath = Path.Combine(_root, "Portable.vbproj");
        File.WriteAllText(formsPath, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0-windows</TargetFramework><UseWindowsForms>true</UseWindowsForms></PropertyGroup>
            </Project>
            """);
        File.WriteAllText(portablePath, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        var framework = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        var formsProject = workspace.AddProject(CreateProject("Forms", formsPath, [framework]));
        workspace.AddProject(CreateProject("Portable", portablePath, [framework]));

        Assert.Equal([formsPath], UnresolvedProjectReferences.FindProjectPaths(workspace.CurrentSolution,
            usesPackagedWinForms: true));
        Assert.Empty(UnresolvedProjectReferences.FindProjectPaths(workspace.CurrentSolution));

        var forms = MetadataReference.CreateFromFile(typeof(System.Windows.Forms.Form).Assembly.Location);
        var restored = workspace.CurrentSolution.AddMetadataReference(formsProject.Id, forms);
        Assert.Empty(UnresolvedProjectReferences.FindProjectPaths(restored, usesPackagedWinForms: true));
    }

    [Fact]
    public void OnlyProjectsWithoutReferencesAreNamedAndEachProjectFileOnce()
    {
        using var workspace = new AdhocWorkspace();
        var resolvedPath = Path.Combine(_root, "Resolved.vbproj");
        var unresolvedPath = Path.Combine(_root, "Unresolved.vbproj");
        var frameworkReference = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);

        workspace.AddProject(CreateProject("Resolved", resolvedPath, [frameworkReference]));
        workspace.AddProject(CreateProject("Unresolved(net9.0)", unresolvedPath, []));
        workspace.AddProject(CreateProject("Unresolved(net10.0)", unresolvedPath, []));

        var projectPaths = UnresolvedProjectReferences.FindProjectPaths(workspace.CurrentSolution);

        Assert.Equal([unresolvedPath], projectPaths);
    }

    private static ProjectInfo CreateProject(string name, string projectPath, MetadataReference[] references)
    {
        return ProjectInfo.Create(
            ProjectId.CreateNewId(), VersionStamp.Create(), name, name, LanguageNames.VisualBasic,
            filePath: projectPath, metadataReferences: references);
    }
}
