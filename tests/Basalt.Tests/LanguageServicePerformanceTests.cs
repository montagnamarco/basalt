using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Basalt.Workspace;

namespace Basalt.Tests;

/// <summary>Opt-in measurements on a versioned synthetic VB solution corpus, without an invented latency budget.</summary>
public sealed class LanguageServicePerformanceTests(ITestOutputHelper output)
{
    private const int CorpusVersion = 1;
    private const int WarmSampleCount = 10;

    [Fact]
    public async Task RecordsOpeningCompletionAndDiagnosticsForFixedSolutionSizes()
    {
        var reportPath = Environment.GetEnvironmentVariable("BASALT_LANGUAGE_SERVICE_BENCHMARK_REPORT");
        Assert.SkipWhen(string.IsNullOrWhiteSpace(reportPath),
            "Set BASALT_LANGUAGE_SERVICE_BENCHMARK_REPORT to an output JSON path to measure the fixed corpus.");

        var restore = Environment.GetEnvironmentVariable("BASALT_LANGUAGE_SERVICE_BENCHMARK_RESTORE") == "1";

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var results = new List<Measurement>();
        foreach (var size in new[] { new CorpusSize("small", 1, 10), new("medium", 5, 50), new("large", 20, 100) })
        {
            var measurement = await MeasureAsync(size, restore, timeout.Token);
            results.Add(measurement);
            output.WriteLine(JsonSerializer.Serialize(measurement));
        }

        var report = new
        {
            CorpusVersion,
            TimestampUtc = DateTimeOffset.UtcNow,
            OperatingSystem = RuntimeInformation.OSDescription,
            Architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            Runtime = RuntimeInformation.FrameworkDescription,
            LogicalProcessorCount = Environment.ProcessorCount,
            Revision = Environment.GetEnvironmentVariable("BASALT_BENCHMARK_REVISION") ?? "unspecified",
            Machine = Environment.GetEnvironmentVariable("BASALT_BENCHMARK_MACHINE") ?? "unspecified",
            Sdk = Environment.GetEnvironmentVariable("BASALT_BENCHMARK_SDK") ?? "unspecified",
            WarmSampleCount,
            RestoredBeforeMeasurement = restore,
            Results = results
        };
        await File.WriteAllTextAsync(reportPath!, JsonSerializer.Serialize(report,
            new JsonSerializerOptions { WriteIndented = true }), timeout.Token);
    }

    private static async Task<Measurement> MeasureAsync(CorpusSize size, bool restore, CancellationToken cancellationToken)
    {
        var root = Directory.CreateTempSubdirectory("basalt-language-benchmark-").FullName;
        try
        {
            var corpus = await WriteCorpusAsync(root, size, cancellationToken);
            if (restore)
            {
                var build = new MsBuildBuildService();
                var result = await build.RestoreAsync(corpus.SolutionPath, cancellationToken);
                Assert.True(result.Succeeded, string.Join(Environment.NewLine, result.Diagnostics));
            }

            using var service = new RoslynLanguageService();
            var clock = Stopwatch.StartNew();
            await service.OpenSolutionAsync(corpus.SolutionPath, cancellationToken);
            var openMilliseconds = clock.Elapsed.TotalMilliseconds;

            Assert.NotNull(service.CurrentSolution);
            Assert.Equal(size.ProjectCount, service.CurrentSolution.ProjectIds.Count);
            if (restore)
                Assert.All(service.CurrentSolution.Projects, project => Assert.NotEmpty(project.MetadataReferences));
            Assert.Equal(size.ProjectCount * size.DocumentsPerProject,
                service.CurrentSolution.Projects.Sum(project => project.Documents.Count(document =>
                    Path.GetFileName(document.FilePath)?.StartsWith("Item", StringComparison.Ordinal) == true)));
            Assert.Contains(service.CurrentSolution.Projects.SelectMany(project => project.Documents),
                document => document.FilePath == corpus.SourcePath);

            clock.Restart();
            var first = await service.GetCompletionsAsync(
                corpus.SourcePath, corpus.Caret, corpus.EditingSource, cancellationToken);
            var firstCompletionMilliseconds = clock.Elapsed.TotalMilliseconds;
            Assert.Contains(first, item => item.DisplayText == "Value");

            var warmMilliseconds = await MeasureWarmCompletionAsync(service, corpus, cancellationToken);
            clock.Restart();
            var diagnostics = await service.GetDiagnosticsAsync(corpus.SourcePath, corpus.SavedSource, cancellationToken);
            var diagnosticsMilliseconds = clock.Elapsed.TotalMilliseconds;
            Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Severity == Basalt.Core.Model.DiagnosticSeverity.Error);

            var classificationMilliseconds = await MeasureClassificationAsync(service, corpus, cancellationToken);

            return new Measurement(size.Name, size.ProjectCount, size.DocumentsPerProject,
                openMilliseconds, firstCompletionMilliseconds, warmMilliseconds,
                diagnosticsMilliseconds, classificationMilliseconds, service.LoadWarnings.ToArray());
        }
        finally
        {
            ScratchFolder.Delete(root);
        }
    }

    private static async Task<double[]> MeasureWarmCompletionAsync(
        RoslynLanguageService service, Corpus corpus, CancellationToken cancellationToken)
    {
        var samples = new double[WarmSampleCount];
        for (var sample = 0; sample < samples.Length; sample++)
        {
            var clock = Stopwatch.StartNew();
            var items = await service.GetCompletionsAsync(
                corpus.SourcePath, corpus.Caret, corpus.EditingSource, cancellationToken);
            samples[sample] = clock.Elapsed.TotalMilliseconds;
            Assert.Contains(items, item => item.DisplayText == "Value");
        }

        return samples;
    }

    private static async Task<double[]> MeasureClassificationAsync(RoslynLanguageService service,
        Corpus corpus, CancellationToken cancellationToken)
    {
        const string referencedType = "Item0001";
        var typeStart = corpus.SavedSource.IndexOf(referencedType, StringComparison.Ordinal);
        // The first sample measures the first classification request after completion and diagnostics.
        var samples = new double[WarmSampleCount + 1];
        for (var sample = 0; sample < samples.Length; sample++)
        {
            var clock = Stopwatch.StartNew();
            var names = await service.GetNameClassificationsAsync(
                corpus.SourcePath, corpus.SavedSource, cancellationToken);
            samples[sample] = clock.Elapsed.TotalMilliseconds;

            Assert.Contains(names, name => name.Start == typeStart && name.Length == referencedType.Length
                && name.Kind == Microsoft.CodeAnalysis.Classification.ClassificationTypeNames.ClassName);
        }

        return samples;
    }

    private static async Task<Corpus> WriteCorpusAsync(string root, CorpusSize size, CancellationToken cancellationToken)
    {
        var projectEntries = new List<string>();
        for (var projectIndex = 0; projectIndex < size.ProjectCount; projectIndex++)
        {
            var name = $"Project{projectIndex:D2}";
            var folder = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
            var project = """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <RootNamespace></RootNamespace>
                    <OptionStrict>On</OptionStrict>
                  </PropertyGroup>
                </Project>
                """;
            await File.WriteAllTextAsync(Path.Combine(folder, name + ".vbproj"), project, cancellationToken);
            projectEntries.Add($"<Project Path=\"{name}/{name}.vbproj\" />");
            await WriteDocumentsAsync(folder, size.DocumentsPerProject, cancellationToken);
        }

        var solution = Path.Combine(root, "Corpus.slnx");
        await File.WriteAllTextAsync(solution,
            "<Solution>" + string.Join("", projectEntries) + "</Solution>", cancellationToken);
        var sourcePath = Path.Combine(root, "Project00", "Item0000.vb");
        var saved = await File.ReadAllTextAsync(sourcePath, cancellationToken);
        var editing = saved.Replace("Return item.Value", "Return item.", StringComparison.Ordinal);
        var caret = editing.IndexOf("Return item.", StringComparison.Ordinal) + "Return item.".Length;
        return new Corpus(solution, sourcePath, saved, editing, caret);
    }

    private static async Task WriteDocumentsAsync(string folder, int count, CancellationToken cancellationToken)
    {
        for (var documentIndex = 0; documentIndex < count; documentIndex++)
        {
            // Completion in Item0000 also resolves a declaration from another
            // authored file; workspace document identity is checked separately.
            var source = $$"""
                Public Class Item{{documentIndex:D4}}
                    Public Property Value As Integer
                    Public Function ReadValue(item As Item0001) As Integer
                        Return item.Value
                    End Function
                End Class
                """;
            await File.WriteAllTextAsync(Path.Combine(folder, $"Item{documentIndex:D4}.vb"), source, cancellationToken);
        }
    }

    private sealed record CorpusSize(string Name, int ProjectCount, int DocumentsPerProject);
    private sealed record Corpus(string SolutionPath, string SourcePath, string SavedSource, string EditingSource, int Caret);
    private sealed record Measurement(
        string Name, int Projects, int DocumentsPerProject, double OpenMilliseconds,
        double FirstCompletionMilliseconds, double[] WarmCompletionMilliseconds,
        double DiagnosticsMilliseconds, double[] ClassificationMilliseconds, string[] LoadWarnings);
}
