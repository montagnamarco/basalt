using Avalonia.VisualTree;
using Basalt.Shell.Controls;

namespace Basalt.Shell;

public partial class MainWindow
{
    /// <summary>
    /// Carries out what the editor's context menu asked for.
    ///
    /// The commands are the window's, not the editor's: navigation needs the
    /// solution, and the assistant needs the panel.
    /// </summary>
    private async Task RunEditorCommandAsync(EditorCommand command, CodeEditor editor)
    {
        if (command == EditorCommand.PreviewDataSetSchema)
        {
            await ShowDataSetSchemaOutlineAsync(editor);
            return;
        }

        var text = editor.GetVisualDescendants().OfType<AvaloniaEdit.TextEditor>()
            .FirstOrDefault();

        if (text is null) return;

        // The editor the menu was opened on, for as long as the command runs.
        // Nineteen of these commands call helpers that look the editor up
        // through ActiveDocument, and a right click does not change which
        // document is active: with more than one file open they acted on the
        // wrong one.
        _actingEditor = editor;

        try
        {

            switch (command)
            {
                case EditorCommand.Cut:
                    text.Cut();
                    break;

                case EditorCommand.Copy:
                    text.Copy();
                    break;

                case EditorCommand.Paste:
                    text.Paste();
                    break;

                case EditorCommand.SelectAll:
                    text.SelectAll();
                    break;

                case EditorCommand.GoToDefinition:
                    await GoToDefinitionAsync();
                    break;

                case EditorCommand.FindReferences:
                    await FindReferencesAsync();
                    break;

                case EditorCommand.FormatDocument:
                    await ViewModel.FormatDocumentCommand.ExecuteAsync(null);
                    break;

                case EditorCommand.FormatSelection:
                    await editor.FormatCurrentLineAsync();
                    break;

                case EditorCommand.ToggleBreakpoint:
                    await ToggleBreakpointAtCaretAsync();
                    break;

                case EditorCommand.RunToHere when ViewModel.OpenDocuments.Contains(editor.Document):
                    await RunToLineAsync(editor.FilePath, text.TextArea.Caret.Line);
                    break;

                case EditorCommand.ExplainWithAssistant:
                case EditorCommand.AskAssistant:
                    ShowTool(_factory.Assistant);
                    break;

                case EditorCommand.Rename:
                    await RenameSymbolAsync();
                    break;

                case EditorCommand.QuickActions:
                    await ShowQuickActionsAsync();
                    break;

                case EditorCommand.ExtractVariable:
                    await ExtractVariableAsync();
                    break;

                case EditorCommand.ExtractMethod:
                    await ExtractMethodAsync();
                    break;

                case EditorCommand.ExtractConstant:
                    await ExtractConstantAsync();
                    break;

                case EditorCommand.InlineVariable:
                    await InlineVariableAsync();
                    break;

                case EditorCommand.ConvertConditional:
                    await ConvertConditionalAsync();
                    break;

                case EditorCommand.GenerateConstructor:
                    await GenerateConstructorAsync();
                    break;

                case EditorCommand.GenerateProperty:
                    await GeneratePropertyAsync();
                    break;

                case EditorCommand.MoveTypeToFile:
                    await MoveTypeToFileAsync();
                    break;

                case EditorCommand.ChangeSignature:
                    await ChangeSignatureAsync();
                    break;

                case EditorCommand.AddImport:
                    await AddImportAsync();
                    break;

                case EditorCommand.ExtractPartial:
                    await ExtractPartialAsync();
                    break;

                case EditorCommand.TidyImports:
                    await TidyImportsAsync();
                    break;
            }
        }
        finally
        {
            _actingEditor = null;
        }
    }
}
