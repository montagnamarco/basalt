using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Basalt.Core.Localization;
using Basalt.Core.Settings;
using Basalt.Shell;

namespace Basalt.Tests;

/// <summary>
/// The Code Style page of Settings: what the rows show, where an .editorconfig says otherwise, and
/// the export into the solution's own file.
/// </summary>
public sealed class CodeStylePageTests : IDisposable
{
    private const string Field = "dotnet_style_qualification_for_field";

    private const string TeamFile =
        "# Our team rules, do not remove\n" +
        "root = true\n" +
        "\n" +
        "[*]\n" +
        "charset = utf-8\n" +
        "\n" +
        "# Visual Basic only\n" +
        "[*.vb]\n" +
        "indent_size = 2\n" +
        "dotnet_diagnostic.IDE0003.severity = none\n" +
        "\n" +
        "[*.md]\n" +
        "trim_trailing_whitespace = false\n";

    private readonly string _root = Directory.CreateTempSubdirectory("basalt-style-page-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string EditorConfigPath => Path.Combine(_root, ".editorconfig");

    private string SolutionPath => Path.Combine(_root, "App.sln");

    private static IdeSettings Choosing(string key, string value, CodeStyleSeverity? severity)
    {
        var settings = new IdeSettings();
        settings.CodeStyle.Set(CodeStyleCatalog.Find(key)!, new CodeStyleChoice(value, severity));

        return settings;
    }

    private sealed class Opened(CodeStylePage page, Control content, List<EditorConfigExportPreview> confirmed)
    {
        public CodeStylePage Page { get; } = page;

        /// <summary>What the user was asked to confirm, one entry per time the dialog would have appeared.</summary>
        public List<EditorConfigExportPreview> Confirmed { get; } = confirmed;

        public T Named<T>(string name) where T : Control =>
            content.GetLogicalDescendants().OfType<T>().Single(control => control.Name == name);

        public IEnumerable<string?> Texts() =>
            content.GetLogicalDescendants().OfType<TextBlock>().Select(block => block.Text);
    }

    private Opened Open(IdeSettings settings, bool withSolution = true, bool confirm = true, string? solutionPath = null)
    {
        var confirmed = new List<EditorConfigExportPreview>();

        var page = new CodeStylePage(
            settings,
            change => change(),
            withSolution ? solutionPath ?? SolutionPath : null,
            preview =>
            {
                confirmed.Add(preview);
                return Task.FromResult(confirm);
            });

        return new Opened(page, page.Build(), confirmed);
    }

    [AvaloniaFact]
    public void TheRowsShowTheValueAndSeverityTheSettingsHold()
    {
        var settings = Choosing(Field, "true", CodeStyleSeverity.Warning);
        settings.CodeStyle.EndOfLine = "crlf";

        var opened = Open(settings, withSolution: false);

        Assert.Equal(Localizer.Get("CodeStyle_Value_true"),
            opened.Named<ComboBox>("Option_" + Field + "_Value").SelectedItem);
        Assert.Equal(Localizer.Get("CodeStyle_Severity_warning"),
            opened.Named<ComboBox>("Option_" + Field + "_Severity").SelectedItem);
        Assert.Equal(Localizer.Get(StringKeys.CodeStyleEndOfLineCrLf),
            opened.Named<ComboBox>("Option_end_of_line").SelectedItem);
    }

    [AvaloniaFact]
    public void EveryOptionOfTheCatalogHasARowAndNoneSpeaksOutOfTheBox()
    {
        var opened = Open(new IdeSettings(), withSolution: false);

        foreach (var option in CodeStyleCatalog.Options.Where(option => option.DefaultSeverity is not null))
        {
            var severity = opened.Named<ComboBox>("Option_" + option.Key + "_Severity");

            Assert.True(
                Equals(Localizer.Get("CodeStyle_Severity_silent"), severity.SelectedItem),
                $"{option.Key} does not start silent");
        }
    }

    [AvaloniaFact]
    public void ChoosingASeverityIsWrittenToTheSettings()
    {
        var settings = new IdeSettings();
        var opened = Open(settings, withSolution: false);

        opened.Named<ComboBox>("Option_" + Field + "_Severity").SelectedIndex = 3;

        var chosen = settings.CodeStyle.Get(CodeStyleCatalog.Find(Field)!);
        Assert.Equal(CodeStyleSeverity.Error, chosen.Severity);
    }

    [AvaloniaFact]
    public void ChoosingAValueKeepsTheSeverityTheRowHad()
    {
        var settings = Choosing(Field, "false", CodeStyleSeverity.Suggestion);
        var opened = Open(settings, withSolution: false);

        opened.Named<ComboBox>("Option_" + Field + "_Value").SelectedIndex = 0;

        var chosen = settings.CodeStyle.Get(CodeStyleCatalog.Find(Field)!);
        Assert.Equal("true", chosen.Value);
        Assert.Equal(CodeStyleSeverity.Suggestion, chosen.Severity);
    }

    [AvaloniaFact]
    public async Task ARowSaysSoWhenTheSolutionsEditorConfigSetsItsOption()
    {
        File.WriteAllText(EditorConfigPath, "[*.vb]\n" + Field + " = false:suggestion\nindent_size = 2\n");
        var opened = Open(Choosing(Field, "true", CodeStyleSeverity.Warning));

        await opened.Page.OverridesLoaded;

        var note = opened.Named<TextBlock>("Note_" + Field);
        Assert.True(note.IsVisible);
        Assert.Contains("false", note.Text);
        Assert.Contains(".editorconfig", note.Text);

        Assert.True(opened.Named<TextBlock>("Note_indent_size").IsVisible);
    }

    [AvaloniaFact]
    public async Task ARowTheEditorConfigIsSilentAboutCarriesNoNote()
    {
        File.WriteAllText(EditorConfigPath, "[*.vb]\n" + Field + " = false:suggestion\n");
        var opened = Open(new IdeSettings());

        await opened.Page.OverridesLoaded;

        Assert.False(opened.Named<TextBlock>("Note_dotnet_style_qualification_for_property").IsVisible);
        Assert.False(opened.Named<TextBlock>("Note_indent_size").IsVisible);
    }

    [AvaloniaFact]
    public async Task WithoutASolutionThePageSaysThereIsNoFileToReadOrWrite()
    {
        var opened = Open(new IdeSettings(), withSolution: false);

        await opened.Page.OverridesLoaded;

        Assert.Contains(Localizer.Get(StringKeys.CodeStyleNoSolution), opened.Texts());
        Assert.Equal(ExportOutcome.NoSolution, await opened.Page.ExportAsync());
        Assert.Empty(opened.Confirmed);
    }

    [AvaloniaFact]
    public async Task ExportMergesIntoTheExistingFileAndKeepsTheRest()
    {
        File.WriteAllText(EditorConfigPath, TeamFile);
        var opened = Open(Choosing(Field, "true", CodeStyleSeverity.Warning));

        var outcome = await opened.Page.ExportAsync();

        Assert.Equal(ExportOutcome.Written, outcome);

        var written = File.ReadAllText(EditorConfigPath);
        Assert.Contains("# Our team rules, do not remove\n", written);
        Assert.Contains("# Visual Basic only\n", written);
        Assert.Contains("charset = utf-8\n", written);
        Assert.Contains("dotnet_diagnostic.IDE0003.severity = none\n", written);
        Assert.Contains("[*.md]\ntrim_trailing_whitespace = false\n", written);
        Assert.Equal("true:warning", EditorConfigText.ValueIn(written, CodeStyleCatalog.ExportSection, Field));
    }

    [AvaloniaFact]
    public async Task ExportShowsWhatWillChangeBeforeAnythingIsWritten()
    {
        File.WriteAllText(EditorConfigPath, TeamFile);
        var opened = Open(Choosing(Field, "true", CodeStyleSeverity.Warning));

        await opened.Page.ExportAsync();

        var preview = Assert.Single(opened.Confirmed);
        Assert.Equal(EditorConfigPath, preview.Path);
        Assert.True(preview.Exists);
        Assert.Contains(preview.Merge.Changes, change =>
            change.Key == Field && change.Kind == EditorConfigChangeKind.Added);
    }

    [AvaloniaFact]
    public async Task CancellingTheExportWritesNothing()
    {
        File.WriteAllText(EditorConfigPath, TeamFile);
        var opened = Open(Choosing(Field, "true", CodeStyleSeverity.Warning), confirm: false);

        var outcome = await opened.Page.ExportAsync();

        Assert.Equal(ExportOutcome.Cancelled, outcome);
        Assert.Equal(TeamFile, File.ReadAllText(EditorConfigPath));
    }

    [AvaloniaFact]
    public async Task CancellingTheExportDoesNotCreateTheFile()
    {
        var opened = Open(Choosing(Field, "true", CodeStyleSeverity.Warning), confirm: false);

        await opened.Page.ExportAsync();

        Assert.False(File.Exists(EditorConfigPath));
    }

    [AvaloniaFact]
    public async Task ExportCreatesTheFileWhenTheSolutionHasNone()
    {
        var opened = Open(Choosing(Field, "true", CodeStyleSeverity.Warning));

        Assert.Equal(ExportOutcome.Written, await opened.Page.ExportAsync());

        Assert.False(Assert.Single(opened.Confirmed).Exists);
        Assert.Equal("true:warning",
            EditorConfigText.ValueIn(File.ReadAllText(EditorConfigPath), CodeStyleCatalog.ExportSection, Field));
    }

    [AvaloniaFact]
    public async Task ExportingAgainWithNothingNewAsksNothingAndWritesNothing()
    {
        var opened = Open(Choosing(Field, "true", CodeStyleSeverity.Warning));
        await opened.Page.ExportAsync();
        var firstWrite = File.GetLastWriteTimeUtc(EditorConfigPath);

        var outcome = await opened.Page.ExportAsync();

        Assert.Equal(ExportOutcome.Nothing, outcome);
        Assert.Single(opened.Confirmed);
        Assert.Equal(firstWrite, File.GetLastWriteTimeUtc(EditorConfigPath));
    }

    [AvaloniaFact]
    public async Task AfterAnExportTheRowsSayTheFileNowDecidesThem()
    {
        var opened = Open(Choosing(Field, "true", CodeStyleSeverity.Warning));
        await opened.Page.OverridesLoaded;
        Assert.False(opened.Named<TextBlock>("Note_" + Field).IsVisible);

        await opened.Page.ExportAsync();
        await opened.Page.OverridesLoaded;

        Assert.True(opened.Named<TextBlock>("Note_" + Field).IsVisible);
    }

    [AvaloniaFact]
    public async Task ANewFileInsideARepositoryThatHasAnEditorConfigAboveDoesNotCutItOff()
    {
        var outer = Path.Combine(_root, "outer");
        var inner = Path.Combine(outer, "inner");
        Directory.CreateDirectory(inner);
        File.WriteAllText(Path.Combine(outer, ".editorconfig"), TeamFile);

        var opened = Open(Choosing(Field, "true", CodeStyleSeverity.Warning), solutionPath: Path.Combine(inner, "App.sln"));

        Assert.Equal(ExportOutcome.Written, await opened.Page.ExportAsync());

        var written = File.ReadAllText(Path.Combine(inner, ".editorconfig"));
        Assert.DoesNotContain("root = true", written);
        Assert.Equal("true:warning", EditorConfigText.ValueIn(written, CodeStyleCatalog.ExportSection, Field));
    }

    [AvaloniaFact]
    public async Task ExportTakesBackTheNamingRuleItWroteOnceTheUserTurnedItOff()
    {
        const string Rule = "dotnet_naming_rule.basalt_members_pascal_case";

        File.WriteAllText(EditorConfigPath, TeamFile + "\n[*.vb]\ndotnet_naming_rule.team_own.severity = warning\n");
        var settings = Choosing(Rule, "true", CodeStyleSeverity.Warning);
        var opened = Open(settings);

        await opened.Page.ExportAsync();
        Assert.Equal("warning", EditorConfigText.ValueIn(File.ReadAllText(EditorConfigPath), CodeStyleCatalog.ExportSection, Rule + ".severity"));

        // The user turns the rule off in Settings and exports again.
        settings.CodeStyle.Set(CodeStyleCatalog.Find(Rule)!, new CodeStyleChoice("false", CodeStyleSeverity.Silent));

        Assert.Equal(ExportOutcome.Written, await opened.Page.ExportAsync());

        var written = File.ReadAllText(EditorConfigPath);
        Assert.DoesNotContain("basalt_members_pascal_case", written);
        Assert.Contains("dotnet_naming_rule.team_own.severity = warning", written);
        Assert.Contains(opened.Confirmed[^1].Merge.Changes, change =>
            change.Key == Rule + ".severity" && change.Kind == EditorConfigChangeKind.Removed);
    }

    [AvaloniaFact]
    public async Task AnEditorConfigThatCannotBeReadIsReportedNotThrown()
    {
        File.WriteAllText(EditorConfigPath, TeamFile);
        var opened = Open(Choosing(Field, "true", CodeStyleSeverity.Warning));

        // Held open without sharing: reading it fails the way a file locked by another program does.
        using var lockedByAnotherProgram = new FileStream(EditorConfigPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var outcome = await opened.Page.ExportAsync();

        Assert.Equal(ExportOutcome.Failed, outcome);
        Assert.Empty(opened.Confirmed);

        var report = Localizer.Get(StringKeys.CodeStyleExportReadFailed, EditorConfigPath, "");
        Assert.Contains(opened.Texts(), text => text is not null && text.StartsWith(report.TrimEnd(), StringComparison.Ordinal));
    }

    [AvaloniaFact]
    public async Task TheSettingsWindowOffersThePageAndSavesWhatIsChosenOnIt()
    {
        var store = new SettingsStore(Path.Combine(_root, "settings.json"));
        var exported = new List<EditorConfigExportPreview>();

        var window = new SettingsWindow(store, null)
        {
            SolutionPath = SolutionPath,
            ConfirmExportForTests = preview =>
            {
                exported.Add(preview);
                return Task.FromResult(true);
            }
        };

        var pageName = Localizer.Get(StringKeys.SettingsCodeStyle);
        window.SelectCategoryForTests(window.Categories.ToList().IndexOf(pageName));

        var content = Assert.IsAssignableFrom<Control>(window.CurrentPage);
        var severity = content.GetLogicalDescendants().OfType<ComboBox>()
            .Single(box => box.Name == "Option_" + Field + "_Severity");

        severity.SelectedIndex = 2;

        Assert.Equal(
            CodeStyleSeverity.Warning,
            store.Load().CodeStyle.Get(CodeStyleCatalog.Find(Field)!).Severity);

        Assert.Equal(ExportOutcome.Written, await window.CodeStyle!.ExportAsync());
        Assert.Single(exported);
        Assert.True(File.Exists(EditorConfigPath));
    }
}
