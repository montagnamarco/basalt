using System.Collections.Immutable;
using System.Reflection;
using Basalt.Core.Settings;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace Basalt.Workspace.CodeStyle;

/// <summary>
/// Runs Roslyn's own code style analyzers (the IDE0xxx family) on a document.
///
/// Visual Studio ships them in the Features assemblies, the ones this IDE already
/// loads for completion and code fixes. Their export attribute is internal, so
/// they are found by reflection, the way the code fix providers are. Only those
/// that report a diagnostic the catalog lists are run: the Features assemblies
/// hold hundreds, and each would cost time on every typing pause.
/// </summary>
public static class CodeStyleAnalyzers
{
    private static readonly Lazy<ImmutableArray<DiagnosticAnalyzer>> Analyzers = new(Discover);

    /// <summary>The analyzers found, for tests to check that each catalog id has one.</summary>
    public static IReadOnlyList<DiagnosticAnalyzer> Found => Analyzers.Value;

    /// <summary>
    /// The style diagnostics of a document.
    ///
    /// Hidden diagnostics are included: a rule set to "refactoring only" reports
    /// nothing visible but still owns the quick action at the caret. Runs the
    /// analyzers synchronously inside the returned task, so call it from a
    /// background thread.
    /// </summary>
    /// <param name="span">Where to look, or null for the whole document.</param>
    public static async Task<IReadOnlyList<Diagnostic>> AnalyzeAsync(
        Document document, TextSpan? span, CancellationToken ct)
    {
        if (document.Project.Language != LanguageNames.VisualBasic || Analyzers.Value.IsDefaultOrEmpty) return [];

        var compilation = await document.Project.GetCompilationAsync(ct).ConfigureAwait(false);
        var tree = await document.GetSyntaxTreeAsync(ct).ConfigureAwait(false);

        if (compilation is null || tree is null) return [];

        // An analyzer that throws must not take the editor's diagnostics down with it.
        var options = new CompilationWithAnalyzersOptions(
            document.Project.AnalyzerOptions,
            onAnalyzerException: static (_, _, _) => { },
            concurrentAnalysis: false,
            logAnalyzerExecutionTime: false);

        var running = compilation.WithAnalyzers(Analyzers.Value, options);
        var model = compilation.GetSemanticModel(tree);

        var syntax = await running.GetAnalyzerSyntaxDiagnosticsAsync(tree, ct).ConfigureAwait(false);
        var semantic = await running.GetAnalyzerSemanticDiagnosticsAsync(model, span, ct).ConfigureAwait(false);

        return [.. syntax.Concat(semantic).Where(d => d.Location.IsInSource)];
    }

    /// <summary>
    /// Whether any style rule would show something for this document, so that a
    /// document with every rule on "refactoring only" costs no analysis at all.
    /// </summary>
    public static async Task<bool> AnyRuleVisibleAsync(Document document, CancellationToken ct)
    {
        var tree = await document.GetSyntaxTreeAsync(ct).ConfigureAwait(false);
        var compilation = await document.Project.GetCompilationAsync(ct).ConfigureAwait(false);

        if (tree is null || compilation is null) return false;

        var options = document.Project.AnalyzerOptions.AnalyzerConfigOptionsProvider.GetOptions(tree);

        foreach (var option in CodeStyleCatalog.Options.Where(option => option.Naming is null))
        {
            if (!options.TryGetValue(option.Key, out var text)) continue;

            if (IsVisible(CodeStyleChoice.Parse(text).Severity)) return true;
        }

        // A naming rule of the team's own, or a bulk setting such as dotnet_analyzer_diagnostic.severity,
        // raises the rules without naming any key of the catalog.
        foreach (var key in options.Keys)
        {
            if (!IsSeverityKey(key) || !options.TryGetValue(key, out var text)) continue;

            if (IsVisible(CodeStyleChoice.ParseSeverity(text))) return true;
        }

        // dotnet_diagnostic.IDExxxx.severity in an .editorconfig raises a rule regardless of its option.
        var provider = compilation.Options.SyntaxTreeOptionsProvider;

        if (provider is null) return false;

        foreach (var id in CodeStyleCatalog.Options.SelectMany(option => option.DiagnosticIds).Distinct())
        {
            if (provider.TryGetDiagnosticValue(tree, id, ct, out var report)
                && report is ReportDiagnostic.Info or ReportDiagnostic.Warn or ReportDiagnostic.Error)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsVisible(CodeStyleSeverity? severity) =>
        severity is CodeStyleSeverity.Suggestion or CodeStyleSeverity.Warning or CodeStyleSeverity.Error;

    /// <summary>The keys that carry a severity of their own: a naming rule's, and the bulk settings.</summary>
    private static bool IsSeverityKey(string key) =>
        key.StartsWith("dotnet_analyzer_diagnostic.", StringComparison.Ordinal)
        || (key.StartsWith("dotnet_naming_rule.", StringComparison.Ordinal)
            && key.EndsWith(".severity", StringComparison.Ordinal));

    private static ImmutableArray<DiagnosticAnalyzer> Discover()
    {
        var wanted = CodeStyleCatalog.Options.SelectMany(option => option.DiagnosticIds).ToHashSet(StringComparer.Ordinal);
        var found = ImmutableArray.CreateBuilder<DiagnosticAnalyzer>();

        foreach (var assembly in FeatureAssemblies())
        {
            foreach (var type in TypesOf(assembly))
            {
                if (type.IsAbstract || !typeof(DiagnosticAnalyzer).IsAssignableFrom(type)) continue;
                if (type.GetConstructor(Type.EmptyTypes) is null) continue;

                var forVisualBasic = type.GetCustomAttributes<DiagnosticAnalyzerAttribute>()
                    .Any(attribute => attribute.Languages.Contains(LanguageNames.VisualBasic));

                if (!forVisualBasic) continue;

                try
                {
                    if (Activator.CreateInstance(type) is not DiagnosticAnalyzer analyzer) continue;

                    if (analyzer.SupportedDiagnostics.Any(descriptor => wanted.Contains(descriptor.Id)))
                        found.Add(analyzer);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // An analyzer that needs services we do not supply is left out, not fatal.
                }
            }
        }

        return found.ToImmutable();
    }

    private static IEnumerable<Assembly> FeatureAssemblies()
    {
        foreach (var name in new[] { "Microsoft.CodeAnalysis.Features", "Microsoft.CodeAnalysis.VisualBasic.Features" })
        {
            Assembly? assembly = null;

            try
            {
                assembly = Assembly.Load(name);
            }
            catch (Exception ex) when (ex is IOException or BadImageFormatException)
            {
                // A missing assembly means fewer rules, not a broken editor.
            }

            if (assembly is not null) yield return assembly;
        }
    }

    private static IEnumerable<Type> TypesOf(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            return ex.Types.OfType<Type>();
        }
    }
}
