using Avalonia.Input;
using Basalt.Workspace.Terminal;

namespace Basalt.Shell.Controls;

/// <summary>
/// What a terminal sends to the program for a key: the control bytes and the escape sequences xterm uses, which
/// are what a program that asked for TERM=xterm-256color expects.
/// </summary>
internal static class TerminalKeyEncoder
{
    private const string Escape = "\u001b";

    /// <summary>
    /// The text to send for a key press, or null when the key carries no terminal meaning of its own and the text
    /// the keyboard produces (the text input event) is what to send.
    /// </summary>
    /// <param name="optionComposesText">
    /// True on macOS, where Option with a letter or a digit types a composed character (@ on an Italian keyboard is
    /// Option and a key): the character arrives as text, so Option must not turn the key into an Escape prefix.
    /// Elsewhere AltGr is what composes, and Windows reports it as Ctrl and Alt together.
    /// </param>
    public static string? Encode(Key key, KeyModifiers modifiers, TerminalModes modes, bool optionComposesText)
    {
        // The Windows or Command key belongs to the application: Cmd+C and Cmd+V are copy and paste, not input.
        if (modifiers.HasFlag(KeyModifiers.Meta)) return null;

        var control = modifiers.HasFlag(KeyModifiers.Control);
        var alt = modifiers.HasFlag(KeyModifiers.Alt);
        var shift = modifiers.HasFlag(KeyModifiers.Shift);
        var modifierParameter = 1 + (shift ? 1 : 0) + (alt ? 2 : 0) + (control ? 4 : 0);
        var modified = modifierParameter > 1;

        if (EncodeNavigation(key, modes, modified, modifierParameter) is { } navigation) return navigation;
        if (EncodeFunction(key, modified, modifierParameter) is { } function) return function;

        var editing = EncodeEditing(key, control, alt, shift);
        if (editing is not null) return editing;

        // AltGr: the brackets, braces, @ and # of an Italian keyboard, and the euro sign, arrive as text.
        if (control && alt && !optionComposesText) return null;

        if (control && ControlCharacter(key) is { } controlCharacter) return (alt ? Escape : "") + controlCharacter;

        if (alt && !control && !optionComposesText && Printable(key, shift) is { } printable) return Escape + printable;

        return null;
    }

    private static string? EncodeNavigation(Key key, TerminalModes modes, bool modified, int modifierParameter)
    {
        var letter = key switch
        {
            Key.Up => 'A',
            Key.Down => 'B',
            Key.Right => 'C',
            Key.Left => 'D',
            Key.Home => 'H',
            Key.End => 'F',
            _ => '\0'
        };

        if (letter != '\0')
        {
            if (modified) return $"{Escape}[1;{modifierParameter}{letter}";

            return modes.ApplicationCursorKeys ? $"{Escape}O{letter}" : $"{Escape}[{letter}";
        }

        var number = key switch
        {
            Key.Insert => 2,
            Key.Delete => 3,
            Key.PageUp => 5,
            Key.PageDown => 6,
            _ => 0
        };

        if (number == 0) return null;

        return modified ? $"{Escape}[{number};{modifierParameter}~" : $"{Escape}[{number}~";
    }

    private static string? EncodeFunction(Key key, bool modified, int modifierParameter)
    {
        if (key is >= Key.F1 and <= Key.F4)
        {
            var letter = (char)('P' + (key - Key.F1));

            return modified ? $"{Escape}[1;{modifierParameter}{letter}" : $"{Escape}O{letter}";
        }

        var number = key switch
        {
            Key.F5 => 15,
            Key.F6 => 17,
            Key.F7 => 18,
            Key.F8 => 19,
            Key.F9 => 20,
            Key.F10 => 21,
            Key.F11 => 23,
            Key.F12 => 24,
            _ => 0
        };

        if (number == 0) return null;

        return modified ? $"{Escape}[{number};{modifierParameter}~" : $"{Escape}[{number}~";
    }

    private static string? EncodeEditing(Key key, bool control, bool alt, bool shift)
    {
        switch (key)
        {
            case Key.Tab:
                return shift ? $"{Escape}[Z" : (alt ? Escape : "") + "\t";

            // Shift+Enter and Alt+Enter send Escape and a carriage return, which is how Claude Code is told to
            // insert a newline instead of submitting.
            case Key.Enter:
                if (control) return "\n";

                return shift || alt ? $"{Escape}\r" : "\r";

            case Key.Back:
                if (control) return "\b";

                return alt ? $"{Escape}\u007f" : "\u007f";

            case Key.Escape:
                return alt ? $"{Escape}{Escape}" : Escape;

            case Key.Space when control:
                return (alt ? Escape : "") + "\0";

            default:
                return null;
        }
    }

    /// <summary>The control character a key makes with Ctrl: A to Z are 1 to 26, and the punctuation keys fill 27 to 31.</summary>
    private static string? ControlCharacter(Key key) => key switch
    {
        >= Key.A and <= Key.Z => ((char)(key - Key.A + 1)).ToString(),
        Key.OemOpenBrackets => Escape,
        Key.OemBackslash or Key.OemPipe => "\u001c",
        Key.OemCloseBrackets => "\u001d",
        Key.D6 => "\u001e",
        Key.OemMinus => "\u001f",
        Key.D2 => "\0",
        _ => null
    };

    /// <summary>The character a letter or digit key types, for the keys that Alt turns into an Escape prefix.</summary>
    private static string? Printable(Key key, bool shift)
    {
        if (key is >= Key.A and <= Key.Z)
        {
            var letter = (char)('a' + (key - Key.A));

            return (shift ? char.ToUpperInvariant(letter) : letter).ToString();
        }

        if (key is >= Key.D0 and <= Key.D9 && !shift) return ((char)('0' + (key - Key.D0))).ToString();

        return null;
    }
}
