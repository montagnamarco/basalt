using Avalonia.Media;
using Avalonia.Media.Immutable;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;

namespace Basalt.Shell.Controls;

internal sealed class VisualBasicNameColorizer(Func<bool> darkTheme) : DocumentColorizingTransformer
{
    private static readonly IBrush DarkType = new ImmutableSolidColorBrush(Color.Parse("#4EC9B0"));
    private static readonly IBrush LightType = new ImmutableSolidColorBrush(Color.Parse("#267F99"));
    private static readonly IBrush DarkMethod = new ImmutableSolidColorBrush(Color.Parse("#DCDCAA"));
    private static readonly IBrush LightMethod = new ImmutableSolidColorBrush(Color.Parse("#795E26"));

    internal IReadOnlyList<(int Start, int Length, string Kind)> Names { get; private set; } = [];

    internal void SetNames(IReadOnlyList<(int Start, int Length, string Kind)> names) => Names = names;

    protected override void ColorizeLine(DocumentLine line)
    {
        // Search near this line instead of rescanning every name in the file
        // for each visible line. Roslyn supplies token ranges, not new grammar rules.
        var lower = 0;
        var upper = Names.Count;
        while (lower < upper)
        {
            var middle = lower + (upper - lower) / 2;
            if (Names[middle].Start < line.Offset) lower = middle + 1;
            else upper = middle;
        }

        for (var index = Math.Max(0, lower - 1); index < Names.Count; index++)
        {
            var name = Names[index];
            if (name.Start >= line.EndOffset) break;

            var start = Math.Max(name.Start, line.Offset);
            var end = Math.Min(name.Start + name.Length, line.EndOffset);
            var brush = BrushFor(name.Kind);
            if (start >= end || brush is null) continue;

            ChangeLinePart(start, end, element => element.TextRunProperties.SetForegroundBrush(brush));
        }
    }

    private IBrush? BrushFor(string kind) => kind switch
    {
        "class name" or "struct name" or "interface name" or "enum name"
            or "delegate name" or "module name" or "type parameter name" => darkTheme() ? DarkType : LightType,
        "method name" or "extension method name" => darkTheme() ? DarkMethod : LightMethod,
        _ => null
    };
}
