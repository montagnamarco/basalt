using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Basalt.Core.Localization;
using Basalt.Workspace.Ai;

namespace Basalt.Shell.Controls;

/// <summary>
/// A proposed file before and after, with the decision under it.
///
/// Not modal, so the code around can be read before deciding. It closes when
/// the file is decided, here or on the card.
/// </summary>
internal sealed class BeforeAfterWindow : Window
{
    private readonly AiCompareRequest _request;

    public BeforeAfterWindow(AiCompareRequest request, Action<AiChangeDecision> decide)
    {
        _request = request;

        Title = Localizer.Get(StringKeys.AiCompareTitle, request.File.RelativePath);
        Width = 1100;
        Height = 640;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var headings = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*"),
            Margin = new Thickness(Spacing.Normal),
            Children = { Heading(StringKeys.AiCompareBefore, 0), Heading(StringKeys.AiCompareAfter, 1) }
        };
        DockPanel.SetDock(headings, Avalonia.Controls.Dock.Top);

        AcceptButton = Button(StringKeys.AiChangeAccept, () => decide(new AiChangeDecision(request.Set, [request.File], true)));
        RejectButton = Button(StringKeys.AiChangeReject, () => decide(new AiChangeDecision(request.Set, [request.File], false)));

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = Spacing.Normal,
            Margin = new Thickness(Spacing.Normal),
            Children = { Button(StringKeys.AiCompareClose, Close), RejectButton, AcceptButton }
        };
        DockPanel.SetDock(buttons, Avalonia.Controls.Dock.Bottom);

        Comparison = new BeforeAfterView(request.File.UnifiedDiff);

        Content = new DockPanel
        {
            Children =
            {
                headings,
                buttons,
                new ScrollViewer
                {
                    Content = Comparison,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
                }
            }
        };

        request.Set.Changed += CloseWhenDecided;
        Closed += (_, _) => request.Set.Changed -= CloseWhenDecided;
    }

    internal BeforeAfterView Comparison { get; }

    internal Button AcceptButton { get; }

    internal Button RejectButton { get; }

    private void CloseWhenDecided(object? sender, EventArgs e)
    {
        if (_request.File.State != AiChangeState.Pending) Close();
    }

    private static TextBlock Heading(string key, int column)
    {
        var heading = new TextBlock { Text = Localizer.Get(key), FontWeight = FontWeight.SemiBold };
        Grid.SetColumn(heading, column);
        return heading;
    }

    private static Button Button(string key, Action click)
    {
        var button = new Button { Content = Localizer.Get(key), FontSize = PanelMetrics.FontSize };
        button.Click += (_, _) => click();
        return button;
    }
}
