using Basalt.Core.Model;
using Basalt.Core.Settings;
using Basalt.Workspace;
using Basalt.Workspace.CodeStyle;

namespace Basalt.Tests;

/// <summary>
/// The indentation the user chose in Settings, or the solution's .editorconfig where it says
/// otherwise, is what the formatter lays out, on Format Document and while typing.
/// </summary>
public sealed class CodeStyleFormattingTests : IDisposable
{
    private const string Source = "Class C\nSub M()\nDim x = 1\nEnd Sub\nEnd Class\n";

    private readonly string _root = Directory.CreateTempSubdirectory("basalt-style-format-").FullName;
    private readonly RoslynFormattingService _service = new();

    public void Dispose()
    {
        _service.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private static IdeSettings Indented(int size, bool spaces = true)
    {
        var settings = new IdeSettings();
        settings.Editor.IndentationSize = size;
        settings.Editor.ConvertTabsToSpaces = spaces;

        return settings;
    }

    private string WriteProjectFile(string name, string? editorConfig = null)
    {
        if (editorConfig is not null) File.WriteAllText(Path.Combine(_root, ".editorconfig"), editorConfig);

        var path = Path.Combine(_root, name);
        File.WriteAllText(path, Source);

        return path;
    }

    [Fact]
    public async Task TheIndentSizeFromSettingsIsWhatFormatDocumentLaysOut()
    {
        _service.CodeStyleDefaults = Indented(2);

        var result = await _service.FormatAsync(Source, SourceLanguage.VisualBasic);

        Assert.Equal("Class C\n  Sub M()\n    Dim x = 1\n  End Sub\nEnd Class\n", result.Text);
    }

    [Fact]
    public async Task AnotherIndentSizeGivesAnotherLayout()
    {
        _service.CodeStyleDefaults = Indented(8);

        var result = await _service.FormatAsync(Source, SourceLanguage.VisualBasic);

        Assert.Equal("Class C\n        Sub M()\n                Dim x = 1\n        End Sub\nEnd Class\n", result.Text);
    }

    [Fact]
    public async Task TabsInsteadOfSpacesWhenSettingsSayTabs()
    {
        _service.CodeStyleDefaults = Indented(4, spaces: false);

        var result = await _service.FormatAsync(Source, SourceLanguage.VisualBasic);

        Assert.Equal("Class C\n\tSub M()\n\t\tDim x = 1\n\tEnd Sub\nEnd Class\n", result.Text);
    }

    [Fact]
    public async Task AnEditorConfigAboveTheFileWinsOverTheUsersIndentSize()
    {
        _service.CodeStyleDefaults = Indented(2);
        var path = WriteProjectFile("A.vb", "root = true\n[*.vb]\nindent_size = 3\n");

        var result = await _service.ForFile(path).FormatAsync(Source, SourceLanguage.VisualBasic);

        Assert.Equal("Class C\n   Sub M()\n      Dim x = 1\n   End Sub\nEnd Class\n", result.Text);
    }

    [Fact]
    public async Task AnEditorConfigThatSaysTabsWinsOverSpacesInSettings()
    {
        _service.CodeStyleDefaults = Indented(4);
        var path = WriteProjectFile("A.vb", "root = true\n[*.vb]\nindent_style = tab\n");

        var result = await _service.ForFile(path).FormatAsync(Source, SourceLanguage.VisualBasic);

        Assert.Equal("Class C\n\tSub M()\n\t\tDim x = 1\n\tEnd Sub\nEnd Class\n", result.Text);
    }

    [Fact]
    public async Task WhereTheEditorConfigIsSilentTheUsersSettingsApply()
    {
        _service.CodeStyleDefaults = Indented(2);
        var path = WriteProjectFile("A.vb", "root = true\n[*.cs]\nindent_size = 8\n");

        var result = await _service.ForFile(path).FormatAsync(Source, SourceLanguage.VisualBasic);

        Assert.Equal("Class C\n  Sub M()\n    Dim x = 1\n  End Sub\nEnd Class\n", result.Text);
    }

    [Fact]
    public async Task WithoutAFileTheEditorConfigIsNotLookedFor()
    {
        _service.CodeStyleDefaults = Indented(2);
        WriteProjectFile("A.vb", "root = true\n[*.vb]\nindent_size = 3\n");

        var result = await _service.FormatAsync(Source, SourceLanguage.VisualBasic);

        Assert.StartsWith("Class C\n  Sub M()", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SelectionFormattingFollowsTheSameIndentation()
    {
        _service.CodeStyleDefaults = Indented(2);

        var result = await _service.FormatRangeAsync(Source, SourceLanguage.VisualBasic, 0, Source.Length);

        Assert.Contains("\n  Sub M()", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ANewLineIsIndentedByTheChosenSizeWhileTyping()
    {
        const string text = "Class C\nSub M()\n\nEnd Sub\nEnd Class\n";
        var position = text.IndexOf("\n\n", StringComparison.Ordinal) + 1;

        _service.CodeStyleDefaults = Indented(2);
        var two = await _service.GetIndentationAsync(text, SourceLanguage.VisualBasic, position);

        _service.CodeStyleDefaults = Indented(4);
        var four = await _service.GetIndentationAsync(text, SourceLanguage.VisualBasic, position);

        Assert.Equal(4, two);
        Assert.Equal(8, four);
    }

    [Fact]
    public async Task TheEditorConfigDecidesTheIndentationOfANewLineToo()
    {
        const string text = "Class C\nSub M()\n\nEnd Sub\nEnd Class\n";
        var position = text.IndexOf("\n\n", StringComparison.Ordinal) + 1;

        _service.CodeStyleDefaults = Indented(4);
        var path = WriteProjectFile("A.vb", "root = true\n[*.vb]\nindent_size = 2\n");

        var column = await _service.ForFile(path).GetIndentationAsync(text, SourceLanguage.VisualBasic, position);

        Assert.Equal(4, column);
    }

    [Fact]
    public async Task ALineTypedAtTheWrongColumnIsReindentedBySize()
    {
        const string text = "Class C\nSub M()\nDim x = 1\nEnd Sub\nEnd Class\n";
        var caret = text.IndexOf("Dim x = 1", StringComparison.Ordinal) + "Dim x = 1".Length;

        _service.CodeStyleDefaults = Indented(2);
        var result = await _service.FormatLineAsync(text, SourceLanguage.VisualBasic, caret);

        Assert.Contains("\n    Dim x = 1\n", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARepeatedFormatChangesNothing()
    {
        _service.CodeStyleDefaults = Indented(2);

        var once = await _service.FormatAsync(Source, SourceLanguage.VisualBasic);
        var twice = await _service.FormatAsync(once.Text, SourceLanguage.VisualBasic);

        Assert.False(twice.Changed);
    }

    [Fact]
    public void TheStyleOfAFileIsTheDefaultsPlusWhatTheNearestEditorConfigSays()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Sub"));
        File.WriteAllText(Path.Combine(_root, ".editorconfig"), "root = true\n[*.vb]\nindent_size = 3\ninsert_final_newline = true\n");
        File.WriteAllText(Path.Combine(_root, "Sub", ".editorconfig"), "[*.vb]\nindent_size = 5\n");

        var style = EffectiveCodeStyle.Resolve(Path.Combine(_root, "Sub", "A.vb"), Indented(2));

        Assert.Equal(5, style.IndentSize);
        Assert.True(style.InsertFinalNewline);
        Assert.Contains("indent_size", style.FromEditorConfig);
        Assert.DoesNotContain("indent_style", style.FromEditorConfig);
        Assert.False(style.UseTabs);
    }

    [Fact]
    public void RootEqualsTrueStopsTheSearchAbove()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Sub"));
        File.WriteAllText(Path.Combine(_root, ".editorconfig"), "[*.vb]\nindent_size = 7\n");
        File.WriteAllText(Path.Combine(_root, "Sub", ".editorconfig"), "root = true\n[*.vb]\ntrim_trailing_whitespace = true\n");

        var style = EffectiveCodeStyle.Resolve(Path.Combine(_root, "Sub", "A.vb"), Indented(2));

        Assert.Equal(2, style.IndentSize);
        Assert.True(style.TrimTrailingWhitespace);
    }

    [Fact]
    public void IndentSizeTabMeansAsWideAsATab()
    {
        File.WriteAllText(Path.Combine(_root, ".editorconfig"), "root = true\n[*.vb]\nindent_size = tab\ntab_width = 6\n");

        var style = EffectiveCodeStyle.Resolve(Path.Combine(_root, "A.vb"), Indented(2));

        Assert.Equal(6, style.IndentSize);
    }

    [Fact]
    public void WithoutAFileOnlyTheUsersDefaultsAreInForce()
    {
        var style = EffectiveCodeStyle.Resolve(null, Indented(3, spaces: false));

        Assert.Equal(3, style.IndentSize);
        Assert.True(style.UseTabs);
        Assert.Empty(style.FromEditorConfig);
    }

    [Fact]
    public void SavingAppliesTheFileRulesAndLeavesAFileWithNoRulesAlone()
    {
        var style = EffectiveCodeStyle.Resolve(null, new IdeSettings());

        Assert.Equal("a  \nb\n", SaveTextRules.Apply("a  \nb\n", style, "A.vb"));

        var settings = new IdeSettings();
        settings.CodeStyle.TrimTrailingWhitespace = true;
        settings.CodeStyle.InsertFinalNewline = true;
        settings.CodeStyle.EndOfLine = "crlf";

        var strict = EffectiveCodeStyle.Resolve(null, settings);

        Assert.Equal("a\r\nb\r\n", SaveTextRules.Apply("a  \nb\t", strict, "A.vb"));
    }

    [Fact]
    public void AFinalNewlineFollowsTheLineEndingTheFileAlreadyHas()
    {
        var settings = new IdeSettings();
        settings.CodeStyle.InsertFinalNewline = true;

        var style = EffectiveCodeStyle.Resolve(null, settings);

        Assert.Equal("a\r\nb\r\n", SaveTextRules.Apply("a\r\nb", style, "A.vb"));
        Assert.Equal("a\nb\n", SaveTextRules.Apply("a\nb", style, "A.vb"));
        Assert.Equal("", SaveTextRules.Apply("", style, "A.vb"));
    }

    [Fact]
    public void TheDefaultsOnThePageAreForVisualBasicSoOtherFilesAreLeftAloneUnlessAnEditorConfigAsked()
    {
        var settings = new IdeSettings();
        settings.CodeStyle.TrimTrailingWhitespace = true;

        File.WriteAllText(Path.Combine(_root, ".editorconfig"), "root = true\n[*.md]\ntrim_trailing_whitespace = true\n");
        var markdown = EffectiveCodeStyle.Resolve(Path.Combine(_root, "R.md"), settings);
        var plain = EffectiveCodeStyle.Resolve(Path.Combine(_root, "notes.txt"), settings);

        Assert.Equal("a\n", SaveTextRules.Apply("a  \n", markdown, Path.Combine(_root, "R.md")));
        Assert.Equal("a  \n", SaveTextRules.Apply("a  \n", plain, Path.Combine(_root, "notes.txt")));
    }
}
