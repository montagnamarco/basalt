using AvaloniaEdit.Document;
using Basalt.Shell.ViewModels;

namespace Basalt.Shell.Controls;

public sealed partial class CodeEditor
{
    private static TextDocument CreateInitialTextDocument(EditorDocumentViewModel document)
    {
        var history = document.TakeInitialHistory();
        if (history is not { } initial) return new TextDocument(document.Text);

        // Construct native history here on the editor thread, before text-change observers are attached.
        var textDocument = new TextDocument(initial.Original);
        textDocument.Replace(0, textDocument.TextLength, initial.Updated);
        return textDocument;
    }
}
