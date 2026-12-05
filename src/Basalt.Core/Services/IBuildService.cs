using Basalt.Core.Model;

namespace Basalt.Core.Services;

public sealed record BuildResult(
    bool Succeeded,
    IReadOnlyList<IdeDiagnostic> Diagnostics,
    string? OutputAssemblyPath,
    TimeSpan Duration)
{
    /// <summary>Managed assemblies returned by the Build target, with their owning projects.</summary>
    public IReadOnlyList<ProjectBuildOutput> ProjectOutputs { get; init; } = [];

    /// <summary>The project label printed beside the fallback assembly path.</summary>
    public string? OutputProjectName { get; init; }

    /// <summary>The runtime framework read from the fallback output's runtime configuration or assembly metadata.</summary>
    public string? OutputRuntimeFramework { get; init; }
}

public sealed record ProjectBuildOutput(string ProjectPath, string AssemblyPath)
{
    public string? TargetFramework { get; init; }
    public string? RuntimeIdentifier { get; init; }
}

/// <summary>Compilation of Visual Basic projects through MSBuild.</summary>
public interface IBuildService
{
    Task<BuildResult> BuildAsync(string projectPath, string configuration = "Debug", CancellationToken ct = default);
    Task<BuildResult> RestoreAsync(string projectPath, CancellationToken ct = default);
    Task<BuildResult> RestoreAsync(string projectPath, string configuration, CancellationToken ct = default);
}
