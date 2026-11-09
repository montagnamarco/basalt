namespace Basalt.Shell.Controls;

public sealed partial class CodeEditor
{
    internal bool TryCaptureTextSnapshot(int maximumCharacters, out string text)
    {
        text = "";
        if (_editor.Document.TextLength > maximumCharacters) return false;

        text = _editor.Document.Text;
        return true;
    }
}
