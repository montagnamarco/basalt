using Basalt.Shell.Controls;
using Basalt.Workspace;

namespace Basalt.Shell;

public partial class MainWindow
{
    private async Task ShowDataSetSchemaOutlineAsync(CodeEditor editor)
    {
        var document = editor.Document;
        if (!IsVisible || !ViewModel.OpenDocuments.Contains(document)
            || !string.Equals(Path.GetExtension(document.FilePath), ".xsd", StringComparison.OrdinalIgnoreCase))
            return;

        var fileName = Path.GetFileName(document.FilePath);
        var captured = editor.TryCaptureTextSnapshot(DataSetSchemaOutlineReader.MaximumInputCharacters, out var text);
        DataSetSchemaOutlineDialog dialog;
        if (captured)
            dialog = new DataSetSchemaOutlineDialog(fileName, text);
        else
            dialog = DataSetSchemaOutlineDialog.ForUnavailable(fileName, DataSetSchemaOutlineUnavailableReason.TooLarge);

        await dialog.ShowDialog(this);
    }
}
