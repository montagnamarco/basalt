using Basalt.Core.Settings;
using Basalt.Workspace.CodeStyle;
using Microsoft.CodeAnalysis;

namespace Basalt.Tests;

/// <summary>
/// Rules a team wrote in its own .editorconfig, outside the keys the Code Style page knows, reach
/// the problems list as they do in Visual Studio, and the page's own silent naming rules never
/// shadow them.
/// </summary>
public sealed class CodeStyleTeamRulesTests
{
    private const string BadMethodName = "Public Class C\n    Public Sub bad()\n    End Sub\nEnd Class\n";

    private const string TeamNamingRule =
        "[*.vb]\n" +
        "dotnet_naming_rule.team_methods.severity = warning\n" +
        "dotnet_naming_rule.team_methods.symbols = team_methods\n" +
        "dotnet_naming_rule.team_methods.style = team_pascal\n" +
        "dotnet_naming_symbols.team_methods.applicable_kinds = method\n" +
        "dotnet_naming_symbols.team_methods.applicable_accessibilities = *\n" +
        "dotnet_naming_style.team_pascal.capitalization = pascal_case\n";

    private static async Task<(bool AnyVisible, IReadOnlyList<Diagnostic> Found)> RunAsync(
        string code, string editorConfig, IdeSettings? settings = null)
    {
        var document = CodeStyleWorkspace.Create(code, settings, editorConfig);

        // On the thread pool, as the language service runs them.
        return await Task.Run(async () =>
        {
            var visible = await CodeStyleAnalyzers.AnyRuleVisibleAsync(document, CancellationToken.None);
            var found = await CodeStyleAnalyzers.AnalyzeAsync(document, null, CancellationToken.None);

            return (visible, found);
        });
    }

    [Fact]
    public async Task ATeamNamingRuleAtWarningIsReportedWithoutRaisingAnyRuleOfThePage()
    {
        var (visible, found) = await RunAsync(BadMethodName, TeamNamingRule);

        Assert.True(visible, "the team's naming rule was not seen as raised.");
        Assert.Contains(found, d => d.Id == "IDE1006" && d.Severity == DiagnosticSeverity.Warning);
    }

    [Fact]
    public async Task TheDefaultNamingRulesOfThePageNeverStandInFrontOfTheTeamsOwn()
    {
        // The page's rules are silent and cover the same kinds of symbol; Roslyn applies the first
        // rule that matches, so written by default they hid the team's warning behind "refactoring only".
        var (_, found) = await RunAsync(BadMethodName, TeamNamingRule, new IdeSettings());

        Assert.DoesNotContain(found, d => d.Id == "IDE1006" && d.Severity == DiagnosticSeverity.Hidden);
    }

    [Fact]
    public async Task ABulkSeverityInTheEditorConfigRaisesTheStyleRules()
    {
        var (visible, found) = await RunAsync(BadMethodName, "[*.vb]\ndotnet_analyzer_diagnostic.severity = warning\n");

        Assert.True(visible, "the bulk severity was not seen as raising the rules.");
        Assert.Contains(found, d => d.Id == "IDE1006" && d.Severity == DiagnosticSeverity.Warning);
    }

    [Fact]
    public async Task ABulkSeverityForTheStyleCategoryRaisesTheStyleRules()
    {
        const string code = "Public Class C\n    Private _f As Integer\n    Public Sub M()\n        _f = 1\n    End Sub\nEnd Class\n";

        var (visible, _) = await RunAsync(code, "[*.vb]\ndotnet_analyzer_diagnostic.category-Style.severity = suggestion\n");

        Assert.True(visible);
    }

    [Fact]
    public async Task NamingRulesTheUserChoseGiveWayToTheOnesTheProjectDefines()
    {
        // Equally specific rules are tried in an order that depends on their names, which the team chooses:
        // with this name the user's rules, raised to errors, used to come first and hide the team's suggestion.
        var settings = new IdeSettings();

        foreach (var rule in new[] { "basalt_members_pascal_case", "basalt_types_pascal_case", "basalt_interfaces_begin_with_i" })
        {
            settings.CodeStyle.Set(
                CodeStyleCatalog.Find("dotnet_naming_rule." + rule)!,
                new CodeStyleChoice("true", CodeStyleSeverity.Error));
        }

        var (_, found) = await RunAsync(BadMethodName, TeamNamingRule.Replace("= warning", "= suggestion"), settings);

        Assert.Contains(found, d => d.Id == "IDE1006" && d.Severity == DiagnosticSeverity.Info);
        Assert.DoesNotContain(found, d => d.Id == "IDE1006" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task WithoutNamingRulesOfTheProjectTheUsersChoiceApplies()
    {
        var settings = new IdeSettings();
        settings.CodeStyle.Set(
            CodeStyleCatalog.Find("dotnet_naming_rule.basalt_members_pascal_case")!,
            new CodeStyleChoice("true", CodeStyleSeverity.Warning));

        var (_, found) = await RunAsync(BadMethodName, "[*.vb]\nindent_size = 4\n", settings);

        Assert.Contains(found, d => d.Id == "IDE1006" && d.Severity == DiagnosticSeverity.Warning);
    }
}
