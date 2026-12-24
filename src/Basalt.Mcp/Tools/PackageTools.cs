using Basalt.Mcp.Workspace;
using Basalt.Workspace;
using Basalt.Workspace.Ai;

namespace Basalt.Mcp.Tools;

/// <summary>NuGet: finding packages on nuget.org and referencing them.</summary>
internal sealed class PackageTools(WorkspaceSession session, ChangeApplier changes)
{
    private const int MaxVersions = 50;

    public IEnumerable<McpTool> Create()
    {
        yield return new McpTool("nuget_search", "Search NuGet",
            "Search nuget.org for packages.",
            Schema.Object(
                [("query", Schema.Text("Words or a package id.")), ("prerelease", Schema.Flag("Include prereleases."))],
                "query"),
            SearchAsync)
        {
            Requires = McpPermissions.Network
        };

        yield return new McpTool("nuget_versions", "List package versions",
            "List the versions of a package on nuget.org.",
            Schema.Object(
                [("id", Schema.Text("Package id.")), ("prerelease", Schema.Flag("Include prereleases."))], "id"),
            VersionsAsync)
        {
            Requires = McpPermissions.Network
        };

        yield return new McpTool("add_package", "Add or update a package",
            "Reference a NuGet package from a project, or change the version it references. Call restore afterwards.",
            Schema.Object(
                [("project", Schema.Text("Project file.")),
                 ("id", Schema.Text("Package id.")),
                 ("version", Schema.Text("Exact version."))],
                "project", "id", "version"),
            (arguments, _, ct) => EditAsync("Add package", arguments, (xml, id) =>
            {
                var version = arguments.Text("version");
                RequireCharacters(version, "version", ".-+");
                return ProjectReferenceEditor.AddPackageReference(xml, id, version);
            }, ct))
        {
            Requires = McpPermissions.Write,
            IsDestructive = true,
            IsIdempotent = true
        };

        yield return new McpTool("remove_package", "Remove a package",
            "Remove a project's reference to a NuGet package.",
            Schema.Object(
                [("project", Schema.Text("Project file.")), ("id", Schema.Text("Package id."))], "project", "id"),
            (arguments, _, ct) => EditAsync("Remove package", arguments, ProjectReferenceEditor.RemovePackageReference, ct))
        {
            Requires = McpPermissions.Write,
            IsDestructive = true,
            IsIdempotent = true
        };
    }

    private static async Task<McpToolResult> SearchAsync(
        ToolArguments arguments, Protocol.ProgressReporter progress, CancellationToken ct)
    {
        using var catalog = new NuGetPackageCatalog();
        var found = await catalog
            .SearchAsync(arguments.Text("query"), arguments.Flag("prerelease"), ct)
            .ConfigureAwait(false);

        return new McpToolResult(found.Count == 0
            ? "No packages were found."
            : string.Join('\n', found.Select(package =>
                $"{package.Id} {package.Version}: {AiText.Truncate(package.Description?.ReplaceLineEndings(" ") ?? "", 200, "…")}")));
    }

    private static async Task<McpToolResult> VersionsAsync(
        ToolArguments arguments, Protocol.ProgressReporter progress, CancellationToken ct)
    {
        var id = arguments.Text("id");
        RequireCharacters(id, "id", "._-");

        using var catalog = new NuGetPackageCatalog();
        var versions = await catalog.GetVersionsAsync(id, arguments.Flag("prerelease"), ct).ConfigureAwait(false);

        return new McpToolResult(versions.Count == 0
            ? $"There is no package '{id}'."
            : string.Join('\n', versions.Take(MaxVersions)));
    }

    private async Task<McpToolResult> EditAsync(
        string title, ToolArguments arguments, Func<string, string, string> edit, CancellationToken ct)
    {
        var project = session.ResolveProject(arguments.Text("project"));
        var id = arguments.Text("id");
        RequireCharacters(id, "id", "._-");

        var xml = await session.ReadTextAsync(project, ct).ConfigureAwait(false);

        // The version then lives in another file, shared by every project:
        // writing it here as well makes the restore fail with NU1008.
        if (IsVersionedCentrally(project, xml))
        {
            throw new AiToolException(
                "Package versions are managed centrally here. Edit Directory.Packages.props and the project with apply_edits.");
        }

        return await changes
            .FinishAsync(title, ProjectTools.EditsFor(project, xml, edit(xml, id)), apply: true, ct)
            .ConfigureAwait(false);
    }

    private bool IsVersionedCentrally(string project, string xml)
    {
        if (ProjectReferenceEditor.DeclaresCentralPackageManagement(xml)) return true;

        for (var folder = Path.GetDirectoryName(project); folder is not null; folder = Path.GetDirectoryName(folder))
        {
            var shared = Path.Combine(folder, "Directory.Packages.props");
            if (File.Exists(shared)) return ProjectReferenceEditor.DeclaresCentralPackageManagement(File.ReadAllText(shared));
            if (folder == session.RootDirectory) return false;
        }

        return false;
    }

    /// <summary>The value is written into XML and into a URL, so only what NuGet itself allows passes.</summary>
    private static void RequireCharacters(string value, string name, string punctuation)
    {
        if (!value.All(character => char.IsAsciiLetterOrDigit(character) || punctuation.Contains(character)))
            throw new AiToolException($"'{value}' is not a package {name}.");
    }
}
