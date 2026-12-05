using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Basalt.Core.Localization;
using Basalt.Shell.Controls;
using Basalt.Workspace.Ai;
using CommunityToolkit.Mvvm.Input;

namespace Basalt.Shell;

public partial class MainWindow
{
    private AsyncRelayCommand? _compareDocumentWithDiskCommand;

    private AsyncRelayCommand CompareDocumentWithDiskCommand => _compareDocumentWithDiskCommand ??=
        new AsyncRelayCommand(CompareActiveDocumentWithDiskAsync, () => ViewModel.ActiveDocument is not null);

    private async Task CompareActiveDocumentWithDiskAsync()
    {
        if (ViewModel.ActiveDocument is not { } document) return;

        var path = document.FilePath;
        var editorText = document.Text;
        var fileName = Path.GetFileName(path);
        IReadOnlyList<DiffLine> lines = [];
        string? note = null;

        try
        {
            var diskText = await File.ReadAllTextAsync(path);
            (lines, note) = await BuildDocumentDiffAsync(fileName, diskText, editorText);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            note = Localizer.Get(StringKeys.DocumentCompareReadFailed, exception.Message);
        }

        if (!ViewModel.OpenDocuments.Contains(document) || document.FilePath != path) return;

        await CreateDocumentDiffWindow(Localizer.Get(StringKeys.DocumentCompareTitle, fileName), lines, note)
            .ShowDialog(this);
    }

    private static async Task<(IReadOnlyList<DiffLine> Lines, string? Note)> BuildDocumentDiffAsync(
        string fileName, string before, string after)
    {
        var lines = await Task.Run(() => DiffView.Parse(TextDiff.Unified(fileName, before, after)));
        var note = lines.Count == 0 && !string.Equals(before, after, StringComparison.Ordinal)
            ? Localizer.Get(StringKeys.DocumentCompareLineEndings)
            : null;
        return (lines, note);
    }

    private static Window CreateDocumentDiffWindow(string title, IReadOnlyList<DiffLine> lines, string? note)
    {
        var diff = new DiffView();
        if (note is null)
            diff.Show(lines);
        else
            diff.ShowError(note);

        return new Window
        {
            Title = title,
            Width = 780,
            Height = 480,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new ScrollViewer
            {
                Content = diff,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            }
        };
    }
}
