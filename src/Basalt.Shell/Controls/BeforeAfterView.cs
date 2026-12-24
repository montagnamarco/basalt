using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;

namespace Basalt.Shell.Controls;

/// <summary>A line of each side, level with each other. A side without a counterpart is null.</summary>
internal sealed record BeforeAfterRow(int? OldLine, string? OldText, int? NewLine, string? NewText)
{
    /// <summary>Stands for the unchanged lines left out between two changes.</summary>
    public static BeforeAfterRow Gap { get; } = new(null, null, null, null);

    /// <summary>Whether the sides differ; an unchanged line has a number on both and one text.</summary>
    public bool IsChanged => OldLine is null || NewLine is null || OldText != NewText;
}

/// <summary>
/// A change as the file before and the file after, side by side.
///
/// Long lines wrap rather than scroll: one row holds both sides, so they stay
/// level without two scroll bars to keep in step.
/// </summary>
internal sealed class BeforeAfterView : UserControl
{
    private static readonly FontFamily CodeFont = new("Menlo,Consolas,DejaVu Sans Mono,monospace");

    public BeforeAfterView(string unifiedDiff)
    {
        Rows = Pair(DiffView.Parse(unifiedDiff));

        Content = new ItemsControl
        {
            ItemsSource = Rows,
            ItemTemplate = new FuncDataTemplate<BeforeAfterRow>((row, _) => BuildRow(row)),
            ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel())
        };
    }

    internal IReadOnlyList<BeforeAfterRow> Rows { get; }

    /// <summary>
    /// Sets each run of removed lines beside the run of added lines that
    /// follows it, which is how a replaced line reads as one change.
    /// </summary>
    internal static IReadOnlyList<BeforeAfterRow> Pair(IReadOnlyList<DiffLine> lines)
    {
        var rows = new List<BeforeAfterRow>();
        var removed = new List<DiffLine>();
        var added = new List<DiffLine>();

        foreach (var line in lines)
        {
            if (line.Kind == DiffLineKind.Removed)
            {
                if (added.Count > 0) AddChange();
                removed.Add(line);
                continue;
            }

            if (line.Kind == DiffLineKind.Added)
            {
                added.Add(line);
                continue;
            }

            AddChange();

            if (line.Kind == DiffLineKind.Context)
                rows.Add(new BeforeAfterRow(line.OldLine, TextOf(line), line.SoNewLine, TextOf(line)));
            else if (rows.Count > 0 && line.Text.StartsWith("@@", StringComparison.Ordinal))
                rows.Add(BeforeAfterRow.Gap);
        }

        AddChange();
        return rows;

        void AddChange()
        {
            for (var index = 0; index < Math.Max(removed.Count, added.Count); index++)
            {
                var before = index < removed.Count ? removed[index] : null;
                var after = index < added.Count ? added[index] : null;

                rows.Add(new BeforeAfterRow(
                    before?.OldLine, before is null ? null : TextOf(before),
                    after?.SoNewLine, after is null ? null : TextOf(after)));
            }

            removed.Clear();
            added.Clear();
        }
    }

    /// <summary>The line without the diff's marker in front.</summary>
    private static string TextOf(DiffLine line) => line.Text.Length > 0 ? line.Text[1..] : "";

    private static Control BuildRow(BeforeAfterRow? row)
    {
        if (row is null) return new TextBlock();

        if (row == BeforeAfterRow.Gap)
        {
            var gap = new TextBlock { Text = "⋯", HorizontalAlignment = HorizontalAlignment.Center };
            return gap.Themed(TextBlock.ForegroundProperty, "DescriptionForegroundBrush");
        }

        var before = BuildSide(row.OldLine, row.OldText, row.IsChanged ? "ErrorForeground" : null);
        var after = BuildSide(row.NewLine, row.NewText, row.IsChanged ? "SuccessForeground" : null);
        Grid.SetColumn(after, 1);

        return new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*"),
            Children = { before, after }
        };
    }

    private static Border BuildSide(int? number, string? text, string? tint)
    {
        var numberLabel = new TextBlock
        {
            Text = number?.ToString() ?? "",
            Width = 44,
            TextAlignment = TextAlignment.Right,
            FontFamily = CodeFont,
            FontSize = PanelMetrics.SecondaryFontSize,
            Margin = new Thickness(0, 0, Spacing.Normal, 0)
        };
        numberLabel.Themed(TextBlock.ForegroundProperty, "DescriptionForegroundBrush");

        var code = new TextBlock
        {
            Text = text ?? "",
            FontFamily = CodeFont,
            FontSize = PanelMetrics.FontSize,
            TextWrapping = TextWrapping.Wrap
        };
        Grid.SetColumn(code, 1);

        var side = new Border
        {
            Padding = new Thickness(Spacing.Small, 0),
            Child = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*"),
                Children = { numberLabel, code }
            }
        };

        // Only a side that has a line: the empty half of an insertion is not itself removed.
        if (tint is not null && number is not null) side.ThemedTint(Border.BackgroundProperty, tint, 0.15);

        return side;
    }
}
