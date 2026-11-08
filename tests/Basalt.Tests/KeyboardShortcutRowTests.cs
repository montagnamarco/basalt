using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Basalt.Core.Commands;
using Basalt.Core.Localization;
using Basalt.Core.Settings;
using Basalt.Shell.Controls;

namespace Basalt.Tests;

public sealed class KeyboardShortcutRowTests
{
    [AvaloniaFact]
    public void CompletingAChordUpdatesSettingsWarnsOfConflictAndEnablesReset()
    {
        var registry = new CommandRegistry();
        var command = new IdeCommand("first", "First", CommandCategory.Edit) { DefaultGesture = "Ctrl+S" };
        registry.Register(command);
        registry.Register(new IdeCommand("second", "Second", CommandCategory.Edit) { DefaultGesture = "Ctrl+K, Ctrl+D" });
        var settings = new IdeSettings();
        var saveCount = 0;
        var row = new KeyboardShortcutRow(registry, command, settings, change =>
        {
            change();
            saveCount++;
        });

        Assert.Equal(Localizer.Get(StringKeys.ShortcutRowTwoKeysFor, "First"), AutomationProperties.GetName(row.TwoKeysForTests));
        Assert.Equal(Localizer.Get(StringKeys.ShortcutRowResetFor, "First"), AutomationProperties.GetName(row.ResetForTests));
        row.TwoKeysForTests.IsChecked = true;
        row.RecorderForTests.RecordForTests(Key.K, KeyModifiers.Control);
        Assert.Equal(0, saveCount);
        Assert.Empty(settings.Keyboard.Shortcuts);
        row.RecorderForTests.RecordForTests(Key.D, KeyModifiers.Control);

        Assert.Equal("Ctrl+K, Ctrl+D", settings.Keyboard.Shortcuts["first"]);
        Assert.Equal("Ctrl+K, Ctrl+D", registry.GestureFor("first"));
        Assert.Equal(Localizer.Get(StringKeys.ShortcutRowConflicts, "Second"), row.ConflictForTests);
        Assert.True(row.ResetForTests.IsEnabled);
        Assert.Equal(1, saveCount);

        row.ResetForTests.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal("Ctrl+S", row.RecorderForTests.Gesture);
        Assert.False(row.TwoKeysForTests.IsChecked);
        Assert.False(row.ResetForTests.IsEnabled);
        Assert.Empty(settings.Keyboard.Shortcuts);
        Assert.Equal("", row.ConflictForTests);
        Assert.Equal(2, saveCount);
    }

    [AvaloniaFact]
    public void ShortcutControlsFitA320PixelSettingsViewport()
    {
        var registry = new CommandRegistry();
        var command = new IdeCommand("first", "A command", CommandCategory.Edit) { DefaultGesture = "Ctrl+S" };
        registry.Register(command);
        var row = new KeyboardShortcutRow(registry, command, new IdeSettings(), change => change());

        var window = new Window { Width = 320, Height = 240, Content = row };
        window.Show();
        row.RecorderForTests.Focus();
        window.UpdateLayout();

        Assert.True(row.NavigationHintForTests.IsVisible);
        Assert.True(row.NavigationHintForTests.Bounds.Width <= row.Bounds.Width);
        Assert.True(row.NavigationHintForTests.Bounds.Height > 0);
        Assert.True(row.RecorderForTests.Bounds.Right <= row.Bounds.Width);
        Assert.True(row.TwoKeysForTests.Bounds.Right <= row.Bounds.Width);
        Assert.True(row.ResetForTests.Bounds.Right <= row.Bounds.Width);
        Assert.True(row.TwoKeysForTests.Bounds.Width > 0);
        Assert.True(row.ResetForTests.Bounds.Width > 0);
        window.Close();
    }

    [AvaloniaFact]
    public void EscapeThenTabMovesFocusThroughTheRowInBothDirections()
    {
        var registry = new CommandRegistry();
        var command = new IdeCommand("first", "First", CommandCategory.Edit) { DefaultGesture = "Ctrl+S" };
        registry.Register(command);
        registry.Assign(command.Id, "Ctrl+A");
        var row = new KeyboardShortcutRow(registry, command, new IdeSettings(), change => change());
        var previous = new Button { Content = "Previous" };
        var window = new Window { Content = new StackPanel { Children = { previous, row } } };
        window.Show();
        window.UpdateLayout();
        row.TwoKeysForTests.IsChecked = true;
        row.RecorderForTests.Focus();
        window.UpdateLayout();
        var navigationHint = Localizer.Get(StringKeys.ShortcutRecorderNavigationHint);
        Assert.True(row.NavigationHintForTests.IsVisible);
        Assert.True(row.NavigationHintForTests.Bounds.Height > 0);
        Assert.Equal(navigationHint, row.NavigationHintForTests.Text);
        Assert.Equal(navigationHint, AutomationProperties.GetHelpText(row.RecorderForTests));
        Press(window, Key.K, RawInputModifiers.Control, PhysicalKey.K);
        Assert.Equal("Ctrl+A", row.RecorderForTests.Gesture);
        Assert.Equal(Localizer.Get(StringKeys.ShortcutRecorderNavigationHint), ToolTip.GetTip(row.RecorderForTests));

        Press(window, Key.Escape, RawInputModifiers.None, PhysicalKey.Escape);
        Press(window, Key.Tab, RawInputModifiers.None, PhysicalKey.Tab);
        Assert.Same(row.TwoKeysForTests, window.FocusManager?.GetFocusedElement());
        Assert.False(row.NavigationHintForTests.IsVisible);
        Press(window, Key.Tab, RawInputModifiers.None, PhysicalKey.Tab);
        Assert.Same(row.ResetForTests, window.FocusManager?.GetFocusedElement());
        Press(window, Key.Tab, RawInputModifiers.Shift, PhysicalKey.Tab);
        Assert.Same(row.TwoKeysForTests, window.FocusManager?.GetFocusedElement());
        Press(window, Key.Tab, RawInputModifiers.Shift, PhysicalKey.Tab);
        Assert.Same(row.RecorderForTests, window.FocusManager?.GetFocusedElement());
        Press(window, Key.Escape, RawInputModifiers.None, PhysicalKey.Escape);
        Press(window, Key.Tab, RawInputModifiers.Shift, PhysicalKey.Tab);
        Assert.Same(previous, window.FocusManager?.GetFocusedElement());
        Assert.Equal("Ctrl+A", row.RecorderForTests.Gesture);
        window.Close();
    }

    [AvaloniaFact]
    public void TabCanStillBeRecordedWithRoutedInput()
    {
        var registry = new CommandRegistry();
        var command = new IdeCommand("first", "First", CommandCategory.Edit) { DefaultGesture = "Ctrl+S" };
        registry.Register(command);
        var settings = new IdeSettings();
        var row = new KeyboardShortcutRow(registry, command, settings, change => change());
        var window = new Window { Content = row };
        window.Show();
        window.UpdateLayout();
        row.RecorderForTests.Focus();

        Press(window, Key.Tab, RawInputModifiers.None, PhysicalKey.Tab);

        Assert.Same(row.RecorderForTests, window.FocusManager?.GetFocusedElement());
        Assert.Equal("Tab", settings.Keyboard.Shortcuts[command.Id]);
        Press(window, Key.Tab, RawInputModifiers.Shift, PhysicalKey.Tab);
        Assert.Same(row.RecorderForTests, window.FocusManager?.GetFocusedElement());
        Assert.Equal("Shift+Tab", settings.Keyboard.Shortcuts[command.Id]);
        window.Close();
    }

    private static void Press(Window window, Key key, RawInputModifiers modifiers, PhysicalKey physicalKey)
    {
        window.KeyPress(key, modifiers, physicalKey, null);
        window.KeyRelease(key, modifiers, physicalKey, null);
    }

    [Fact]
    public void EveryCommandCategoryHasALocalizedLabel()
    {
        foreach (var category in Enum.GetValues<CommandCategory>())
        {
            var key = $"ShortcutRow_Category_{category}";
            Assert.NotEqual(key, Localizer.Get(key));
        }
    }

    [AvaloniaFact]
    public void ResetRestoresAChordDefaultAndItsRecordingMode()
    {
        var registry = new CommandRegistry();
        var command = new IdeCommand("first", "First", CommandCategory.Edit) { DefaultGesture = "Ctrl+K, Ctrl+D" };
        registry.Register(command);
        registry.Assign(command.Id, "Ctrl+S");
        var settings = new IdeSettings();
        settings.Keyboard.Shortcuts[command.Id] = "Ctrl+S";
        var row = new KeyboardShortcutRow(registry, command, settings, change => change());

        Assert.False(row.TwoKeysForTests.IsChecked);
        row.ResetForTests.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        Assert.Equal("Ctrl+K, Ctrl+D", row.RecorderForTests.Gesture);
        Assert.True(row.TwoKeysForTests.IsChecked);
        Assert.True(row.RecorderForTests.TwoKeyMode);
    }
}
