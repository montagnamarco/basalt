using Basalt.Core.Settings;
using Basalt.Workspace.CodeStyle;

namespace Basalt.Shell.Controls;

/// <summary>
/// The indentation an .editorconfig gives this file, in the editor itself.
/// </summary>
/// <remarks>
/// Settings gives every editor the same indentation; the solution's .editorconfig may give a file
/// another, and Tab, auto-indent and the width of a tab character must agree with what the
/// formatter lays out for that file. The files are read on the thread pool and only what a file
/// decided is applied, so a file without an .editorconfig keeps exactly the user's settings.
/// </remarks>
public sealed partial class CodeEditor
{
    private async Task ApplyEditorConfigIndentationAsync(IdeSettings settings)
    {
        var path = _document.FilePath;

        if (string.IsNullOrEmpty(path) || !Path.IsPathRooted(path)) return;

        var snapshot = CodeStyleCatalog.Snapshot(settings);
        var style = await Task.Run(() => EffectiveCodeStyle.Resolve(path, snapshot)).ConfigureAwait(true);

        if (style.FromEditorConfig.Contains("indent_size") || style.FromEditorConfig.Contains("tab_width"))
            _editor.Options.IndentationSize = style.IndentSize;

        if (style.FromEditorConfig.Contains("indent_style"))
            _editor.Options.ConvertTabsToSpaces = !style.UseTabs;
    }
}
