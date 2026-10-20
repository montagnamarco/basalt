using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.VisualBasic;

namespace Basalt.Workspace.HotReload;

/// <summary>
/// Whether what a project is compiled with changed: its options, its references, and the projects it references.
/// A session applies the code of the startup project only; a new method in a library the project calls would
/// compile, and fail at run time in a program that never loaded it.
/// </summary>
internal static class HotReloadCompilationInputs
{
    /// <summary>Whether the options or references of the two compilations of one project differ.</summary>
    public static bool Differ(Compilation oldCompilation, Compilation newCompilation, CancellationToken ct) =>
        Differ(oldCompilation, newCompilation, isStartupProject: true, new HashSet<Compilation>(ReferenceEqualityComparer.Instance), ct);

    private static bool Differ(
        Compilation oldCompilation,
        Compilation newCompilation,
        bool isStartupProject,
        HashSet<Compilation> visited,
        CancellationToken ct)
    {
        if (ReferenceEquals(oldCompilation, newCompilation)) return false;

        // A project reached by two paths is compared once.
        if (!visited.Add(newCompilation)) return false;

        ct.ThrowIfCancellationRequested();

        if (OptionsDiffer(oldCompilation, newCompilation)) return true;

        // The startup project's own files are compared by the analyzer, which can apply a body edit in them.
        if (!isStartupProject && SourcesDiffer(oldCompilation, newCompilation, ct)) return true;

        return ReferencesDiffer(oldCompilation, newCompilation, visited, ct);
    }

    private static bool OptionsDiffer(Compilation oldCompilation, Compilation newCompilation)
    {
        if (oldCompilation.Options is not VisualBasicCompilationOptions oldOptions
            || newCompilation.Options is not VisualBasicCompilationOptions newOptions)
        {
            return false;
        }

        if (oldOptions.OptionStrict != newOptions.OptionStrict) return true;
        if (oldOptions.OptionInfer != newOptions.OptionInfer) return true;
        if (oldOptions.OptionExplicit != newOptions.OptionExplicit) return true;
        if (oldOptions.OptionCompareText != newOptions.OptionCompareText) return true;
        if (oldOptions.CheckOverflow != newOptions.CheckOverflow) return true;
        if (oldOptions.OptimizationLevel != newOptions.OptimizationLevel) return true;
        if (!string.Equals(oldOptions.RootNamespace, newOptions.RootNamespace, StringComparison.Ordinal)) return true;

        if (!SameTexts(GlobalImportsOf(oldOptions), GlobalImportsOf(newOptions))) return true;

        var oldParseOptions = ParseOptionsOf(oldOptions);
        var newParseOptions = ParseOptionsOf(newOptions);

        if (oldParseOptions.LanguageVersion != newParseOptions.LanguageVersion) return true;

        return !SameTexts(SymbolsOf(oldParseOptions), SymbolsOf(newParseOptions));
    }

    /// <summary>The parse options of a compilation's options, which are null until something sets them.</summary>
    internal static VisualBasicParseOptions ParseOptionsOf(VisualBasicCompilationOptions options) =>
        options.ParseOptions ?? VisualBasicParseOptions.Default;

    private static IEnumerable<string> GlobalImportsOf(VisualBasicCompilationOptions options) =>
        options.GlobalImports.Select(import => import.Clause.ToString());

    private static IEnumerable<string> SymbolsOf(VisualBasicParseOptions options) =>
        options.PreprocessorSymbols.Select(symbol => symbol.Key.ToUpperInvariant() + "=" + symbol.Value);

    private static bool SameTexts(IEnumerable<string> first, IEnumerable<string> second) =>
        first.Order(StringComparer.Ordinal).SequenceEqual(second.Order(StringComparer.Ordinal), StringComparer.Ordinal);

    private static bool SourcesDiffer(Compilation oldCompilation, Compilation newCompilation, CancellationToken ct)
    {
        var oldTrees = oldCompilation.SyntaxTrees.ToList();
        var newTrees = newCompilation.SyntaxTrees.ToList();

        if (oldTrees.Count != newTrees.Count) return true;

        for (var index = 0; index < oldTrees.Count; index++)
        {
            if (!string.Equals(oldTrees[index].FilePath, newTrees[index].FilePath, StringComparison.Ordinal)) return true;

            if (!oldTrees[index].GetText(ct).ContentEquals(newTrees[index].GetText(ct))) return true;
        }

        return false;
    }

    private static bool ReferencesDiffer(
        Compilation oldCompilation,
        Compilation newCompilation,
        HashSet<Compilation> visited,
        CancellationToken ct)
    {
        var oldReferences = oldCompilation.References.ToList();
        var newReferences = newCompilation.References.ToList();

        var oldFiles = oldReferences.Where(reference => reference is not CompilationReference).Select(FileKey);
        var newFiles = newReferences.Where(reference => reference is not CompilationReference).Select(FileKey);

        if (!SameTexts(oldFiles, newFiles)) return true;

        var oldProjects = oldReferences.OfType<CompilationReference>().ToList();
        var newProjects = newReferences.OfType<CompilationReference>().ToList();

        if (!SameTexts(oldProjects.Select(ProjectKey), newProjects.Select(ProjectKey))) return true;

        foreach (var newProject in newProjects)
        {
            var oldProject = oldProjects.First(candidate => ProjectKey(candidate) == ProjectKey(newProject));

            if (Differ(oldProject.Compilation, newProject.Compilation, isStartupProject: false, visited, ct)) return true;
        }

        return false;
    }

    private static string FileKey(MetadataReference reference) =>
        (reference as PortableExecutableReference)?.FilePath ?? reference.Display ?? "";

    private static string ProjectKey(CompilationReference reference) =>
        reference.Compilation.AssemblyName ?? reference.Display ?? "";
}
