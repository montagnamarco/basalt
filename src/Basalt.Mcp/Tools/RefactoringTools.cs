using System.Text.Json.Nodes;
using Basalt.Mcp.Protocol;
using Basalt.Mcp.Workspace;
using Basalt.Workspace;
using Basalt.Workspace.Ai;
using Basalt.Workspace.Refactoring;

namespace Basalt.Mcp.Tools;

/// <summary>
/// The IDE's refactorings. Each answers with a diff and writes it only when
/// asked to, so a caller can look before a change that spans files.
/// </summary>
internal sealed class RefactoringTools(WorkspaceSession session, ChangeApplier changes)
{
    private RoslynLanguageService Roslyn => session.Roslyn;

    public IEnumerable<McpTool> Create()
    {
        yield return AtPosition("rename_symbol", "Rename a symbol",
            "Rename the symbol at a position everywhere in the solution, Razor views included.",
            (path, position, arguments, ct) => Roslyn.PreviewRenameAsync(path, position, arguments.Text("new_name"), ct),
            ("new_name", Schema.Text("The new name.")));

        yield return AtPosition("inline_variable", "Inline a variable",
            "Replace the local variable at a position with its value and remove it.",
            (path, position, _, ct) => Roslyn.PreviewInlineVariableAsync(path, position, ct));

        yield return AtPosition("generate_constructor", "Generate a constructor",
            "Add a constructor that sets the fields and properties of the type at a position.",
            (path, position, _, ct) => Roslyn.PreviewGenerateConstructorAsync(path, position, ct));

        yield return AtPosition("generate_property", "Generate a property",
            "Add a property for the field at a position.",
            (path, position, _, ct) => Roslyn.PreviewGeneratePropertyAsync(path, position, ct));

        yield return AtPosition("move_type_to_file", "Move a type to its own file",
            "Move the type at a position to a file named after it.",
            (path, position, _, ct) => Roslyn.PreviewMoveTypeToFileAsync(path, position, ct));

        yield return AtPosition("convert_conditional", "Convert If and Select Case",
            "Turn the If chain at a position into Select Case, or the reverse.",
            (path, position, _, ct) => Roslyn.PreviewConvertConditionalAsync(path, position, ct));

        yield return ChangeSignature();

        yield return OnExpression("extract_variable", "Extract a variable",
            "Put an expression in a new local variable.",
            Roslyn.PreviewExtractVariableAsync);

        yield return OnExpression("extract_constant", "Extract a constant",
            "Put a literal value in a new constant.",
            Roslyn.PreviewExtractConstantAsync);

        yield return ExtractMethod();

        yield return OnFile("organize_imports", "Organize Imports",
            "Sort the Imports of a .vb file, or the @Imports of a .vbhtml view, and remove the unused ones.",
            (path, _, ct) => Roslyn.PreviewTidyImportsAsync(path, ct));

        yield return OnFile("add_import", "Add an Imports",
            "Add the Imports that makes a type name resolve in a file.",
            (path, arguments, ct) => Roslyn.PreviewAddImportAsync(path, arguments.Text("type_name"), ct),
            ("type_name", Schema.Text("The type's short name, for example StringBuilder.")));

        yield return OnFile("format_file", "Format a file",
            "Format a .vb file or a Razor template with the IDE's formatter: indentation, spacing and keyword casing.",
            FormatAsync);

        yield return new McpTool("list_code_actions", "List quick fixes",
            "List the compiler's fixes and refactorings offered at a position. Run one with apply_code_action.",
            TextPosition.Schema(), ListActionsAsync);

        yield return AtPosition("apply_code_action", "Run a quick fix",
            "Run a fix or refactoring listed by list_code_actions at the same position.",
            RunActionAsync,
            ("title", Schema.Text("The exact title from list_code_actions.")));
    }

    private McpTool AtPosition(
        string name, string title, string description,
        Func<string, int, ToolArguments, CancellationToken, Task<RefactoringPreview>> preview,
        params (string Name, JsonObject Schema)[] more)
    {
        var schema = TextPosition.Schema([.. more, Schema.Apply()]);
        Require(schema, more.Select(argument => argument.Name));

        return Refactoring(name, title, description, schema, (path, text, arguments, ct) =>
            preview(path, TextPosition.Find(text, arguments), arguments, ct));
    }

    private McpTool OnExpression(
        string name, string title, string description,
        Func<string, int, int, string, CancellationToken, Task<RefactoringPreview>> preview)
    {
        var schema = Schema.Object(
            [Schema.Path(),
             ("line", Schema.Integer("Line of the expression, 1-based.")),
             ("expression", Schema.Text("The expression, exactly as written on that line.")),
             ("name", Schema.Text("Name of what is extracted.")),
             Schema.Apply()],
            "path", "line", "expression", "name");

        return Refactoring(name, title, description, schema, (path, text, arguments, ct) =>
        {
            var (start, length) = TextPosition.FindExpression(text, arguments.Integer("line"), arguments.Text("expression"));
            return preview(path, start, length, arguments.Text("name"), ct);
        });
    }

    private McpTool OnFile(
        string name, string title, string description,
        Func<string, ToolArguments, CancellationToken, Task<RefactoringPreview>> preview,
        params (string Name, JsonObject Schema)[] more)
    {
        var schema = Schema.Object([Schema.Path(), .. more, Schema.Apply()], "path");
        Require(schema, more.Select(argument => argument.Name));

        return Refactoring(name, title, description, schema, (path, _, arguments, ct) => preview(path, arguments, ct));
    }

    private McpTool ExtractMethod()
    {
        var schema = Schema.Object(
            [Schema.Path(),
             ("start_line", Schema.Integer("First line to extract, 1-based.")),
             ("end_line", Schema.Integer("Last line to extract, inclusive.")),
             ("name", Schema.Text("Name of the new method.")),
             Schema.Apply()],
            "path", "start_line", "end_line", "name");

        return Refactoring("extract_method", "Extract a method",
            "Move whole statements into a new method and call it in their place.", schema,
            (path, text, arguments, ct) =>
            {
                var (start, length) = TextPosition.FindLines(
                    text, arguments.Integer("start_line"), arguments.Integer("end_line"));

                return Roslyn.PreviewExtractMethodAsync(path, start, length, arguments.Text("name"), ct);
            });
    }

    private McpTool ChangeSignature()
    {
        var added = Schema.Object(
            [("name", Schema.Text("Parameter name.")),
             ("type", Schema.Text("Parameter type, in Visual Basic.")),
             ("argument", Schema.Text("What existing calls pass, in Visual Basic."))],
            "name", "type", "argument");

        return AtPosition("change_signature", "Change a method's parameters",
            "Reorder, remove or add parameters of the method at a position and update every call.",
            async (path, position, arguments, ct) =>
            {
                var current = await Roslyn.GetParametersAsync(path, position, ct).ConfigureAwait(false);
                return await Roslyn
                    .PreviewChangeSignatureAsync(path, position, SignatureFrom(arguments, current), ct)
                    .ConfigureAwait(false);
            },
            ("keep", Schema.Texts("Names of the existing parameters to keep, in the new order. Others are removed.")),
            ("add", Schema.List("Parameters to add at the end; may be empty.", added)));
    }

    private static SignatureChange SignatureFrom(
        ToolArguments arguments, IReadOnlyList<(string Name, string Type)> current)
    {
        var order = new List<int>();

        foreach (var name in arguments.Texts("keep"))
        {
            var index = current.ToList()
                .FindIndex(parameter => parameter.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

            if (index < 0)
            {
                throw new AiToolException(
                    $"There is no parameter '{name}'. The method has: {string.Join(", ", current.Select(parameter => parameter.Name))}.");
            }

            order.Add(index);
        }

        var added = arguments.Values["add"]!.AsArray()
            .Select(node => new ToolArguments(node!.AsObject()))
            .Select(parameter => (parameter.Text("name"), parameter.Text("type"), parameter.Text("argument")))
            .ToList();

        return new SignatureChange(order, added);
    }

    private McpTool Refactoring(
        string name, string title, string description, JsonObject schema,
        Func<string, string, ToolArguments, CancellationToken, Task<RefactoringPreview>> preview) =>
        new(name, title, $"{description} Returns the diff; writes it when apply is true.", schema,
            async (arguments, progress, ct) =>
            {
                if (!session.IsLoaded) progress.Report("Loading the solution");

                var (document, _) = await session.OpenDocumentAsync(arguments.Text("path"), ct).ConfigureAwait(false);
                var result = await preview(document.FilePath, document.Text, arguments, ct).ConfigureAwait(false);

                return await changes.FinishAsync(result, arguments.Flag("apply"), ct).ConfigureAwait(false);
            })
        {
            CanApply = true,
            IsDestructive = true,
            IsReviewed = true
        };

    private async Task<RefactoringPreview> FormatAsync(string path, ToolArguments arguments, CancellationToken ct)
    {
        var (document, language) = await session.OpenDocumentAsync(path, ct).ConfigureAwait(false);

        if (language.Formatting is not { } formatter)
            throw new AiToolException($"{language.Identity.DisplayName} files have no formatter.");

        var formatted = await formatter.FormatDocumentAsync(document, ct).ConfigureAwait(false);

        return new RefactoringPreview("Format",
            formatted.Changed ? [new FileChangePreview(path, document.Text, formatted.Text)] : []);
    }

    private async Task<McpToolResult> ListActionsAsync(
        ToolArguments arguments, ProgressReporter progress, CancellationToken ct)
    {
        if (!session.IsLoaded) progress.Report("Loading the solution");

        var (document, _) = await session.OpenDocumentAsync(arguments.Text("path"), ct).ConfigureAwait(false);
        var position = TextPosition.Find(document.Text, arguments);
        var actions = await Roslyn.GetQuickActionsAsync(document.FilePath, position, ct).ConfigureAwait(false);

        return new McpToolResult(actions.Count == 0
            ? "Nothing is offered at that position."
            : string.Join('\n', actions.Select(action => action.Title).Distinct()));
    }

    private async Task<RefactoringPreview> RunActionAsync(
        string path, int position, ToolArguments arguments, CancellationToken ct)
    {
        var title = arguments.Text("title");
        var actions = await Roslyn.GetQuickActionsAsync(path, position, ct).ConfigureAwait(false);

        var action = actions.FirstOrDefault(candidate => candidate.Title == title)
            ?? throw new AiToolException($"'{title}' is not offered there. Call list_code_actions again.");

        return await Roslyn.PreviewQuickActionAsync(path, action, ct).ConfigureAwait(false);
    }

    private static void Require(JsonObject schema, IEnumerable<string> names)
    {
        var required = schema["required"]!.AsArray();
        foreach (var name in names) required.Add(name);
    }
}
