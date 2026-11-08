using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Basalt.Core.Localization;

namespace Basalt.Shell.Controls;

/// <summary>
/// A box that records the combination pressed into it.
///
/// Typing a shortcut by hand means knowing how the IDE spells it; pressing it
/// does not. Modifiers alone are ignored, since holding Ctrl on the way to a
/// key is not a shortcut.
/// </summary>
public sealed class ShortcutRecorder : TextBox
{
    private string _gesture = "";
    private string? _pendingStroke;
    private bool _twoKeyMode;
    private bool _navigationArmed;

    public ShortcutRecorder()
    {
        IsReadOnly = true;
        PlaceholderText = Localizer.Get(StringKeys.ShortcutRecorderPlaceholder);
        var navigationHint = Localizer.Get(StringKeys.ShortcutRecorderNavigationHint);
        ToolTip.SetTip(this, navigationHint);
        AutomationProperties.SetHelpText(this, navigationHint);

        // The key has to be seen before the editor turns it into text, and
        // before any parent acts on it as a shortcut of its own.
        AddHandler(KeyDownEvent, OnRecordingKey, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        LostFocus += (_, _) =>
        {
            _navigationArmed = false;
            CancelPending();
        };
    }

    /// <summary>Raised when a combination has been pressed.</summary>
    public event EventHandler<string>? Recorded;

    /// <summary>The last completed combination as the registry spells it.</summary>
    public string Gesture
    {
        get => _gesture;
        set
        {
            _gesture = value ?? "";
            _twoKeyMode = ShortcutChords.Split(_gesture) is not null;
            _navigationArmed = false;
            CancelPending();
        }
    }

    /// <summary>Whether recording waits for two key presses.</summary>
    public bool TwoKeyMode
    {
        get => _twoKeyMode;
        set
        {
            if (_twoKeyMode == value)
                return;

            _twoKeyMode = value;
            _navigationArmed = false;
            CancelPending();
        }
    }

    internal void RecordForTests(Key key, KeyModifiers modifiers) =>
        Record(key, modifiers);

    private void OnRecordingKey(object? sender, KeyEventArgs e)
    {
        e.Handled = Record(e.Key, e.KeyModifiers);
    }

    private bool Record(Key key, KeyModifiers modifiers)
    {
        if (key == Key.Escape)
        {
            CancelPending();
            _navigationArmed = true;
            return true;
        }

        if (IsModifier(key))
            return true;

        var navigate = _navigationArmed && key == Key.Tab
            && (modifiers == KeyModifiers.None || modifiers == KeyModifiers.Shift);
        _navigationArmed = false;
        if (navigate)
            return false;

        if (key is Key.Back or Key.Delete && modifiers == KeyModifiers.None)
        {
            Commit("");
            return true;
        }

        var stroke = Describe(key, modifiers);
        if (!TwoKeyMode)
        {
            Commit(stroke);
            return true;
        }

        if (_pendingStroke is null)
        {
            _pendingStroke = stroke;
            Text = Localizer.Get(StringKeys.ShortcutRecorderPending, stroke);
            return true;
        }

        Commit($"{_pendingStroke}, {stroke}");
        return true;
    }

    private void Commit(string gesture)
    {
        _gesture = gesture;
        CancelPending();
        Recorded?.Invoke(this, gesture);
    }

    private void CancelPending()
    {
        _pendingStroke = null;
        Text = _gesture;
    }

    private static bool IsModifier(Key key) => key
        is Key.LeftCtrl or Key.RightCtrl
        or Key.LeftShift or Key.RightShift
        or Key.LeftAlt or Key.RightAlt
        or Key.LWin or Key.RWin;

    /// <summary>
    /// Spells a combination the way the registry does.
    ///
    /// The command modifier is written as "Ctrl" on every platform: what a Mac
    /// user presses is Cmd, and the platform substitutes it, but one spelling
    /// means settings carry between machines.
    /// </summary>
    internal static string Describe(Key key, KeyModifiers modifiers)
    {
        var parts = new List<string>();

        if (modifiers.HasFlag(KeyModifiers.Control) || modifiers.HasFlag(KeyModifiers.Meta))
            parts.Add("Ctrl");

        if (modifiers.HasFlag(KeyModifiers.Shift)) parts.Add("Shift");
        if (modifiers.HasFlag(KeyModifiers.Alt)) parts.Add("Alt");

        parts.Add(NameOf(key));

        return string.Join("+", parts);
    }

    /// <summary>The key as a gesture spells it.</summary>
    private static string NameOf(Key key) => key switch
    {
        >= Key.D0 and <= Key.D9 => ((int)key - (int)Key.D0).ToString(),
        Key.OemComma => ",",
        Key.OemPeriod => ".",
        Key.OemMinus => "-",
        Key.OemPlus => "+",
        Key.Oem2 => "/",
        Key.Oem3 => "`",
        _ => key.ToString()
    };
}
