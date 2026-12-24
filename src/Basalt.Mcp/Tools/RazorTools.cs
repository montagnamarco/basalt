using System.Text;
using Basalt.Designer;
using Basalt.Mcp.Workspace;
using Basalt.Razor.Vb;
using Basalt.Workspace.Ai;
using Basalt.Workspace.Web;

namespace Basalt.Mcp.Tools;

/// <summary>What is particular to Razor for Visual Basic: the generated class and the routes.</summary>
internal sealed class RazorTools(WorkspaceSession session)
{
    public IEnumerable<McpTool> Create()
    {
        yield return new McpTool("razor_generated_code", "Show a template's generated code",
            "Show the Visual Basic class a .vbhtml, .vbrazor or .vbpage template becomes, to understand a compiler "
          + "error in it. The code is regenerated at every build: edit the template, never this.",
            Schema.Object([Schema.Path("Template, relative to the root.")], "path"),
            async (arguments, _, ct) => new McpToolResult(
                await GenerateAsync(arguments.Text("path"), ct).ConfigureAwait(false)));

        yield return new McpTool("razor_routes", "List controllers, actions and pages",
            "List what asp-controller, asp-action and asp-page can name in the project a template belongs to.",
            Schema.Object([Schema.Path("Any template of the project, relative to the root.")], "path"),
            async (arguments, progress, ct) =>
            {
                if (!session.IsLoaded) progress.Report("Loading the solution");
                return new McpToolResult(await RoutesAsync(arguments.Text("path"), ct).ConfigureAwait(false));
            });
    }

    private async Task<string> GenerateAsync(string path, CancellationToken ct)
    {
        var (document, language) = await session.OpenDocumentAsync(path, ct).ConfigureAwait(false);
        RequireTemplate(language.Identity.Id, path);

        var problems = TemplateGeneration.ParseDiagnostics(document.FilePath, document.Text);

        if (problems.Count > 0)
        {
            throw new AiToolException("The template does not parse:\n" + string.Join('\n',
                problems.Select(problem => $"({problem.Line},{problem.Column}) {problem.Id}: {problem.Message}")));
        }

        // The web shape for web projects, as their build generates it.
        var isWeb = ItemProjectProfile.FromProjectFile(NearestProject(document.FilePath)).IsWeb;

        var generated = await TemplateGeneration.ForAsync(
            document.FilePath,
            isWeb ? ViewHost.AspNetCore : ViewHost.Standalone,
            document.Text,
            session.Roslyn.GetComponentCatalogAsync,
            ct).ConfigureAwait(false);

        // The directives name the file by its full path, which is nobody's business here.
        var folder = Path.GetDirectoryName(document.FilePath)!;
        var root = Path.GetDirectoryName(session.ToServicePath(Path.Combine(session.RootDirectory, "root")))!;

        return generated.Code
            .Replace(folder + Path.DirectorySeparatorChar, "")
            .Replace(root + Path.DirectorySeparatorChar, "");
    }

    private async Task<string> RoutesAsync(string path, CancellationToken ct)
    {
        var (document, language) = await session.OpenDocumentAsync(path, ct).ConfigureAwait(false);
        RequireTemplate(language.Identity.Id, path);

        var routes = await session.Roslyn.GetRouteCatalogAsync(document.FilePath, ct).ConfigureAwait(false);

        if (routes is null || (routes.Actions.Count == 0 && routes.Pages.Count == 0))
            return "The project has no controllers or pages.";

        var text = new StringBuilder();

        foreach (var (controller, actions) in routes.Actions.OrderBy(entry => entry.Key, StringComparer.Ordinal))
            text.Append($"Controller {controller}: {string.Join(", ", actions)}\n");

        foreach (var page in routes.Pages) text.Append($"Page {page}\n");

        return text.ToString();
    }

    private static void RequireTemplate(string languageId, string path)
    {
        if (languageId != WebLanguageProviders.VbRazor.Identity.Id)
            throw new AiToolException($"'{path}' is not a .vbhtml, .vbrazor or .vbpage template.");
    }

    private string? NearestProject(string filePath)
    {
        for (var folder = Path.GetDirectoryName(filePath); folder is not null; folder = Path.GetDirectoryName(folder))
        {
            if (Directory.EnumerateFiles(folder, "*.vbproj").FirstOrDefault() is { } project) return project;
            if (folder == session.RootDirectory) return null;
        }

        return null;
    }
}
