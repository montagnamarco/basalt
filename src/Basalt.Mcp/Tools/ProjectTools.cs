using System.Text;
using Basalt.Designer;
using Basalt.Mcp.Workspace;
using Basalt.Workspace;
using Basalt.Workspace.Ai;
using Basalt.Workspace.Projects;
using Microsoft.CodeAnalysis.VisualBasic;

namespace Basalt.Mcp.Tools;

/// <summary>Projects: what they contain, new ones, and new items from the IDE's templates.</summary>
internal sealed class ProjectTools(WorkspaceSession session, ChangeApplier changes)
{
    public IEnumerable<McpTool> Create()
    {
        yield return new McpTool("project_details", "Describe a project",
            "Describe a project: target framework, output type, options, packages and references.",
            Schema.Object([("project", Schema.Text("Project file; default: the startup project."))]),
            (arguments, _, _) => Task.FromResult(Describe(arguments)));

        yield return new McpTool("list_item_templates", "List item templates",
            "List the templates create_item can write: classes, forms, views, components, controllers, tests and more.",
            Schema.Empty(),
            (_, _, _) => Task.FromResult(new McpToolResult(string.Join('\n',
                ItemTemplates.All.Select(template => $"{template.Id} ({template.Category}): {template.Description}")))));

        yield return new McpTool("create_item", "Create an item from a template",
            "Create a file, or the files of a form, from an item template.",
            Schema.Object(
                [("template", Schema.Choice("Template id.", ItemTemplates.All.Select(template => template.Id))),
                 ("name", Schema.Text("Name of the item; the extension is added.")),
                 ("folder", Schema.Text("Folder, relative to the root; default: the root."))],
                "template", "name"),
            (arguments, _, ct) => CreateItemAsync(arguments, ct))
        {
            Requires = McpPermissions.Write
        };

        yield return new McpTool("create_solution", "Create a solution",
            "Create a new Visual Basic solution with one project, in a new folder.",
            Schema.Object(
                [("template", Schema.Choice("Kind of project.", Enum.GetNames<ProjectTemplate>())),
                 ("name", Schema.Text("Name of the solution, its folder and its project.")),
                 ("folder", Schema.Text("Existing parent folder, relative to the root; default: the root."))],
                "template", "name"),
            (arguments, _, ct) => CreateSolutionAsync(arguments, ct))
        {
            Requires = McpPermissions.Write
        };

        yield return Reference("add_project_reference", "Add a project reference",
            "Make a project reference another.", ProjectReferenceEditor.AddProjectReference);

        yield return Reference("remove_project_reference", "Remove a project reference",
            "Remove a project's reference to another.", ProjectReferenceEditor.RemoveProjectReference);
    }

    private McpTool Reference(string name, string title, string description, Func<string, string, string> edit) =>
        new(name, title, description,
            Schema.Object(
                [("project", Schema.Text("Project file that holds the reference.")),
                 ("reference", Schema.Text("Project file referenced."))],
                "project", "reference"),
            async (arguments, _, ct) =>
            {
                var project = session.ResolveProject(arguments.Text("project"));
                var reference = session.ResolveProject(arguments.Text("reference"));
                if (project == reference) throw new AiToolException("A project cannot reference itself.");

                var relative = Path.GetRelativePath(Path.GetDirectoryName(project)!, reference);
                var text = await session.ReadTextAsync(project, ct).ConfigureAwait(false);

                return await changes
                    .FinishAsync(title, EditsFor(project, text, edit(text, relative)), apply: true, ct)
                    .ConfigureAwait(false);
            })
        {
            Requires = McpPermissions.Write,
            IsDestructive = true,
            IsIdempotent = true
        };

    internal static IReadOnlyList<FileEdit> EditsFor(string path, string before, string after) =>
        before == after ? [] : [new FileEdit(path, before, after)];

    private McpToolResult Describe(ToolArguments arguments)
    {
        var path = session.ResolveProject(arguments.OptionalText("project"));
        var project = ProjectProperties.Load(path);
        var text = new StringBuilder();

        text.Append($"Project: {session.Sandbox.Relative(path)}\n");
        text.Append($"Target framework: {project.TargetFramework}\n");
        text.Append($"Output type: {project.OutputType}\n");
        text.Append($"Assembly name: {project.AssemblyName}\n");
        text.Append($"Root namespace: {project.RootNamespace}\n");
        text.Append($"Startup object: {project.StartupObject ?? "(default)"}\n");

        text.Append($"Option Strict {project.OptionStrict}, ")
            .Append($"Explicit {(project.OptionExplicit ? "On" : "Off")}, ")
            .Append($"Infer {(project.OptionInfer ? "On" : "Off")}, ")
            .Append($"Compare {project.OptionCompare}\n");

        AppendList("Packages", project.PackageReferences.Select(package => $"{package.Id} {package.Version}"));
        AppendList("Project references", project.ProjectReferences);

        return new McpToolResult(text.ToString());

        void AppendList(string heading, IEnumerable<string> items)
        {
            text.Append(heading).Append(":\n");
            foreach (var item in items.DefaultIfEmpty("(none)")) text.Append("- ").Append(item).Append('\n');
        }
    }

    private async Task<McpToolResult> CreateItemAsync(ToolArguments arguments, CancellationToken ct)
    {
        var template = ItemTemplates.ById(arguments.Text("template"));
        var folder = ResolveFolder(arguments.OptionalText("folder"));
        var name = ItemTemplates.Check(template, arguments.Text("name"), IsReservedWord);

        if (name.FileName is not { } fileName)
            throw new AiToolException($"'{arguments.Text("name")}' cannot be the name of this item: {name.Problem}.");

        var edits = ItemTemplates.FilesFor(template, fileName)
            .Select(file => new FileEdit(Path.Combine(folder, file.FileName), null, file.Content))
            .ToList();

        return await changes.FinishAsync("Create item", edits, apply: true, ct).ConfigureAwait(false);
    }

    private async Task<McpToolResult> CreateSolutionAsync(ToolArguments arguments, CancellationToken ct)
    {
        var template = Enum.Parse<ProjectTemplate>(arguments.Text("template"));
        if (SolutionTemplates.MissingTemplateSupportMessage(template) is { } missing) throw new AiToolException(missing);

        var name = arguments.Text("name");

        if (name.IndexOfAny(['/', '\\', ':', ';', '%', '$', '"', '<', '>', '&']) >= 0 || name.Trim('.', ' ') != name)
            throw new AiToolException($"'{name}' cannot be the name of a solution.");

        var parent = ResolveFolder(arguments.OptionalText("folder"));
        var target = session.Sandbox.ResolveForWrite(Path.Combine(parent, name));

        if (File.Exists(target) || Directory.Exists(target))
            throw new AiToolException($"'{session.Sandbox.Relative(target)}' already exists.");

        var created = await SolutionTemplates.CreateAsync(parent, name, template, ct).ConfigureAwait(false);
        var solution = session.Sandbox.Relative(session.Sandbox.Resolve(created.SolutionPath));

        return new McpToolResult($"Created {solution}. Call restore and then open_solution with it.");
    }

    private string ResolveFolder(string? path)
    {
        if (path is null) return session.RootDirectory;

        var folder = session.Sandbox.ResolveForWrite(path);

        return Directory.Exists(folder)
            ? folder
            : throw new AiToolException($"The folder '{path}' does not exist.");
    }

    private static bool IsReservedWord(string word) =>
        SyntaxFacts.IsReservedKeyword(SyntaxFacts.GetKeywordKind(word));
}
