namespace Basalt.Shell.ViewModels;

public partial class MainWindowViewModel
{
    internal EditorDocumentViewModel OpenEmbeddedDebugSource(string path, string text)
    {
        var document = FindOpenDocument(path, inDesigner: false);
        if (document is { IsEmbeddedDebugSource: true } && document.Text != text)
        {
            CloseDocument(document);
            document = null;
        }

        if (document is null)
        {
            document = new EditorDocumentViewModel(path, text, isReadOnly: true)
            {
                IsEmbeddedDebugSource = true
            };
            OpenDocuments.Add(document);
        }

        ActivateDocument(document);
        return document;
    }
}
