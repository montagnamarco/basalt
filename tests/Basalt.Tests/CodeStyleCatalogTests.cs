using Basalt.Core.Settings;
using Basalt.Workspace.CodeStyle;
using Microsoft.CodeAnalysis;

namespace Basalt.Tests;

/// <summary>
/// Every option on the Code Style page reaches a real Roslyn analyzer.
///
/// An option is in the catalog only because Roslyn's Visual Basic analyzers read
/// it; this proves it with the analyzer itself, not by assuming. A probe is a
/// piece of code that breaks the preference, run twice: with the option at the
/// default (the rule reports nothing visible) and raised to a warning.
/// </summary>
public sealed class CodeStyleCatalogTests
{
    private sealed record Probe(string Key, string Value, string DiagnosticId, string Code);

    private static string Method(string body, string header = "Public Sub M()") =>
        CodeStyleWorkspace.InClass($"    {header}\n{body}\n    End Sub");

    private static readonly Probe[] Probes =
    [
        new("dotnet_style_qualification_for_field", "true", "IDE0009",
            CodeStyleWorkspace.InClass("    Private f As Integer\n    Public Sub M()\n        f = 1\n    End Sub")),
        new("dotnet_style_qualification_for_property", "true", "IDE0009",
            CodeStyleWorkspace.InClass("    Public Property Q As Integer\n    Public Sub M()\n        Q = 1\n    End Sub")),
        new("dotnet_style_qualification_for_method", "true", "IDE0009",
            CodeStyleWorkspace.InClass("    Public Sub N()\n    End Sub\n    Public Sub M()\n        N()\n    End Sub")),
        // Roslyn's Visual Basic analyzer does not ask for "Me." in front of an event named in AddHandler
        // or RaiseEvent, so the event rule is proved in the other direction: a needless "Me." is reported.
        new("dotnet_style_qualification_for_event", "false", "IDE0003",
            CodeStyleWorkspace.InClass("    Public Event E As EventHandler\n    Public Sub M()\n        Dim h As EventHandler = Nothing\n        AddHandler Me.E, h\n    End Sub")),

        new("dotnet_style_predefined_type_for_locals_parameters_members", "true", "IDE0049",
            Method("        Dim x As Int32 = 1\n        Console.WriteLine(x)")),
        new("dotnet_style_predefined_type_for_member_access", "true", "IDE0049",
            Method("        Dim x = Int32.MaxValue\n        Console.WriteLine(x)")),

        new("dotnet_style_object_initializer", "true", "IDE0017",
            Method("        Dim p As New P()\n        p.A = 1\n        Console.WriteLine(p)")),
        new("dotnet_style_collection_initializer", "true", "IDE0028",
            Method("        Dim l As New System.Collections.Generic.List(Of Integer)()\n        l.Add(1)\n        Console.WriteLine(l)")),
        new("dotnet_style_explicit_tuple_names", "true", "IDE0033",
            Method("        Dim t = (a:=1, b:=2)\n        Console.WriteLine(t.Item1)")),
        new("dotnet_style_prefer_inferred_tuple_names", "true", "IDE0037",
            Method("        Dim a = 1\n        Dim b = 2\n        Dim t = (a:=a, b:=b)\n        Console.WriteLine(t)")),
        new("dotnet_style_prefer_inferred_anonymous_type_member_names", "true", "IDE0037",
            Method("        Dim a = 1\n        Dim q = New With {.a = a}\n        Console.WriteLine(q)")),
        new("dotnet_style_null_propagation", "true", "IDE0031",
            Method("        Dim o As Object = Nothing\n        Dim r As String = If(o Is Nothing, Nothing, o.ToString())\n        Console.WriteLine(r)")),
        new("dotnet_style_coalesce_expression", "true", "IDE0029",
            Method("        Dim o As String = Nothing\n        Dim r = If(o Is Nothing, \"a\", o)\n        Console.WriteLine(r)")),
        new("visual_basic_style_prefer_isnot_expression", "true", "IDE0084",
            Method("        Dim o As Object = Nothing\n        Dim b = Not o Is Nothing\n        Console.WriteLine(b)")),
        new("visual_basic_style_prefer_simplified_object_creation", "true", "IDE0140",
            Method("        Dim p As P = New P()\n        Console.WriteLine(p)")),
        new("dotnet_style_prefer_auto_properties", "true", "IDE0032",
            CodeStyleWorkspace.InClass("    Private _v As Integer\n    Public Property V As Integer\n        Get\n            Return _v\n        End Get\n        Set(value As Integer)\n            _v = value\n        End Set\n    End Property")),
        new("dotnet_style_prefer_compound_assignment", "true", "IDE0054",
            Method("        Dim i = 0\n        i = i + 1\n        Console.WriteLine(i)")),
        new("dotnet_style_prefer_conditional_expression_over_assignment", "true", "IDE0045",
            Method("        Dim r As Integer\n        If Environment.TickCount > 0 Then\n            r = 1\n        Else\n            r = 2\n        End If\n        Console.WriteLine(r)")),
        new("dotnet_style_prefer_conditional_expression_over_return", "true", "IDE0046",
            CodeStyleWorkspace.InClass("    Public Function F() As Integer\n        If Environment.TickCount > 0 Then\n            Return 1\n        Else\n            Return 2\n        End If\n    End Function")),

        new("dotnet_style_readonly_field", "true", "IDE0044",
            CodeStyleWorkspace.InClass("    Private f As Integer = 1\n    Public Function G() As Integer\n        Return f\n    End Function")),
        new("dotnet_style_require_accessibility_modifiers", "always", "IDE0040",
            CodeStyleWorkspace.InClass("    Sub N()\n    End Sub")),
        new("visual_basic_preferred_modifier_order", CodeStyleCatalog.DefaultModifierOrder, "IDE0036",
            CodeStyleWorkspace.InClass("    Shared Public Sub N()\n    End Sub")),

        new("dotnet_code_quality_unused_parameters", "all", "IDE0060",
            CodeStyleWorkspace.InClass("    Private Sub N(unused As Integer)\n    End Sub")),
        new("visual_basic_style_unused_value_assignment_preference", "unused_local_variable", "IDE0059",
            Method("        Dim x As Integer = 1\n        x = 2\n        Console.WriteLine(x)")),
        new("visual_basic_style_unused_value_expression_statement_preference", "unused_local_variable", "IDE0058",
            CodeStyleWorkspace.InClass("    Public Function F() As Integer\n        Return 1\n    End Function\n    Public Sub M()\n        F()\n    End Sub")),

        new("dotnet_naming_rule.basalt_types_pascal_case", "true", "IDE1006",
            "Public Class lowerCase\nEnd Class\n"),
        new("dotnet_naming_rule.basalt_members_pascal_case", "true", "IDE1006",
            CodeStyleWorkspace.InClass("    Public Sub doWork()\n    End Sub")),
        new("dotnet_naming_rule.basalt_interfaces_begin_with_i", "true", "IDE1006",
            "Public Interface Walker\nEnd Interface\n")
    ];

    public static TheoryData<string> ProbedKeys() => [.. Probes.Select(probe => probe.Key)];

    private static async Task<List<Diagnostic>> RunAsync(Probe probe, IdeSettings settings)
    {
        var document = CodeStyleWorkspace.Create(probe.Code, settings);

        // On the thread pool, as the language service runs them.
        var found = await Task.Run(() => CodeStyleAnalyzers.AnalyzeAsync(document, null, CancellationToken.None));

        return [.. found.Where(d => d.Id == probe.DiagnosticId)];
    }

    [Theory]
    [MemberData(nameof(ProbedKeys))]
    public async Task TheAnalyzerReportsAtTheSeverityTheOptionNames(string key)
    {
        var probe = Probes.Single(p => p.Key == key);
        var option = CodeStyleCatalog.Find(key)!;
        var settings = new IdeSettings();

        settings.CodeStyle.Set(option, new CodeStyleChoice(probe.Value, CodeStyleSeverity.Warning));

        var raised = await RunAsync(probe, settings);

        // Some rules also report a hidden marker that fades the code a fix would remove.
        Assert.Contains(raised, d => d.Severity == DiagnosticSeverity.Warning);
    }

    [Theory]
    [MemberData(nameof(ProbedKeys))]
    public async Task AtTheDefaultTheRuleReportsNothingVisible(string key)
    {
        var probe = Probes.Single(p => p.Key == key);

        var settings = new IdeSettings();
        var document = CodeStyleWorkspace.Create(probe.Code, settings);

        // The service analyses a document only when some rule is visible, so that is what must stay false.
        var anyVisible = await Task.Run(() => CodeStyleAnalyzers.AnyRuleVisibleAsync(document, CancellationToken.None));

        Assert.False(anyVisible, "a rule at its default made the analysis run.");

        // A naming rule left at its default writes nothing and Roslyn's own default for it applies;
        // that is never shown because of the check above. Every other rule is also quiet when run.
        if (CodeStyleCatalog.Find(key)!.Naming is not null) return;

        var quiet = await RunAsync(probe, settings);

        Assert.DoesNotContain(quiet, d => d.Severity != DiagnosticSeverity.Hidden);
    }

    [Fact]
    public void EveryOptionInTheCatalogHasAProbe()
    {
        var unprobed = CodeStyleCatalog.Options
            .Where(option => option.DiagnosticIds.Count > 0)
            .Select(option => option.Key)
            .Except(Probes.Select(probe => probe.Key))
            .ToList();

        Assert.Empty(unprobed);
    }

    [Fact]
    public void EveryDiagnosticTheCatalogNamesHasAnAnalyzer()
    {
        var offered = CodeStyleAnalyzers.Found
            .SelectMany(analyzer => analyzer.SupportedDiagnostics)
            .Select(descriptor => descriptor.Id)
            .ToHashSet();

        var missing = CodeStyleCatalog.Options
            .SelectMany(option => option.DiagnosticIds)
            .Distinct()
            .Where(id => !offered.Contains(id))
            .ToList();

        Assert.Empty(missing);
    }
}
