using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Basalt.Core.Localization;
using Basalt.Core.Settings;
using Basalt.Shell.Controls;
using Basalt.Workspace.CodeStyle;

namespace Basalt.Shell;

/// <summary>How exporting to the solution's .editorconfig ended.</summary>
internal enum ExportOutcome { NoSolution, Nothing, Cancelled, Written, Failed }

/// <summary>
/// The Code Style page of Settings, modelled on Visual Studio's Text Editor > Basic > Code Style.
///
/// What is chosen here are the user's defaults. An .editorconfig in the solution wins where it sets
/// the same option, and the page says so on the rows it affects: which file decides is read in the
/// background, as the formatter reads it, and the rows are marked when the answer arrives.
/// </summary>
internal sealed class CodeStylePage
{
    private static readonly CodeStyleSeverity[] Severities =
        [CodeStyleSeverity.Silent, CodeStyleSeverity.Suggestion, CodeStyleSeverity.Warning, CodeStyleSeverity.Error];

    private readonly IdeSettings _settings;
    private readonly Action<Action> _apply;
    private readonly string? _solutionPath;
    private readonly Func<EditorConfigExportPreview, Task<bool>> _confirm;

    /// <summary>The "set by .editorconfig" line under each row, by the key the row is for.</summary>
    private readonly Dictionary<string, TextBlock> _notes = new(StringComparer.Ordinal);

    private readonly TextBlock _banner = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _exportStatus = new() { FontSize = 11, Opacity = 0.75, TextWrapping = TextWrapping.Wrap };

    /// <param name="settings">The settings being edited.</param>
    /// <param name="apply">Runs a change and saves it, as the window does for every setting.</param>
    /// <param name="solutionPath">The open solution or project, or null when none is open.</param>
    /// <param name="confirm">Asks the user to confirm an export; the window shows a dialog, a test answers.</param>
    public CodeStylePage(
        IdeSettings settings, Action<Action> apply, string? solutionPath,
        Func<EditorConfigExportPreview, Task<bool>> confirm)
    {
        _settings = settings;
        _apply = apply;
        _solutionPath = solutionPath;
        _confirm = confirm;
    }

    /// <summary>Completes when the .editorconfig files have been read and the rows marked. For tests.</summary>
    public Task OverridesLoaded { get; private set; } = Task.CompletedTask;

    /// <summary>The solution's folder, where the .editorconfig is read and written.</summary>
    private string? SolutionDirectory =>
        _solutionPath is not { Length: > 0 } path ? null
        : Directory.Exists(path) ? path
        : Path.GetDirectoryName(path);

    private string? EditorConfigPath =>
        SolutionDirectory is { } directory ? Path.Combine(directory, ".editorconfig") : null;

    public Control Build()
    {
        var page = new StackPanel { Spacing = Spacing.Normal };

        page.Children.Add(SettingsWindow.Hint(Localizer.Get(StringKeys.CodeStyleIntro)));
        page.Children.Add(_banner);

        page.Children.Add(Heading(Localizer.Get(StringKeys.CodeStyleGroupFormatting)));
        AddFormatting(page);

        foreach (var group in Enum.GetValues<CodeStyleGroup>())
        {
            page.Children.Add(Heading(Localizer.Get("CodeStyle_Group_" + group)));

            foreach (var option in CodeStyleCatalog.In(group)) page.Children.Add(OptionRow(option));
        }

        page.Children.Add(ExportRow());

        OverridesLoaded = LoadOverridesAsync();

        return page;
    }

    private void AddFormatting(StackPanel page)
    {
        page.Children.Add(Noted("indent_size", SettingsWindow.Number(
            Localizer.Get(StringKeys.CodeStyleIndentSize), _settings.Editor.IndentationSize, 1, 16,
            value => _apply(() => _settings.Editor.IndentationSize = (int)value))));

        page.Children.Add(Noted("indent_style", SettingsWindow.Switch(
            Localizer.Get(StringKeys.CodeStyleInsertSpaces), _settings.Editor.ConvertTabsToSpaces,
            value => _apply(() => _settings.Editor.ConvertTabsToSpaces = value))));

        page.Children.Add(SettingsWindow.Switch(
            Localizer.Get(StringKeys.CodeStylePrettyListing), _settings.Editor.FormatWhileTyping,
            value => _apply(() => _settings.Editor.FormatWhileTyping = value),
            Localizer.Get(StringKeys.CodeStylePrettyListingNote)));

        page.Children.Add(Noted("end_of_line", EndOfLineRow()));

        page.Children.Add(Noted("trim_trailing_whitespace", SettingsWindow.Switch(
            Localizer.Get(StringKeys.CodeStyleTrimTrailing), _settings.CodeStyle.TrimTrailingWhitespace,
            value => _apply(() => _settings.CodeStyle.TrimTrailingWhitespace = value))));

        page.Children.Add(Noted("insert_final_newline", SettingsWindow.Switch(
            Localizer.Get(StringKeys.CodeStyleFinalNewline), _settings.CodeStyle.InsertFinalNewline,
            value => _apply(() => _settings.CodeStyle.InsertFinalNewline = value))));
    }

    private Control EndOfLineRow()
    {
        string[] values = ["", "lf", "crlf"];
        string[] labels =
        [
            Localizer.Get(StringKeys.CodeStyleEndOfLineKeep),
            Localizer.Get(StringKeys.CodeStyleEndOfLineLf),
            Localizer.Get(StringKeys.CodeStyleEndOfLineCrLf)
        ];

        var chosen = Math.Max(0, Array.IndexOf(values, _settings.CodeStyle.EndOfLine));

        var combo = new ComboBox
        {
            Name = "Option_end_of_line",
            ItemsSource = labels,
            SelectedIndex = chosen,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedIndex >= 0)
                _apply(() => _settings.CodeStyle.EndOfLine = values[combo.SelectedIndex]);
        };

        return SettingsWindow.Labelled(Localizer.Get(StringKeys.CodeStyleEndOfLine), combo, null);
    }

    /// <summary>One option: its label, its value, its severity, and the note a project file may add.</summary>
    private Control OptionRow(CodeStyleOption option)
    {
        var current = _settings.CodeStyle.Get(option);

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,210,150"), ColumnSpacing = Spacing.Normal };

        var label = new TextBlock
        {
            Text = Localizer.Get(option.LabelKey),
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12
        };

        Grid.SetColumn(label, 0);
        row.Children.Add(label);

        ComboBox? valueBox = null;
        ComboBox? severityBox = null;

        void Save()
        {
            var value = valueBox is null ? option.DefaultValue : option.Values[valueBox.SelectedIndex];
            CodeStyleSeverity? severity = severityBox is null ? null : Severities[severityBox.SelectedIndex];

            _apply(() => _settings.CodeStyle.Set(option, new CodeStyleChoice(value, severity)));
        }

        if (option.IsBoolean && option.DefaultSeverity is null)
        {
            // A plain yes or no with no severity, such as sorting System first: a check box says it better.
            var box = new CheckBox { Name = "Option_" + option.Key, IsChecked = current.Value == "true" };

            box.IsCheckedChanged += (_, _) =>
                _apply(() => _settings.CodeStyle.Set(option,
                    new CodeStyleChoice(box.IsChecked == true ? "true" : "false", null)));

            Grid.SetColumn(box, 1);
            row.Children.Add(box);
        }

        if (!option.IsSeverityOnly && !(option.IsBoolean && option.DefaultSeverity is null))
        {
            valueBox = new ComboBox
            {
                Name = "Option_" + option.Key + "_Value",
                ItemsSource = option.Values.Select(value => ValueLabel(option, value)).ToList(),
                SelectedIndex = Math.Max(0, option.Values.ToList().IndexOf(current.Value)),
                HorizontalAlignment = HorizontalAlignment.Stretch
            };

            valueBox.SelectionChanged += (_, _) =>
            {
                if (valueBox.SelectedIndex >= 0) Save();
            };

            Grid.SetColumn(valueBox, 1);
            row.Children.Add(valueBox);
        }

        if (option.DefaultSeverity is not null)
        {
            severityBox = new ComboBox
            {
                Name = "Option_" + option.Key + "_Severity",
                ItemsSource = Severities.Select(SeverityLabel).ToList(),
                SelectedIndex = Array.IndexOf(Severities, current.Severity ?? CodeStyleSeverity.Silent),
                HorizontalAlignment = HorizontalAlignment.Stretch
            };

            severityBox.SelectionChanged += (_, _) =>
            {
                if (severityBox.SelectedIndex >= 0) Save();
            };

            Grid.SetColumn(severityBox, 2);
            row.Children.Add(severityBox);
        }

        return Noted(NoteKey(option), row);
    }

    private static string ValueLabel(CodeStyleOption option, string value)
    {
        if (option.IsBoolean && option.Group == CodeStyleGroup.Naming)
            return Localizer.Get(value == "true" ? "CodeStyle_Value_enforce" : "CodeStyle_Value_off");

        return Localizer.Get("CodeStyle_Value_" + value);
    }

    private static string SeverityLabel(CodeStyleSeverity severity) =>
        Localizer.Get("CodeStyle_Severity_" + CodeStyleChoice.SeverityName(severity));

    /// <summary>The key a row is looked up by: a naming rule is several lines, of which the severity decides.</summary>
    private static string NoteKey(CodeStyleOption option) =>
        option.Naming is null ? option.Key : option.Key + ".severity";

    /// <summary>Puts the row above an empty note line that "set by .editorconfig" is written into.</summary>
    private Control Noted(string key, Control row)
    {
        var note = new TextBlock
        {
            Name = "Note_" + key,
            FontSize = 11,
            Foreground = Brushes.DarkOrange,
            IsVisible = false
        };

        _notes[key] = note;

        return new StackPanel { Spacing = 2, Children = { row, note } };
    }

    private static Control Heading(string text) => new TextBlock
    {
        Text = text,
        FontWeight = FontWeight.SemiBold,
        Margin = new Thickness(0, Spacing.Loose, 0, 0)
    };

    /// <summary>Reads the .editorconfig files that apply to the solution and marks the rows they decide.</summary>
    private async Task LoadOverridesAsync()
    {
        if (SolutionDirectory is not { } directory)
        {
            _banner.Text = Localizer.Get(StringKeys.CodeStyleNoSolution);
            _banner.Opacity = 0.7;
            return;
        }

        // The probe is a Visual Basic file in the solution folder: files in a subfolder may be
        // governed by a nearer .editorconfig, which the formatter reads for the file itself.
        var probe = Path.Combine(directory, "Probe.vb");
        var settings = CodeStyleCatalog.Snapshot(_settings);

        var style = await Task.Run(() => EffectiveCodeStyle.Resolve(probe, settings)).ConfigureAwait(true);

        var marked = 0;

        foreach (var (key, note) in _notes)
        {
            if (!style.FromEditorConfig.Contains(key)) continue;

            // The value the file gives, so the user sees what is in force, not just that something is.
            note.Text = Localizer.Get(StringKeys.CodeStyleSetByEditorConfig, style.Get(key));
            note.IsVisible = true;
            marked++;
        }

        if (style.Files.Count > 0)
        {
            _banner.Text = Localizer.Get(StringKeys.CodeStyleEditorConfigFound, style.Files[0], marked);
        }
    }

    private Control ExportRow()
    {
        var button = new Button
        {
            Name = "ExportEditorConfig",
            Content = Localizer.Get(StringKeys.CodeStyleExportButton),
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, Spacing.Loose, 0, 0)
        };

        button.Click += async (_, _) => await ExportAsync().ConfigureAwait(true);

        return new StackPanel
        {
            Spacing = Spacing.Tight,
            Children = { button, SettingsWindow.Hint(Localizer.Get(StringKeys.CodeStyleExportNote)), _exportStatus }
        };
    }

    /// <summary>
    /// Writes the chosen options into the solution folder's .editorconfig after the user confirmed
    /// what would change. The file is edited in place: its other lines and comments are kept.
    /// </summary>
    public async Task<ExportOutcome> ExportAsync()
    {
        if (EditorConfigPath is not { } path)
        {
            _exportStatus.Text = Localizer.Get(StringKeys.CodeStyleExportNoSolution);
            return ExportOutcome.NoSolution;
        }

        var settings = CodeStyleCatalog.Snapshot(_settings);
        EditorConfigExportPreview preview;

        // This runs from an async void click handler: an exception that escaped it would end the IDE,
        // and a file another program holds or the user may not read is an ordinary case.
        try
        {
            preview = await Task.Run(() => PreviewExport(path, settings)).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _exportStatus.Text = Localizer.Get(StringKeys.CodeStyleExportReadFailed, path, ex.Message);
            return ExportOutcome.Failed;
        }

        if (preview.Exists && !preview.Merge.HasChanges)
        {
            _exportStatus.Text = Localizer.Get(StringKeys.CodeStyleExportNothing, path);
            return ExportOutcome.Nothing;
        }

        if (!await _confirm(preview).ConfigureAwait(true)) return ExportOutcome.Cancelled;

        try
        {
            await Task.Run(() => EditorConfigText.WriteFile(path, preview.Merge.Text)).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _exportStatus.Text = Localizer.Get(StringKeys.CodeStyleExportFailed, path, ex.Message);
            return ExportOutcome.Failed;
        }

        _exportStatus.Text = Localizer.Get(StringKeys.CodeStyleExportDone, path);

        // The file now decides these options, so the rows say so.
        OverridesLoaded = LoadOverridesAsync();

        return ExportOutcome.Written;
    }

    private static EditorConfigExportPreview PreviewExport(string path, IdeSettings settings)
    {
        var existing = EditorConfigText.ReadFile(path);

        var merge = EditorConfigText.Merge(
            existing,
            CodeStyleCatalog.ExportSection,
            CodeStyleCatalog.ForExport(settings),
            CodeStyleCatalog.RetiredKeys(settings),
            startsTree: !EditorConfigText.HasParentFile(Path.GetDirectoryName(path)!));

        return new EditorConfigExportPreview(path, existing is not null, merge);
    }
}
