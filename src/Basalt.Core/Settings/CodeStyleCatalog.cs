namespace Basalt.Core.Settings;

/// <summary>Where an option sits on the Code Style page, in Visual Studio's order.</summary>
public enum CodeStyleGroup
{
    Imports,
    Qualification,
    PredefinedTypes,
    Expressions,
    Members,
    UnusedCode,
    Naming
}

/// <summary>A naming rule: the kinds of symbol it covers and the prefix its style demands.</summary>
public sealed record CodeStyleNamingRule(string SymbolKinds, string? RequiredPrefix);

/// <summary>
/// One option of the Code Style page, identified by the .editorconfig key that
/// Roslyn, Visual Studio and Rider all read.
/// </summary>
/// <param name="Key">The .editorconfig key; for a naming rule, its dotnet_naming_rule name.</param>
/// <param name="Group">The heading it sits under.</param>
/// <param name="DefaultValue">What it is when the user never chose.</param>
/// <param name="DefaultSeverity">The severity then, or null for an option that carries none.</param>
/// <param name="Values">The values on offer. One value means the option is only a severity.</param>
/// <param name="DiagnosticIds">The analyzer diagnostics the option drives, for finding the analyzers.</param>
/// <param name="Naming">Set for a naming rule, which expands to several .editorconfig lines.</param>
public sealed record CodeStyleOption(
    string Key,
    CodeStyleGroup Group,
    string DefaultValue,
    CodeStyleSeverity? DefaultSeverity,
    IReadOnlyList<string> Values,
    IReadOnlyList<string> DiagnosticIds,
    CodeStyleNamingRule? Naming = null)
{
    public CodeStyleChoice Default => new(DefaultValue, DefaultSeverity);

    /// <summary>The resource key of the option's label.</summary>
    public string LabelKey => "CodeStyle_" + Key.Replace('.', '_');

    public bool IsSeverityOnly => Values.Count == 1;

    public bool IsBoolean => Values.Count == 2 && Values[0] == "true" && Values[1] == "false";
}

/// <summary>
/// Every code style option the IDE offers, and how each is written as .editorconfig lines.
///
/// An option is here only because Roslyn's Visual Basic analyzers read it and
/// the IDE runs them: CodeStyleCatalogTests drives each one through the real
/// analyzer, so an entry that does nothing cannot stay.
///
/// Every default severity is silent. Visual Studio makes several of these
/// suggestions, which would underline existing code of everyone who opens the
/// IDE after an update; here a rule speaks only once the user raised it.
/// </summary>
public static class CodeStyleCatalog
{
    private static readonly string[] Boolean = ["true", "false"];

    /// <summary>The order Visual Basic itself uses, as Visual Studio writes it.</summary>
    public const string DefaultModifierOrder =
        "Partial,Default,Private,Protected,Public,Friend,NotOverridable,Overridable,MustOverride,"
        + "Overloads,Overrides,MustInherit,NotInheritable,Static,Shared,Shadows,ReadOnly,WriteOnly,"
        + "Dim,Const,WithEvents,Widening,Narrowing,Custom,Async,Iterator";

    /// <summary>The section every exported line goes under.</summary>
    public const string ExportSection = "[*.vb]";

    private static CodeStyleOption Prefer(
        string key, CodeStyleGroup group, bool preferred, params string[] diagnosticIds) =>
        new(key, group, preferred ? "true" : "false", CodeStyleSeverity.Silent, Boolean, diagnosticIds);

    private static CodeStyleOption Naming(string rule, string kinds, string? prefix) =>
        new("dotnet_naming_rule." + rule, CodeStyleGroup.Naming, "true", CodeStyleSeverity.Silent,
            Boolean, ["IDE1006"], new CodeStyleNamingRule(kinds, prefix));

    public static IReadOnlyList<CodeStyleOption> Options { get; } =
    [
        new("dotnet_sort_system_directives_first", CodeStyleGroup.Imports, "true", null, Boolean, []),
        new("dotnet_separate_import_directive_groups", CodeStyleGroup.Imports, "false", null, Boolean, []),

        Prefer("dotnet_style_qualification_for_field", CodeStyleGroup.Qualification, false, "IDE0003", "IDE0009"),
        Prefer("dotnet_style_qualification_for_property", CodeStyleGroup.Qualification, false, "IDE0003", "IDE0009"),
        Prefer("dotnet_style_qualification_for_method", CodeStyleGroup.Qualification, false, "IDE0003", "IDE0009"),
        Prefer("dotnet_style_qualification_for_event", CodeStyleGroup.Qualification, false, "IDE0003", "IDE0009"),

        Prefer("dotnet_style_predefined_type_for_locals_parameters_members", CodeStyleGroup.PredefinedTypes, true, "IDE0049"),
        Prefer("dotnet_style_predefined_type_for_member_access", CodeStyleGroup.PredefinedTypes, true, "IDE0049"),

        Prefer("dotnet_style_object_initializer", CodeStyleGroup.Expressions, true, "IDE0017"),
        Prefer("dotnet_style_collection_initializer", CodeStyleGroup.Expressions, true, "IDE0028"),
        Prefer("dotnet_style_explicit_tuple_names", CodeStyleGroup.Expressions, true, "IDE0033"),
        Prefer("dotnet_style_prefer_inferred_tuple_names", CodeStyleGroup.Expressions, true, "IDE0037"),
        Prefer("dotnet_style_prefer_inferred_anonymous_type_member_names", CodeStyleGroup.Expressions, true, "IDE0037"),
        Prefer("dotnet_style_null_propagation", CodeStyleGroup.Expressions, true, "IDE0031"),
        Prefer("dotnet_style_coalesce_expression", CodeStyleGroup.Expressions, true, "IDE0029", "IDE0030"),
        Prefer("visual_basic_style_prefer_isnot_expression", CodeStyleGroup.Expressions, true, "IDE0084"),
        Prefer("visual_basic_style_prefer_simplified_object_creation", CodeStyleGroup.Expressions, true, "IDE0140"),
        Prefer("dotnet_style_prefer_auto_properties", CodeStyleGroup.Expressions, true, "IDE0032"),
        Prefer("dotnet_style_prefer_compound_assignment", CodeStyleGroup.Expressions, true, "IDE0054"),
        Prefer("dotnet_style_prefer_conditional_expression_over_assignment", CodeStyleGroup.Expressions, true, "IDE0045"),
        Prefer("dotnet_style_prefer_conditional_expression_over_return", CodeStyleGroup.Expressions, true, "IDE0046"),

        Prefer("dotnet_style_readonly_field", CodeStyleGroup.Members, true, "IDE0044"),
        new("dotnet_style_require_accessibility_modifiers", CodeStyleGroup.Members, "for_non_interface_members",
            CodeStyleSeverity.Silent, ["always", "for_non_interface_members", "never", "omit_if_default"], ["IDE0040"]),
        new("visual_basic_preferred_modifier_order", CodeStyleGroup.Members, DefaultModifierOrder,
            CodeStyleSeverity.Silent, [DefaultModifierOrder], ["IDE0036"]),

        new("dotnet_code_quality_unused_parameters", CodeStyleGroup.UnusedCode, "all",
            CodeStyleSeverity.Silent, ["all", "non_public"], ["IDE0060"]),
        new("visual_basic_style_unused_value_assignment_preference", CodeStyleGroup.UnusedCode, "unused_local_variable",
            CodeStyleSeverity.Silent, ["unused_local_variable"], ["IDE0059"]),
        new("visual_basic_style_unused_value_expression_statement_preference", CodeStyleGroup.UnusedCode, "unused_local_variable",
            CodeStyleSeverity.Silent, ["unused_local_variable"], ["IDE0058"]),

        Naming("basalt_types_pascal_case", "class, struct, enum, delegate", null),
        Naming("basalt_members_pascal_case", "property, method, event", null),
        Naming("basalt_interfaces_begin_with_i", "interface", "I")
    ];

    /// <summary>The options of one group, in the order they are shown.</summary>
    public static IEnumerable<CodeStyleOption> In(CodeStyleGroup group) =>
        Options.Where(option => option.Group == group);

    public static CodeStyleOption? Find(string key) =>
        Options.FirstOrDefault(option => string.Equals(option.Key, key, StringComparison.Ordinal));

    /// <summary>
    /// The .editorconfig lines an option stands for.
    ///
    /// A naming rule is several lines: the rule, the symbols it covers and the
    /// style it demands. They carry a "basalt_" name so exporting them next to
    /// rules the team wrote cannot collide. A naming rule is written only when
    /// the user chose it: Roslyn applies the first rule that matches a symbol,
    /// so a silent rule written by default would sit in front of a broader rule
    /// of the team's own and hide it.
    /// </summary>
    public static IEnumerable<KeyValuePair<string, string>> Expand(CodeStyleOption option, CodeStyleChoice choice)
    {
        if (option.Naming is null)
        {
            yield return new(option.Key, choice.ToEditorConfig());
            yield break;
        }

        if (choice.Value != "true" || choice == option.Default) yield break;

        foreach (var line in NamingLines(option, choice.Severity ?? CodeStyleSeverity.Silent)) yield return line;
    }

    /// <summary>
    /// Every key a naming rule can have written, for taking back what an earlier export wrote
    /// when the user has since turned the rule off or back to its default.
    /// </summary>
    public static IReadOnlyList<string> RetiredKeys(IdeSettings settings) =>
    [
        .. Options
            .Where(option => option.Naming is not null)
            .Where(option => !Expand(option, settings.CodeStyle.Get(option)).Any())
            .SelectMany(option => NamingLines(option, CodeStyleSeverity.Silent))
            .Select(line => line.Key)
    ];

    private static IEnumerable<KeyValuePair<string, string>> NamingLines(CodeStyleOption option, CodeStyleSeverity severity)
    {
        var naming = option.Naming!;
        var name = option.Key["dotnet_naming_rule.".Length..];
        var symbols = name + "_symbols";
        var style = name + "_style";

        yield return new($"dotnet_naming_rule.{name}.severity", CodeStyleChoice.SeverityName(severity));
        yield return new($"dotnet_naming_rule.{name}.symbols", symbols);
        yield return new($"dotnet_naming_rule.{name}.style", style);
        yield return new($"dotnet_naming_symbols.{symbols}.applicable_kinds", naming.SymbolKinds);
        yield return new($"dotnet_naming_symbols.{symbols}.applicable_accessibilities", "*");

        if (naming.RequiredPrefix is { } prefix)
            yield return new($"dotnet_naming_style.{style}.required_prefix", prefix);

        yield return new($"dotnet_naming_style.{style}.capitalization", "pascal_case");
    }

    /// <summary>
    /// The indentation keys, taken from the editor settings the user already has.
    ///
    /// Indentation lives on the Editor page and reaches the editor from there;
    /// this only states it in the .editorconfig vocabulary.
    /// </summary>
    public static IEnumerable<KeyValuePair<string, string>> Indentation(IdeSettings settings)
    {
        yield return new("indent_style", settings.Editor.ConvertTabsToSpaces ? "space" : "tab");
        yield return new("indent_size", settings.Editor.IndentationSize.ToString(System.Globalization.CultureInfo.InvariantCulture));
        yield return new("tab_width", settings.Editor.IndentationSize.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>The file-level formatting keys: line endings, trailing whitespace, final newline.</summary>
    public static IEnumerable<KeyValuePair<string, string>> FileRules(IdeSettings settings)
    {
        var style = settings.CodeStyle;

        if (style.EndOfLine is { Length: > 0 } endOfLine) yield return new("end_of_line", endOfLine);

        yield return new("trim_trailing_whitespace", style.TrimTrailingWhitespace ? "true" : "false");
        yield return new("insert_final_newline", style.InsertFinalNewline ? "true" : "false");
    }

    /// <summary>
    /// A copy of what the code style depends on, safe to read from a background thread while the
    /// Settings window goes on editing the original.
    /// </summary>
    public static IdeSettings Snapshot(IdeSettings settings) => new()
    {
        Editor = new EditorSettings
        {
            IndentationSize = settings.Editor.IndentationSize,
            ConvertTabsToSpaces = settings.Editor.ConvertTabsToSpaces
        },
        CodeStyle = new CodeStyleSettings
        {
            Options = new Dictionary<string, string>(settings.CodeStyle.Options, StringComparer.Ordinal),
            EndOfLine = settings.CodeStyle.EndOfLine,
            TrimTrailingWhitespace = settings.CodeStyle.TrimTrailingWhitespace,
            InsertFinalNewline = settings.CodeStyle.InsertFinalNewline
        }
    };

    private static bool IsNamingKey(string key) =>
        key.StartsWith("dotnet_naming_", StringComparison.Ordinal);

    /// <summary>The code style lines for every option, as the user's choices make them.</summary>
    public static IEnumerable<KeyValuePair<string, string>> Rules(IdeSettings settings) =>
        Options.SelectMany(option => Expand(option, settings.CodeStyle.Get(option)));

    /// <summary>Everything the page can export, in the order a file reads best.</summary>
    public static IReadOnlyList<KeyValuePair<string, string>> ForExport(IdeSettings settings) =>
        [.. Indentation(settings), .. FileRules(settings), .. Rules(settings)];

    /// <summary>
    /// What the IDE gives Roslyn as the user's defaults: the code style rules and the
    /// indentation, never the file rules, which no analyzer reads.
    /// </summary>
    public static string GlobalConfig(IdeSettings settings, bool includeNaming = true)
    {
        var lines = new List<string>
        {
            "is_global = true",
            // Below every other global config, so a project's own settings always win.
            "global_level = -1000",
            ""
        };

        var rules = includeNaming ? Rules(settings) : Rules(settings).Where(pair => !IsNamingKey(pair.Key));

        lines.AddRange(Indentation(settings).Concat(rules).Select(pair => $"{pair.Key} = {pair.Value}"));

        return string.Join('\n', lines) + "\n";
    }
}
