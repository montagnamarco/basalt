using Basalt.Core.Localization;
using Basalt.Core.Settings;

namespace Basalt.Tests;

/// <summary>The code style the user chose is remembered, and an old settings file still opens.</summary>
public sealed class CodeStyleSettingsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("basalt-codestyle-settings-").FullName;

    private string SettingsFile => Path.Combine(_root, "settings.json");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static CodeStyleOption Option(string key) => CodeStyleCatalog.Find(key)!;

    [Fact]
    public void WhatTheUserChoseComesBackFromTheFile()
    {
        var store = new SettingsStore(SettingsFile);
        var settings = new IdeSettings();

        settings.CodeStyle.Set(
            Option("dotnet_style_qualification_for_field"),
            new CodeStyleChoice("true", CodeStyleSeverity.Warning));
        settings.CodeStyle.Set(
            Option("dotnet_style_require_accessibility_modifiers"),
            new CodeStyleChoice("always", CodeStyleSeverity.Suggestion));
        settings.CodeStyle.Set(
            Option("dotnet_sort_system_directives_first"),
            new CodeStyleChoice("false", null));
        settings.CodeStyle.EndOfLine = "crlf";
        settings.CodeStyle.TrimTrailingWhitespace = true;
        settings.CodeStyle.InsertFinalNewline = true;

        Assert.True(store.Save(settings));

        var reloaded = new SettingsStore(SettingsFile).Load().CodeStyle;

        Assert.Equal(
            new CodeStyleChoice("true", CodeStyleSeverity.Warning),
            reloaded.Get(Option("dotnet_style_qualification_for_field")));
        Assert.Equal(
            new CodeStyleChoice("always", CodeStyleSeverity.Suggestion),
            reloaded.Get(Option("dotnet_style_require_accessibility_modifiers")));
        Assert.Equal("false", reloaded.Get(Option("dotnet_sort_system_directives_first")).Value);
        Assert.Equal("crlf", reloaded.EndOfLine);
        Assert.True(reloaded.TrimTrailingWhitespace);
        Assert.True(reloaded.InsertFinalNewline);
    }

    [Fact]
    public void ASettingsFileWrittenBeforeCodeStyleExistedStillLoadsWithTheDefaults()
    {
        // What a version without this page wrote: other groups, no CodeStyle at all.
        File.WriteAllText(SettingsFile, """{ "Editor": { "FontSize": 15, "IndentationSize": 2 } }""");

        var settings = new SettingsStore(SettingsFile).Load();

        Assert.Equal(15, settings.Editor.FontSize);
        Assert.NotNull(settings.CodeStyle);
        Assert.Empty(settings.CodeStyle.Options);
        Assert.Equal("", settings.CodeStyle.EndOfLine);
        Assert.All(CodeStyleCatalog.Options, option =>
            Assert.Equal(option.Default, settings.CodeStyle.Get(option)));
    }

    [Fact]
    public void OnlyWhatDiffersFromTheDefaultIsKept()
    {
        var settings = new IdeSettings();
        var option = Option("dotnet_style_object_initializer");

        settings.CodeStyle.Set(option, new CodeStyleChoice("false", CodeStyleSeverity.Warning));
        Assert.Single(settings.CodeStyle.Options);

        // Back to the default: the entry goes, so a default changed later reaches this user too.
        settings.CodeStyle.Set(option, option.Default);
        Assert.Empty(settings.CodeStyle.Options);
    }

    [Fact]
    public void AHandEditedValueTheOptionDoesNotOfferFallsBackToTheDefault()
    {
        var settings = new IdeSettings();
        var option = Option("dotnet_style_require_accessibility_modifiers");

        settings.CodeStyle.Options[option.Key] = "sometimes:warning";

        Assert.Equal(option.Default, settings.CodeStyle.Get(option));
    }

    [Fact]
    public void ChangingTheCodeStyleMarksTheCodeStylePageAsChanged()
    {
        var settings = new IdeSettings();

        Assert.False(SettingsComparison.HasChangesIn(settings, nameof(IdeSettings.CodeStyle)));

        settings.CodeStyle.Set(
            Option("dotnet_style_prefer_auto_properties"),
            new CodeStyleChoice("false", CodeStyleSeverity.Suggestion));

        Assert.True(SettingsComparison.HasChangesIn(settings, nameof(IdeSettings.CodeStyle)));

        SettingsComparison.ResetGroup(settings, nameof(IdeSettings.CodeStyle));

        Assert.Empty(settings.CodeStyle.Options);
    }

    [Fact]
    public void NothingSpeaksOutOfTheBox()
    {
        // Several of these are suggestions in Visual Studio; here they would underline the code of
        // everyone who updates, so a rule stays on "refactoring only" until it is raised.
        Assert.All(
            CodeStyleCatalog.Options.Where(option => option.DefaultSeverity is not null),
            option => Assert.Equal(CodeStyleSeverity.Silent, option.DefaultSeverity));
    }

    [Theory]
    [InlineData("true:warning", "true", CodeStyleSeverity.Warning)]
    [InlineData("for_non_interface_members:silent", "for_non_interface_members", CodeStyleSeverity.Silent)]
    [InlineData("false", "false", null)]
    [InlineData("all:suggestion", "all", CodeStyleSeverity.Suggestion)]
    public void ReadsTheValueAndSeverityAnEditorConfigLineHas(string text, string value, CodeStyleSeverity? severity)
    {
        var parsed = CodeStyleChoice.Parse(text);

        Assert.Equal(value, parsed.Value);
        Assert.Equal(severity, parsed.Severity);
        Assert.Equal(text, parsed.ToEditorConfig());
    }

    [Fact]
    public void EveryOptionHasALabelAndEveryValueAndSeverityHasAName()
    {
        var missing = new List<string>();

        void Check(string key)
        {
            if (Localizer.Get(key) == key) missing.Add(key);
        }

        foreach (var group in Enum.GetValues<CodeStyleGroup>()) Check("CodeStyle_Group_" + group);

        foreach (var severity in new[] { "silent", "suggestion", "warning", "error" })
            Check("CodeStyle_Severity_" + severity);

        foreach (var option in CodeStyleCatalog.Options)
        {
            Check(option.LabelKey);

            if (!option.IsSeverityOnly)
                foreach (var value in option.Values) Check("CodeStyle_Value_" + value);
        }

        Assert.Empty(missing);
    }

    [Fact]
    public void ExportStatesIndentationAndEveryOptionInEditorConfigKeys()
    {
        var settings = new IdeSettings();
        settings.Editor.IndentationSize = 2;
        settings.Editor.ConvertTabsToSpaces = false;
        settings.CodeStyle.EndOfLine = "lf";
        settings.CodeStyle.Set(
            Option("dotnet_style_qualification_for_field"),
            new CodeStyleChoice("true", CodeStyleSeverity.Warning));

        var lines = CodeStyleCatalog.ForExport(settings).ToDictionary(pair => pair.Key, pair => pair.Value);

        Assert.Equal("tab", lines["indent_style"]);
        Assert.Equal("2", lines["indent_size"]);
        Assert.Equal("lf", lines["end_of_line"]);
        Assert.Equal("true:warning", lines["dotnet_style_qualification_for_field"]);

        // A naming rule left at its default is not written: a silent rule in front of the team's own would hide it.
        Assert.DoesNotContain(lines.Keys, key => key.StartsWith("dotnet_naming_", StringComparison.Ordinal));

        settings.CodeStyle.Set(
            Option("dotnet_naming_rule.basalt_interfaces_begin_with_i"),
            new CodeStyleChoice("true", CodeStyleSeverity.Warning));

        lines = CodeStyleCatalog.ForExport(settings).ToDictionary(pair => pair.Key, pair => pair.Value);

        Assert.Equal("warning", lines["dotnet_naming_rule.basalt_interfaces_begin_with_i.severity"]);
        Assert.Equal("I", lines["dotnet_naming_style.basalt_interfaces_begin_with_i_style.required_prefix"]);
    }
}
