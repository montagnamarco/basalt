using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Basalt.Core.Commands;
using Basalt.Core.Localization;
using Basalt.Core.Settings;

namespace Basalt.Shell.Controls;

internal sealed class KeyboardShortcutRow : StackPanel
{
    private readonly CommandRegistry _registry;
    private readonly IdeCommand _command;
    private readonly IdeSettings _settings;
    private readonly Action<Action> _apply;
    private readonly TextBlock _conflict;
    private readonly Button _reset;
    private readonly CheckBox _twoKeys;
    private readonly ShortcutRecorder _recorder;
    private readonly TextBlock _navigationHint;

    internal KeyboardShortcutRow(CommandRegistry registry, IdeCommand command, IdeSettings settings, Action<Action> apply)
    {
        _registry = registry;
        _command = command;
        _settings = settings;
        _apply = apply;
        Orientation = Orientation.Vertical;
        Spacing = 2;

        var name = new StackPanel { Spacing = 1 };
        name.Children.Add(new TextBlock { Text = command.Title, FontSize = 12 });
        name.Children.Add(new TextBlock
        {
            Text = Localizer.Get($"ShortcutRow_Category_{command.Category}"),
            FontSize = 10,
            Opacity = 0.6
        });

        _recorder = new ShortcutRecorder { Gesture = registry.GestureFor(command.Id) ?? "", Width = 160 };
        AutomationProperties.SetName(_recorder, Localizer.Get(StringKeys.ShortcutRowRecordFor, command.Title));
        _recorder.Recorded += HandleRecorded;

        _twoKeys = new CheckBox
        {
            Content = Localizer.Get(StringKeys.ShortcutRowTwoKeys),
            IsChecked = _recorder.TwoKeyMode,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetName(_twoKeys, Localizer.Get(StringKeys.ShortcutRowTwoKeysFor, command.Title));
        _twoKeys.IsCheckedChanged += (_, _) => _recorder.TwoKeyMode = _twoKeys.IsChecked == true;

        _reset = new Button { Content = "↺", FontSize = 11, IsEnabled = registry.IsCustomised(command.Id) };
        AutomationProperties.SetName(_reset, Localizer.Get(StringKeys.ShortcutRowResetFor, command.Title));
        _reset.Click += HandleReset;

        _conflict = new TextBlock
        {
            FontSize = 11,
            Foreground = Brushes.OrangeRed,
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 280,
            TextWrapping = TextWrapping.Wrap
        };

        var actions = new WrapPanel
        {
            ItemSpacing = 8,
            LineSpacing = 4,
            Children = { _recorder, _twoKeys, _reset, _conflict }
        };
        _navigationHint = new TextBlock
        {
            Text = Localizer.Get(StringKeys.ShortcutRecorderNavigationHint),
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            IsVisible = false
        };
        _recorder.GotFocus += (_, _) => _navigationHint.IsVisible = true;
        _recorder.LostFocus += (_, _) => _navigationHint.IsVisible = false;

        Children.Add(name);
        Children.Add(actions);
        Children.Add(_navigationHint);
    }

    private void HandleRecorded(object? sender, string gesture)
    {
        var taken = _registry.Conflicts(gesture, _command.Id);
        _conflict.Text = taken.Count == 0
            ? ""
            : Localizer.Get(StringKeys.ShortcutRowConflicts, string.Join(", ", taken.Select(command => command.Title)));

        _apply(() =>
        {
            _registry.Assign(_command.Id, gesture);
            _settings.Keyboard.Shortcuts[_command.Id] = gesture;
            _reset.IsEnabled = true;
        });
    }

    private void HandleReset(object? sender, RoutedEventArgs e)
    {
        _apply(() =>
        {
            _registry.ResetToDefault(_command.Id);
            _settings.Keyboard.Shortcuts.Remove(_command.Id);
            _recorder.Gesture = _registry.GestureFor(_command.Id) ?? "";
            _twoKeys.IsChecked = _recorder.TwoKeyMode;
            _conflict.Text = "";
            _reset.IsEnabled = false;
        });
    }

    internal ShortcutRecorder RecorderForTests => _recorder;
    internal TextBlock NavigationHintForTests => _navigationHint;
    internal CheckBox TwoKeysForTests => _twoKeys;
    internal Button ResetForTests => _reset;
    internal string? ConflictForTests => _conflict.Text;
}
