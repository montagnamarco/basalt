using System.Text;

namespace Basalt.Workspace.Terminal;

/// <summary>
/// Splits what a program writes into printable characters, control characters and escape sequences, and hands
/// each to the screen. It keeps its place between calls, so a sequence cut in two by the pipe is completed by the
/// next read instead of being lost or printed.
/// </summary>
/// <remarks>
/// The states follow the DEC ANSI parser of vt100.net, reduced to what an emulator without sixel or macros needs.
/// Everything a hostile or confused program can make arbitrarily large is bounded: parameters in number and value,
/// the text of an OSC string, and the strings that are only swallowed.
/// </remarks>
internal sealed class TerminalParser(TerminalScreen screen)
{
    /// <summary>Most parameters kept; further ones are read and dropped.</summary>
    internal const int MaxParameters = 32;

    /// <summary>Largest parameter value; a program asking for more gets this.</summary>
    internal const int MaxParameterValue = 65535;

    /// <summary>Longest OSC string kept. A title or a link is far shorter; a longer one is discarded whole.</summary>
    internal const int MaxOscLength = 4096;

    /// <summary>Longest string swallowed unread (DCS, APC, PM, SOS) before the parser gives up on its terminator.</summary>
    internal const int MaxIgnoredStringLength = 1 << 20;

    private enum State
    {
        Ground,
        Escape,
        EscapeIntermediate,
        CsiParameters,
        CsiIntermediate,
        CsiIgnore,
        Osc,
        IgnoredString,
        StringEscape
    }

    private readonly int[] _parameters = new int[MaxParameters];
    private readonly bool[] _afterColon = new bool[MaxParameters];
    private readonly StringBuilder _oscText = new();
    private State _state = State.Ground;
    private State _stringKind = State.Ground;
    private int _parameterCount;
    private char _marker;
    private char _intermediate;
    private char _highSurrogate;
    private int _ignoredLength;
    private bool _oscTooLong;

    public void Feed(string text)
    {
        foreach (var character in text) Consume(character);
    }

    private void Consume(char character)
    {
        if (_highSurrogate != 0 && !char.IsLowSurrogate(character))
        {
            _highSurrogate = '\0';
            if (_state == State.Ground) screen.Print(0xFFFD);
        }

        switch (_state)
        {
            case State.Ground:
                ConsumeInGround(character);
                break;

            case State.Escape:
                ConsumeAfterEscape(character);
                break;

            case State.EscapeIntermediate:
                ConsumeEscapeIntermediate(character);
                break;

            case State.CsiParameters:
            case State.CsiIntermediate:
            case State.CsiIgnore:
                ConsumeInCsi(character);
                break;

            case State.Osc:
            case State.IgnoredString:
                ConsumeInString(character);
                break;

            case State.StringEscape:
                ConsumeStringEscape(character);
                break;
        }
    }

    private void ConsumeInGround(char character)
    {
        if (character == '\u001b')
        {
            EnterEscape();
            return;
        }

        if (character < 0x20)
        {
            screen.Execute(character);
            return;
        }

        // DEL and the C1 range carry no text; a UTF-8 terminal does not treat them as controls either.
        if (character is >= '\u007f' and < '\u00a0') return;

        if (char.IsHighSurrogate(character))
        {
            _highSurrogate = character;
            return;
        }

        if (char.IsLowSurrogate(character))
        {
            if (_highSurrogate == 0)
            {
                screen.Print(0xFFFD);
                return;
            }

            screen.Print(char.ConvertToUtf32(_highSurrogate, character));
            _highSurrogate = '\0';
            return;
        }

        screen.Print(character);
    }

    private void EnterEscape()
    {
        _state = State.Escape;
        _intermediate = '\0';
    }

    private void ConsumeAfterEscape(char character)
    {
        switch (character)
        {
            case '[':
                BeginCsi();
                return;

            case ']':
                BeginString(State.Osc);
                return;

            case 'P' or 'X' or '^' or '_':
                BeginString(State.IgnoredString);
                return;

            case '\u001b':
                return;

            case '\u0018' or '\u001a':
                _state = State.Ground;
                return;
        }

        if (character < 0x20)
        {
            screen.Execute(character);
            return;
        }

        if (character is >= ' ' and <= '/')
        {
            _intermediate = character;
            _state = State.EscapeIntermediate;
            return;
        }

        _state = State.Ground;

        if (character is >= '0' and <= '~') screen.DispatchEscape(character, '\0');
    }

    private void ConsumeEscapeIntermediate(char character)
    {
        if (character == '\u001b')
        {
            EnterEscape();
            return;
        }

        if (character is '\u0018' or '\u001a')
        {
            _state = State.Ground;
            return;
        }

        if (character is >= ' ' and <= '/') return;

        _state = State.Ground;

        if (character is >= '0' and <= '~') screen.DispatchEscape(character, _intermediate);
    }

    private void BeginCsi()
    {
        _state = State.CsiParameters;
        _parameterCount = 0;
        _marker = '\0';
        _intermediate = '\0';
    }

    private void ConsumeInCsi(char character)
    {
        switch (character)
        {
            case '\u001b':
                EnterEscape();
                return;

            case '\u0018' or '\u001a':
                _state = State.Ground;
                return;
        }

        if (character < 0x20)
        {
            screen.Execute(character);
            return;
        }

        if (character is >= '@' and <= '~')
        {
            FinishCsi(character);
            return;
        }

        if (_state == State.CsiIgnore) return;

        if (character is >= ' ' and <= '/')
        {
            _intermediate = character;
            _state = State.CsiIntermediate;
            return;
        }

        // Parameters after an intermediate are malformed; the sequence is read to its end and dropped.
        if (_state == State.CsiIntermediate || character >= '\u007f')
        {
            _state = State.CsiIgnore;
            return;
        }

        if (character is >= '<' and <= '?')
        {
            if (_parameterCount == 0 && _marker == '\0') _marker = character;
            else _state = State.CsiIgnore;

            return;
        }

        if (character is >= '0' and <= '9')
        {
            AddDigit(character - '0');
            return;
        }

        if (character is ';' or ':') SeparateParameters(colon: character == ':');
    }

    private void AddDigit(int digit)
    {
        if (_parameterCount == 0) StartParameter(afterColon: false);

        if (_parameterCount > MaxParameters) return;

        var index = _parameterCount - 1;
        var current = _parameters[index];
        _parameters[index] = Math.Min(MaxParameterValue, (current < 0 ? 0 : current) * 10 + digit);
    }

    /// <summary>
    /// Starts the next parameter as empty, so that "1;;3" has a default in the middle and "1;" has one at the end.
    /// Parameters beyond the limit are counted, not stored, so the rest of the sequence still parses.
    /// </summary>
    private void StartParameter(bool afterColon)
    {
        if (_parameterCount <= MaxParameters) _parameterCount++;
        if (_parameterCount > MaxParameters) return;

        _parameters[_parameterCount - 1] = -1;
        _afterColon[_parameterCount - 1] = afterColon;
    }

    private void SeparateParameters(bool colon)
    {
        if (_parameterCount == 0) StartParameter(afterColon: false);

        StartParameter(colon);
    }

    private void FinishCsi(char final)
    {
        var wasIgnored = _state == State.CsiIgnore;
        _state = State.Ground;

        if (wasIgnored) return;

        var stored = Math.Min(_parameterCount, MaxParameters);
        screen.DispatchCsi(final, _marker, _intermediate, _parameters.AsSpan(0, stored), _afterColon.AsSpan(0, stored));
    }

    private void BeginString(State kind)
    {
        _state = kind;
        _stringKind = kind;
        _oscText.Clear();
        _oscTooLong = false;
        _ignoredLength = 0;
    }

    private void ConsumeInString(char character)
    {
        switch (character)
        {
            case '\u001b':
                _state = State.StringEscape;
                return;

            case '\u0007' when _stringKind == State.Osc:
                FinishString();
                return;

            case '\u0018' or '\u001a':
                _state = State.Ground;
                return;
        }

        if (_stringKind == State.IgnoredString)
        {
            _ignoredLength++;
            if (_ignoredLength > MaxIgnoredStringLength) _state = State.Ground;

            return;
        }

        if (character < 0x20 || _oscTooLong) return;

        if (_oscText.Length >= MaxOscLength)
        {
            _oscTooLong = true;
            return;
        }

        _oscText.Append(character);
    }

    private void ConsumeStringEscape(char character)
    {
        if (character == '\\')
        {
            FinishString();
            return;
        }

        // Anything else after the escape cancels the string and starts a new sequence.
        _state = State.Escape;
        _intermediate = '\0';
        ConsumeAfterEscape(character);
    }

    private void FinishString()
    {
        var kind = _stringKind;
        _state = State.Ground;

        if (kind == State.Osc && !_oscTooLong) screen.DispatchOsc(_oscText.ToString());
    }
}
