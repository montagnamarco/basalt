using Basalt.Core.Settings;

namespace Basalt.Tests;

/// <summary>
/// Exporting writes the chosen options into an .editorconfig a team already keeps,
/// and leaves everything else in it as it was.
/// </summary>
public sealed class EditorConfigExportTests : IDisposable
{
    private const string Section = CodeStyleCatalog.ExportSection;

    private readonly string _root = Directory.CreateTempSubdirectory("basalt-editorconfig-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static IReadOnlyList<KeyValuePair<string, string>> Pairs(params (string Key, string Value)[] pairs) =>
        [.. pairs.Select(pair => new KeyValuePair<string, string>(pair.Key, pair.Value))];

    private const string TeamFile =
        "# Our team rules, do not remove\n" +
        "root = true\n" +
        "\n" +
        "[*]\n" +
        "charset = utf-8\n" +
        "\n" +
        "# Visual Basic only\n" +
        "[*.vb]\n" +
        "indent_size = 2   \n" +
        "dotnet_diagnostic.IDE0003.severity = none\n" +
        "\n" +
        "[*.md]\n" +
        "trim_trailing_whitespace = false\n";

    [Fact]
    public void AKeyTheSectionHasChangesInPlaceAndTheRestOfTheFileIsUntouched()
    {
        var merge = EditorConfigText.Merge(TeamFile, Section, Pairs(("indent_size", "4")));

        var expected = TeamFile.Replace("indent_size = 2   ", "indent_size = 4");

        Assert.Equal(expected, merge.Text);
        Assert.Equal(EditorConfigChangeKind.Updated, Assert.Single(merge.Changes).Kind);
        Assert.Equal("2", merge.Changes[0].OldValue);
    }

    [Fact]
    public void ANewKeyGoesAfterTheLastSettingOfTheSectionAndCommentsStayWhereTheyWere()
    {
        var merge = EditorConfigText.Merge(TeamFile, Section, Pairs(("dotnet_style_qualification_for_field", "true:warning")));

        var expected = TeamFile.Replace(
            "dotnet_diagnostic.IDE0003.severity = none\n",
            "dotnet_diagnostic.IDE0003.severity = none\ndotnet_style_qualification_for_field = true:warning\n");

        Assert.Equal(expected, merge.Text);
        Assert.Contains("# Our team rules, do not remove", merge.Text);
        Assert.Contains("# Visual Basic only", merge.Text);
        Assert.Contains("dotnet_diagnostic.IDE0003.severity = none", merge.Text);
        Assert.Equal(EditorConfigChangeKind.Added, Assert.Single(merge.Changes).Kind);
    }

    [Fact]
    public void AFileWithoutTheSectionGetsItAtTheEnd()
    {
        const string existing = "root = true\n\n[*]\ncharset = utf-8\n";

        var merge = EditorConfigText.Merge(existing, Section, Pairs(("indent_size", "4"), ("indent_style", "space")));

        Assert.Equal(existing + "\n[*.vb]\nindent_size = 4\nindent_style = space\n", merge.Text);
    }

    [Fact]
    public void ExportingTheSameThingTwiceChangesNothing()
    {
        var pairs = Pairs(("indent_size", "4"), ("dotnet_style_prefer_auto_properties", "true:silent"));

        var first = EditorConfigText.Merge(TeamFile, Section, pairs);
        var second = EditorConfigText.Merge(first.Text, Section, pairs);

        Assert.Equal(first.Text, second.Text);
        Assert.False(second.HasChanges);
        Assert.All(second.Changes, change => Assert.Equal(EditorConfigChangeKind.Unchanged, change.Kind));
    }

    [Fact]
    public void KeysAreMatchedWithoutRegardToCaseAndSpacing()
    {
        const string existing = "[*.vb]\n  Indent_Size=2\n";

        var merge = EditorConfigText.Merge(existing, Section, Pairs(("indent_size", "8")));

        Assert.Equal("[*.vb]\n  Indent_Size= 8\n", merge.Text);
    }

    [Fact]
    public void WindowsLineEndingsAndAMissingFinalNewlineAreKept()
    {
        var existing = "[*.vb]\r\nindent_size = 2";

        var merge = EditorConfigText.Merge(existing, Section, Pairs(("indent_style", "space")));

        Assert.Equal("[*.vb]\r\nindent_size = 2\r\nindent_style = space", merge.Text);
    }

    [Fact]
    public void NoFileAtAllYieldsANewOneWithTheSection()
    {
        var merge = EditorConfigText.Merge(null, Section, Pairs(("indent_size", "4")));

        Assert.StartsWith("#", merge.Text, StringComparison.Ordinal);
        Assert.Contains("root = true\n\n[*.vb]\nindent_size = 4\n", merge.Text);
        Assert.Equal(EditorConfigChangeKind.Added, Assert.Single(merge.Changes).Kind);
    }

    [Fact]
    public void AByteOrderMarkTheFileHadIsKeptWhenItIsWrittenBack()
    {
        var path = Path.Combine(_root, ".editorconfig");
        File.WriteAllText(path, "[*.vb]\nindent_size = 2\n", new System.Text.UTF8Encoding(true));

        var merge = EditorConfigText.Merge(EditorConfigText.ReadFile(path), Section, Pairs(("indent_size", "4")));
        EditorConfigText.WriteFile(path, merge.Text);

        var bytes = File.ReadAllBytes(path);

        Assert.Equal([0xEF, 0xBB, 0xBF], bytes[..3]);
        Assert.Equal("[*.vb]\nindent_size = 4\n", File.ReadAllText(path));
    }

    [Fact]
    public void TheFullExportKeepsEveryUnrelatedLineOfARealisticFile()
    {
        var settings = new IdeSettings();
        settings.CodeStyle.Set(
            CodeStyleCatalog.Find("dotnet_style_qualification_for_field")!,
            new CodeStyleChoice("true", CodeStyleSeverity.Warning));

        var merge = EditorConfigText.Merge(TeamFile, Section, CodeStyleCatalog.ForExport(settings));

        // Every line the team wrote, in its order, still there.
        var kept = TeamFile.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var remaining = merge.Text.Split('\n');
        var cursor = 0;

        foreach (var line in kept)
        {
            var found = Array.FindIndex(remaining, cursor, candidate => candidate.StartsWith(line.Split('=')[0].TrimEnd(), StringComparison.Ordinal));

            Assert.True(found >= 0, $"lost or reordered: {line}");
            cursor = found;
        }

        Assert.Equal("true:warning", EditorConfigText.ValueIn(merge.Text, Section, "dotnet_style_qualification_for_field"));
        Assert.Equal("none", EditorConfigText.ValueIn(merge.Text, Section, "dotnet_diagnostic.IDE0003.severity"));
        Assert.Equal("false", EditorConfigText.ValueIn(merge.Text, "[*.md]", "trim_trailing_whitespace"));
    }

    [Fact]
    public void ANewFileSaysRootOnlyWhenNothingAboveItNeedsToStayInForce()
    {
        var outermost = EditorConfigText.Merge(null, Section, Pairs(("indent_size", "4")), startsTree: true);
        var nested = EditorConfigText.Merge(null, Section, Pairs(("indent_size", "4")), startsTree: false);

        Assert.Contains("root = true", outermost.Text);
        Assert.DoesNotContain("root", nested.Text);
        Assert.Equal("4", EditorConfigText.ValueIn(nested.Text, Section, "indent_size"));
    }

    [Fact]
    public void AnEditorConfigInAFolderAboveIsFound()
    {
        var inner = Directory.CreateDirectory(Path.Combine(_root, "a", "b")).FullName;

        Assert.False(File.Exists(Path.Combine(_root, ".editorconfig")));
        File.WriteAllText(Path.Combine(_root, "a", ".editorconfig"), "root = true\n");

        Assert.True(EditorConfigText.HasParentFile(inner));
        Assert.True(EditorConfigText.HasParentFile(Path.Combine(inner, "c")));
    }

    [Fact]
    public void RetiredKeysLeaveTheFileAndNothingElseDoes()
    {
        const string existing =
            "[*.vb]\n" +
            "dotnet_naming_rule.basalt_members_pascal_case.severity = warning\n" +
            "dotnet_naming_rule.team_rule.severity = error\n" +
            "indent_size = 2\n";

        var merge = EditorConfigText.Merge(
            existing, Section, Pairs(("indent_size", "2")),
            retired: ["dotnet_naming_rule.basalt_members_pascal_case.severity", "dotnet_naming_rule.basalt_types_pascal_case.severity"]);

        Assert.Equal("[*.vb]\ndotnet_naming_rule.team_rule.severity = error\nindent_size = 2\n", merge.Text);

        var removed = Assert.Single(merge.Changes, change => change.Kind == EditorConfigChangeKind.Removed);
        Assert.Equal("warning", removed.OldValue);
        Assert.True(merge.HasChanges);
    }

    [Fact]
    public void ANamingRuleBackAtItsDefaultIsRetiredAndNeverWritten()
    {
        var settings = new IdeSettings();
        var rule = CodeStyleCatalog.Find("dotnet_naming_rule.basalt_members_pascal_case")!;

        Assert.DoesNotContain(CodeStyleCatalog.ForExport(settings), pair => pair.Key.Contains("basalt_", StringComparison.Ordinal));
        Assert.Contains("dotnet_naming_rule.basalt_members_pascal_case.severity", CodeStyleCatalog.RetiredKeys(settings));

        settings.CodeStyle.Set(rule, new CodeStyleChoice("true", CodeStyleSeverity.Warning));

        Assert.Contains(CodeStyleCatalog.ForExport(settings), pair => pair.Key == "dotnet_naming_rule.basalt_members_pascal_case.severity");
        Assert.DoesNotContain("dotnet_naming_rule.basalt_members_pascal_case.severity", CodeStyleCatalog.RetiredKeys(settings));
    }
}
