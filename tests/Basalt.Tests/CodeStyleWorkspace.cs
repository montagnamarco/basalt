using Basalt.Core.Settings;
using Basalt.Workspace.CodeStyle;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Basalt.Tests;

/// <summary>
/// A Visual Basic document in an in-memory project, with the IDE's code style
/// laid over it the way <c>RoslynLanguageService</c> does for a solution.
/// </summary>
internal static class CodeStyleWorkspace
{
    private const string Root = "/basalt-style-tests";

    private static readonly Lazy<IReadOnlyList<MetadataReference>> References = new(() =>
    {
        var wanted = new[]
        {
            "System.Private.CoreLib", "System.Runtime", "System.Collections", "System.Linq",
            "System.Console", "Microsoft.VisualBasic.Core", "System.Runtime.Extensions"
        };

        var platform = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator);

        return
        [
            .. platform
                .Where(path => wanted.Contains(Path.GetFileNameWithoutExtension(path)))
                .Select(path => MetadataReference.CreateFromFile(path))
        ];
    });

    /// <summary>
    /// The document, with the user's defaults from <paramref name="settings"/> and,
    /// when given, an .editorconfig next to it that wins over them.
    /// </summary>
    public static Document Create(string code, IdeSettings? settings = null, string? editorConfig = null)
    {
        var workspace = new AdhocWorkspace();

        var projectId = ProjectId.CreateNewId();
        var info = ProjectInfo.Create(
            projectId, VersionStamp.Create(), "Style", "Style", LanguageNames.VisualBasic,
            filePath: Root + "/Style.vbproj", metadataReferences: References.Value);

        var solution = workspace.CurrentSolution.AddProject(info);

        solution = solution.AddDocument(
            DocumentId.CreateNewId(projectId), "File.vb", SourceText.From(code), filePath: Root + "/File.vb");

        if (editorConfig is not null)
        {
            solution = solution.AddAnalyzerConfigDocument(
                DocumentId.CreateNewId(projectId), ".editorconfig", SourceText.From(editorConfig),
                filePath: Root + "/.editorconfig");
        }

        solution = CodeStyleOverlay.ApplyAsync(solution, CodeStyleOverlay.For(settings ?? new IdeSettings())).GetAwaiter().GetResult();

        return solution.Projects.Single().Documents.Single();
    }

    /// <summary>A class around a method body, for the short probes the tests feed the analyzers.</summary>
    public static string InClass(string members) =>
        "Imports System\nPublic Class P\n    Public A As Integer\nEnd Class\nPublic Class C\n" + members + "\nEnd Class\n";
}
