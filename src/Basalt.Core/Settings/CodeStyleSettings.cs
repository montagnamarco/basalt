namespace Basalt.Core.Settings;

/// <summary>
/// How loudly a code style rule reports, named as an .editorconfig names it.
///
/// <see cref="Silent"/> is Visual Studio's "Refactoring Only": nothing is
/// underlined, but the quick action is still offered at the caret.
/// </summary>
public enum CodeStyleSeverity { Silent, Suggestion, Warning, Error }

/// <summary>An option's value as the .editorconfig spells it, with its severity when it has one.</summary>
public readonly record struct CodeStyleChoice(string Value, CodeStyleSeverity? Severity)
{
    /// <summary>"true:warning", or just "true" for an option that carries no severity.</summary>
    public string ToEditorConfig() =>
        Severity is { } severity ? $"{Value}:{SeverityName(severity)}" : Value;

    /// <summary>Reads "value" or "value:severity"; an unknown severity word is treated as absent.</summary>
    public static CodeStyleChoice Parse(string text)
    {
        var separator = text.LastIndexOf(':');

        if (separator < 0) return new CodeStyleChoice(text.Trim(), null);

        var severity = ParseSeverity(text[(separator + 1)..]);
        var value = severity is null ? text.Trim() : text[..separator].Trim();

        return new CodeStyleChoice(value, severity);
    }

    public static string SeverityName(CodeStyleSeverity severity) => severity switch
    {
        CodeStyleSeverity.Silent => "silent",
        CodeStyleSeverity.Suggestion => "suggestion",
        CodeStyleSeverity.Warning => "warning",
        _ => "error"
    };

    public static CodeStyleSeverity? ParseSeverity(string name) => name.Trim().ToLowerInvariant() switch
    {
        "silent" or "refactoring" or "none" => CodeStyleSeverity.Silent,
        "suggestion" or "info" => CodeStyleSeverity.Suggestion,
        "warning" => CodeStyleSeverity.Warning,
        "error" => CodeStyleSeverity.Error,
        _ => null
    };
}

/// <summary>
/// The code style the user chose in Settings.
///
/// These are the user's defaults: an .editorconfig in the solution wins over
/// them where it sets the same option, which is what lets the same rules hold
/// in Visual Studio and Rider. Only what differs from the catalog is kept, as
/// the editor-config text, so a default changed in a later version reaches
/// everyone who never touched it and an old settings file loads unchanged.
/// </summary>
public sealed class CodeStyleSettings
{
    /// <summary>The options the user changed, by .editorconfig key, as "value" or "value:severity".</summary>
    public Dictionary<string, string> Options { get; set; } = new(StringComparer.Ordinal);

    /// <summary>"lf", "crlf" or "cr" to convert line endings when saving; empty leaves a file's own.</summary>
    public string EndOfLine { get; set; } = "";

    /// <summary>Whether saving removes the spaces and tabs at the end of a line.</summary>
    public bool TrimTrailingWhitespace { get; set; }

    /// <summary>Whether saving makes sure a file ends with a line break.</summary>
    public bool InsertFinalNewline { get; set; }

    /// <summary>The option as chosen, or as the catalog has it when the user never changed it.</summary>
    public CodeStyleChoice Get(CodeStyleOption option)
    {
        if (Options.TryGetValue(option.Key, out var stored))
        {
            var parsed = CodeStyleChoice.Parse(stored);

            // A stored value the option does not offer (a hand-edited file) falls back to the default.
            if (option.Values.Contains(parsed.Value, StringComparer.Ordinal))
            {
                return new CodeStyleChoice(
                    parsed.Value,
                    option.DefaultSeverity is null ? null : parsed.Severity ?? option.DefaultSeverity);
            }
        }

        return option.Default;
    }

    /// <summary>Stores a choice, or forgets it when it is the default.</summary>
    public void Set(CodeStyleOption option, CodeStyleChoice choice)
    {
        if (choice == option.Default)
        {
            Options.Remove(option.Key);
            return;
        }

        Options[option.Key] = choice.ToEditorConfig();
    }
}
