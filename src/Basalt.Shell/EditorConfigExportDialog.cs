using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Basalt.Core.Localization;
using Basalt.Core.Settings;

namespace Basalt.Shell;

/// <summary>What exporting the code style would do to the solution's .editorconfig, shown before it is written.</summary>
/// <param name="Path">The file that would be written.</param>
/// <param name="Exists">Whether it exists already; if not it would be created.</param>
/// <param name="Merge">The text the file would have afterwards, and what changed in it.</param>
internal sealed record EditorConfigExportPreview(string Path, bool Exists, EditorConfigMerge Merge);

/// <summary>
/// The confirmation before an .editorconfig is written: the lines that would be added or changed,
/// and the file the way it would read afterwards.
/// </summary>
internal sealed class EditorConfigExportDialog : Window
{
    /// <summary>Whether the user chose to write the file.</summary>
    public bool Confirmed { get; private set; }

    public EditorConfigExportDialog(EditorConfigExportPreview preview)
    {
        Title = Localizer.Get(StringKeys.CodeStyleExportTitle);
        Width = 720;
        Height = 560;
        MinWidth = 480;
        MinHeight = 360;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var changes = preview.Merge.Changes;
        var added = changes.Count(change => change.Kind == EditorConfigChangeKind.Added);
        var updated = changes.Count(change => change.Kind == EditorConfigChangeKind.Updated);
        var removed = changes.Count(change => change.Kind == EditorConfigChangeKind.Removed);
        var unchanged = changes.Count(change => change.Kind == EditorConfigChangeKind.Unchanged);

        var summary = new TextBlock
        {
            Text = preview.Exists
                ? Localizer.Get(StringKeys.CodeStyleExportSummary, preview.Path, added, updated, removed, unchanged)
                : Localizer.Get(StringKeys.CodeStyleExportNewFile, preview.Path),
            TextWrapping = TextWrapping.Wrap
        };

        var changed = new TextBox
        {
            Name = "ExportChanges",
            Text = string.Join('\n', changes
                .Where(change => change.Kind != EditorConfigChangeKind.Unchanged)
                .Select(Describe)),
            IsReadOnly = true,
            AcceptsReturn = true,
            FontFamily = new FontFamily("Menlo,Consolas,DejaVu Sans Mono,monospace"),
            FontSize = 12,
            Height = 180
        };

        var result = new TextBox
        {
            Name = "ExportResult",
            Text = preview.Merge.Text,
            IsReadOnly = true,
            AcceptsReturn = true,
            FontFamily = new FontFamily("Menlo,Consolas,DejaVu Sans Mono,monospace"),
            FontSize = 12
        };

        var write = new Button { Name = "ExportWrite", Content = Localizer.Get(StringKeys.CodeStyleExportWrite), IsDefault = true };
        write.Click += (_, _) =>
        {
            Confirmed = true;
            Close();
        };

        var cancel = new Button { Content = Localizer.Get(StringKeys.ButtonCancel), IsCancel = true };
        cancel.Click += (_, _) => Close();

        var buttons = DialogButtons.Row(write, cancel);

        var layout = new DockPanel { Margin = new Thickness(20), LastChildFill = true };

        DockPanel.SetDock(buttons, Avalonia.Controls.Dock.Bottom);
        buttons.Margin = new Thickness(0, 12, 0, 0);

        var top = new StackPanel { Spacing = 8 };
        top.Children.Add(summary);
        top.Children.Add(changed);
        DockPanel.SetDock(top, Avalonia.Controls.Dock.Top);

        layout.Children.Add(buttons);
        layout.Children.Add(top);
        layout.Children.Add(result);

        Content = layout;
    }

    private static string Describe(EditorConfigChange change) => change.Kind switch
    {
        EditorConfigChangeKind.Added => Localizer.Get(StringKeys.CodeStyleChangeAdded, change.Key, change.NewValue),
        EditorConfigChangeKind.Removed => Localizer.Get(StringKeys.CodeStyleChangeRemoved, change.Key, change.OldValue),
        _ => Localizer.Get(StringKeys.CodeStyleChangeUpdated, change.Key, change.NewValue, change.OldValue)
    };
}
