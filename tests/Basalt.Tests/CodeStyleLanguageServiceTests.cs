using Basalt.Core.Model;
using Basalt.Core.Settings;
using Basalt.Workspace;

namespace Basalt.Tests;

/// <summary>
/// The user's code style in a real MSBuild-loaded Visual Basic project: the analyzers, the fixes
/// and Sort and Remove Imports follow Settings, and the project's own .editorconfig wins.
/// </summary>
public sealed class CodeStyleLanguageServiceTests : IDisposable
{
    private const string UnqualifiedField =
        "Public Class Probe\n" +
        "    Private _count As Integer\n" +
        "    Public Sub M()\n" +
        "        _count = 1\n" +
        "    End Sub\n" +
        "End Class\n";

    private const string Imports =
        "Imports Microsoft.Win32.SafeHandles\n" +
        "Imports System.Text\n" +
        "Imports System.IO\n" +
        "Public Class Probe\n" +
        "    Private _handle As SafeFileHandle\n" +
        "    Private _builder As StringBuilder\n" +
        "    Private _stream As FileStream\n" +
        "End Class\n";

    private readonly string _root = Directory.CreateTempSubdirectory("basalt-style-service-").FullName;
    private readonly List<RoslynLanguageService> _services = [];

    public void Dispose()
    {
        foreach (var service in _services) service.Dispose();

        Directory.Delete(_root, recursive: true);
    }

    private string CreateProject(string code, string? editorConfig = null)
    {
        File.WriteAllText(Path.Combine(_root, "Probe.vbproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Library</OutputType>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);

        if (editorConfig is not null) File.WriteAllText(Path.Combine(_root, ".editorconfig"), editorConfig);

        var sourcePath = Path.Combine(_root, "Program.vb");
        File.WriteAllText(sourcePath, code);

        return sourcePath;
    }

    private async Task<RoslynLanguageService> OpenAsync(IdeSettings? settings = null)
    {
        var service = new RoslynLanguageService();
        _services.Add(service);

        if (settings is not null) await service.ApplyCodeStyleAsync(settings);

        await service.OpenSolutionAsync(Path.Combine(_root, "Probe.vbproj"));

        return service;
    }

    private static IdeSettings Choosing(string key, string value, CodeStyleSeverity? severity)
    {
        var settings = new IdeSettings();
        settings.CodeStyle.Set(CodeStyleCatalog.Find(key)!, new CodeStyleChoice(value, severity));

        return settings;
    }

    private static IdeSettings ImportsChosen(bool systemFirst, bool separateGroups)
    {
        var settings = Choosing("dotnet_sort_system_directives_first", systemFirst ? "true" : "false", null);
        settings.CodeStyle.Set(
            CodeStyleCatalog.Find("dotnet_separate_import_directive_groups")!,
            new CodeStyleChoice(separateGroups ? "true" : "false", null));

        return settings;
    }

    private static Task<IReadOnlyList<IdeDiagnostic>> ProblemsAsync(RoslynLanguageService service, string path) =>
        service.GetDiagnosticsAsync(path);

    private static async Task<string> TidiedAsync(RoslynLanguageService service, string path)
    {
        var preview = await service.PreviewTidyImportsAsync(path);

        Assert.True(preview.CanApply, "the imports were expected to change");

        return preview.Changes[0].NewText;
    }

    [Fact]
    public async Task PreferringMeAsAWarningReportsAnUnqualifiedFieldAccess()
    {
        var path = CreateProject(UnqualifiedField);
        var settings = Choosing("dotnet_style_qualification_for_field", "true", CodeStyleSeverity.Warning);
        var service = await OpenAsync(settings);

        var problems = await ProblemsAsync(service, path);

        var style = Assert.Single(problems, problem => problem.Id == "IDE0009");
        Assert.Equal(DiagnosticSeverity.Warning, style.Severity);
        Assert.Equal(4, style.Line);
    }

    [Fact]
    public async Task OutOfTheBoxNothingStyleRelatedIsReported()
    {
        var path = CreateProject(UnqualifiedField);
        var service = await OpenAsync(new IdeSettings());

        var problems = await ProblemsAsync(service, path);

        Assert.DoesNotContain(problems, problem => problem.Id.StartsWith("IDE", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ASettingChangedWhileTheSolutionIsOpenAppliesWithoutReloadingIt()
    {
        var path = CreateProject(UnqualifiedField);
        var service = await OpenAsync();

        Assert.DoesNotContain(await ProblemsAsync(service, path), problem => problem.Id == "IDE0009");

        await service.ApplyCodeStyleAsync(
            Choosing("dotnet_style_qualification_for_field", "true", CodeStyleSeverity.Warning));

        Assert.Contains(await ProblemsAsync(service, path), problem => problem.Id == "IDE0009");

        await service.ApplyCodeStyleAsync(new IdeSettings());

        Assert.DoesNotContain(await ProblemsAsync(service, path), problem => problem.Id == "IDE0009");
    }

    [Fact]
    public async Task ApplyingTheCodeStyleDoesNotRunOnTheThreadThatAsked()
    {
        CreateProject(UnqualifiedField);
        var service = await OpenAsync();

        var announcedOn = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.CodeStyleChanged += (_, _) => announcedOn.TrySetResult(Environment.CurrentManagedThreadId);

        // A thread of its own stands for the interface thread: the pool never hands it to the work.
        var askedFrom = 0;
        Task pending = Task.CompletedTask;

        await Task.Factory.StartNew(
            () =>
            {
                askedFrom = Environment.CurrentManagedThreadId;
                pending = service.ApplyCodeStyleAsync(
                    Choosing("dotnet_style_qualification_for_field", "true", CodeStyleSeverity.Warning));
            },
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        await pending;

        Assert.NotEqual(askedFrom, await announcedOn.Task);
    }

    [Fact]
    public async Task StylesPushedBackToBackEndWithTheLastOneWhateverThreadReachesTheGateFirst()
    {
        var path = CreateProject(UnqualifiedField);
        var service = await OpenAsync();

        var raised = Choosing("dotnet_style_qualification_for_field", "true", CodeStyleSeverity.Warning);
        var lowered = new IdeSettings();

        // Each push runs on its own pool thread, so the gate alone lets the older one win some of the time.
        for (var round = 0; round < 40; round++)
        {
            var first = service.ApplyCodeStyleAsync(raised);
            var second = service.ApplyCodeStyleAsync(lowered);
            await Task.WhenAll(first, second);

            Assert.DoesNotContain(await ProblemsAsync(service, path), problem => problem.Id == "IDE0009");

            var third = service.ApplyCodeStyleAsync(raised);
            var fourth = service.ApplyCodeStyleAsync(lowered);
            var fifth = service.ApplyCodeStyleAsync(raised);
            await Task.WhenAll(third, fourth, fifth);

            Assert.Contains(await ProblemsAsync(service, path), problem => problem.Id == "IDE0009");
        }
    }

    [Fact]
    public async Task ASettingsPushThatLeavesTheCodeStyleAloneDoesNotAnnounceAChange()
    {
        CreateProject(UnqualifiedField);
        var service = await OpenAsync();

        var announced = 0;
        service.CodeStyleChanged += (_, _) => Interlocked.Increment(ref announced);

        var settings = Choosing("dotnet_style_qualification_for_field", "true", CodeStyleSeverity.Warning);

        await service.ApplyCodeStyleAsync(settings);
        Assert.Equal(1, announced);

        // A font size step sends the same settings again.
        settings.Editor.FontSize += 1;
        await service.ApplyCodeStyleAsync(settings);
        Assert.Equal(1, announced);
    }

    [Fact]
    public async Task AProjectEditorConfigBeatsTheSettingsForTheSameOption()
    {
        var path = CreateProject(
            UnqualifiedField,
            editorConfig: "root = true\n[*.vb]\ndotnet_style_qualification_for_field = false:warning\n");

        var settings = Choosing("dotnet_style_qualification_for_field", "true", CodeStyleSeverity.Warning);
        var service = await OpenAsync(settings);

        var problems = await ProblemsAsync(service, path);

        Assert.DoesNotContain(problems, problem => problem.Id == "IDE0009");
    }

    [Fact]
    public async Task AProjectEditorConfigOnlyOverridesTheOptionsItNames()
    {
        // The file speaks about fields; the user's Me. for properties must still hold.
        const string code =
            "Public Class Probe\n" +
            "    Public Property Size As Integer\n" +
            "    Public Sub M()\n" +
            "        Size = 1\n" +
            "    End Sub\n" +
            "End Class\n";

        var path = CreateProject(code, editorConfig: "[*.vb]\ndotnet_style_qualification_for_field = false:warning\n");
        var settings = Choosing("dotnet_style_qualification_for_property", "true", CodeStyleSeverity.Warning);
        var service = await OpenAsync(settings);

        var problems = await ProblemsAsync(service, path);

        Assert.Contains(problems, problem => problem.Id == "IDE0009");
    }

    [Fact]
    public async Task ThePredefinedTypePreferenceDecidesWhatTheQuickActionWrites()
    {
        const string code =
            "Imports System\n" +
            "Public Class Probe\n" +
            "    Public Sub M()\n" +
            "        Dim value As Int32 = 1\n" +
            "    End Sub\n" +
            "End Class\n";

        var path = CreateProject(code);
        var service = await OpenAsync(
            Choosing("dotnet_style_predefined_type_for_locals_parameters_members", "true", CodeStyleSeverity.Suggestion));

        var caret = code.IndexOf("Int32", StringComparison.Ordinal) + 2;
        var actions = await service.GetQuickActionsAsync(path, caret);
        var previews = await Task.WhenAll(actions.Select(action => service.PreviewQuickActionAsync(path, action)));

        Assert.Contains(previews, preview => preview.CanApply
            && preview.Changes.Any(change => change.NewText.Contains("Dim value As Integer", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task PreferringTheFrameworkTypeOffersTheOppositeFix()
    {
        const string code =
            "Public Class Probe\n" +
            "    Public Sub M()\n" +
            "        Dim value As Integer = 1\n" +
            "    End Sub\n" +
            "End Class\n";

        var path = CreateProject(code);
        var service = await OpenAsync(
            Choosing("dotnet_style_predefined_type_for_locals_parameters_members", "false", CodeStyleSeverity.Suggestion));

        var caret = code.IndexOf("Integer", StringComparison.Ordinal) + 2;
        var actions = await service.GetQuickActionsAsync(path, caret);
        var previews = await Task.WhenAll(actions.Select(action => service.PreviewQuickActionAsync(path, action)));

        Assert.Contains(previews, preview => preview.CanApply
            && preview.Changes.Any(change => change.NewText.Contains("Dim value As Int32", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task AnUnusedValueRuleOffersItsFixOnceTheUserRaisedIt()
    {
        const string code =
            "Public Class Probe\n" +
            "    Public Sub M()\n" +
            "        Dim value As Integer = 1\n" +
            "    End Sub\n" +
            "End Class\n";

        var path = CreateProject(code);
        var caret = code.IndexOf("Dim value", StringComparison.Ordinal) + 4;

        var quiet = await OpenAsync();
        Assert.Empty(await quiet.GetQuickActionsAsync(path, caret));

        var raised = await OpenAsync(Choosing(
            "visual_basic_style_unused_value_assignment_preference", "unused_local_variable", CodeStyleSeverity.Suggestion));
        var actions = await raised.GetQuickActionsAsync(path, caret);

        Assert.Contains(actions, action => action.Title.Contains("redundant assignment", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SystemFirstPutsSystemAheadOfTheRest()
    {
        var path = CreateProject(Imports);
        var service = await OpenAsync(ImportsChosen(systemFirst: true, separateGroups: false));

        var tidy = await TidiedAsync(service, path);

        Assert.StartsWith("Imports System.IO\nImports System.Text\nImports Microsoft.Win32.SafeHandles", tidy);
    }

    [Fact]
    public async Task WithoutSystemFirstTheImportsAreSimplyAlphabetical()
    {
        var path = CreateProject(Imports);
        var service = await OpenAsync(ImportsChosen(systemFirst: false, separateGroups: false));

        var tidy = await TidiedAsync(service, path);

        Assert.StartsWith("Imports Microsoft.Win32.SafeHandles\nImports System.IO\nImports System.Text", tidy);
    }

    [Fact]
    public async Task SeparatingGroupsLeavesABlankLineBetweenSystemAndTheRest()
    {
        var path = CreateProject(Imports);
        var service = await OpenAsync(ImportsChosen(systemFirst: true, separateGroups: true));

        var tidy = await TidiedAsync(service, path);

        Assert.StartsWith("Imports System.IO\nImports System.Text\n\nImports Microsoft.Win32.SafeHandles", tidy);
    }

    [Fact]
    public async Task TheEditorConfigDecidesTheImportOrderOverTheSettings()
    {
        var path = CreateProject(Imports, editorConfig: "[*.vb]\ndotnet_sort_system_directives_first = false\n");
        var service = await OpenAsync(ImportsChosen(systemFirst: true, separateGroups: false));

        var tidy = await TidiedAsync(service, path);

        Assert.StartsWith("Imports Microsoft.Win32.SafeHandles\nImports System.IO", tidy);
    }

    [Fact]
    public async Task ImportsAreGroupedByTheirFirstIdentifierLikeVisualStudioDoes()
    {
        File.WriteAllText(Path.Combine(_root, "Repository.vb"), "Namespace Global.MyApp.Data\n    Public Class Repository\n    End Class\nEnd Namespace\n");

        const string code =
            "Imports Microsoft.Win32.SafeHandles\n" +
            "Imports MyApp.Data\n" +
            "Imports System.Text\n" +
            "Imports System.IO\n" +
            "Public Class Probe\n" +
            "    Private _handle As SafeFileHandle\n" +
            "    Private _repository As Repository\n" +
            "    Private _builder As StringBuilder\n" +
            "    Private _stream As FileStream\n" +
            "End Class\n";

        var path = CreateProject(code);
        var service = await OpenAsync(ImportsChosen(systemFirst: true, separateGroups: true));

        var tidy = await TidiedAsync(service, path);

        Assert.StartsWith(
            "Imports System.IO\nImports System.Text\n\nImports Microsoft.Win32.SafeHandles\n\nImports MyApp.Data\nPublic Class Probe",
            tidy);
    }

    [Fact]
    public async Task TidyingKeepsTheLineEndingsOfAFileThatUsesCarriageReturns()
    {
        var path = CreateProject(Imports.Replace("\n", "\r\n"));
        var service = await OpenAsync(ImportsChosen(systemFirst: true, separateGroups: true));

        var tidy = await TidiedAsync(service, path);

        Assert.DoesNotContain("\n", tidy.Replace("\r\n", ""));
        Assert.Contains("Imports System.Text\r\n\r\nImports Microsoft", tidy);
    }

    private static async Task<bool> BecomesTrueAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);

        while (DateTime.UtcNow < deadline)
        {
            if (await condition()) return true;

            await Task.Delay(100);
        }

        return await condition();
    }

    [Fact]
    public async Task AnEditorConfigEditedOnDiskChangesTheDiagnosticsWithoutReopeningTheSolution()
    {
        var path = CreateProject(UnqualifiedField);
        var service = await OpenAsync();
        var announced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.CodeStyleChanged += (_, _) => announced.TrySetResult();

        Assert.DoesNotContain(await ProblemsAsync(service, path), problem => problem.Id == "IDE0009");

        // Created while the solution is open: the load never saw a file.
        var editorConfig = Path.Combine(_root, ".editorconfig");
        File.WriteAllText(editorConfig, "root = true\n[*.vb]\ndotnet_style_qualification_for_field = true:warning\n");

        Assert.True(
            await BecomesTrueAsync(async () => (await ProblemsAsync(service, path)).Any(problem => problem.Id == "IDE0009")),
            "a new .editorconfig did not reach the analyzers.");
        await announced.Task.WaitAsync(TimeSpan.FromSeconds(20));

        // Edited: the copy of the earlier text must be replaced, not kept.
        File.WriteAllText(editorConfig, "root = true\n[*.vb]\ndotnet_style_qualification_for_field = false:warning\n");

        Assert.True(
            await BecomesTrueAsync(async () => (await ProblemsAsync(service, path)).All(problem => problem.Id != "IDE0009")),
            "an edited .editorconfig did not reach the analyzers.");

        // Raised again, then deleted: the rule goes with the file.
        File.WriteAllText(editorConfig, "root = true\n[*.vb]\ndotnet_style_qualification_for_field = true:warning\n");
        Assert.True(await BecomesTrueAsync(async () => (await ProblemsAsync(service, path)).Any(problem => problem.Id == "IDE0009")));

        File.Delete(editorConfig);

        Assert.True(
            await BecomesTrueAsync(async () => (await ProblemsAsync(service, path)).All(problem => problem.Id != "IDE0009")),
            "a deleted .editorconfig still applied.");
    }

    [Fact]
    public async Task SortImportsFollowsAnEditorConfigEditedOnDisk()
    {
        var path = CreateProject(Imports, editorConfig: "root = true\n[*.vb]\ndotnet_sort_system_directives_first = true\n");
        var service = await OpenAsync();

        Assert.StartsWith("Imports System.IO", await TidiedAsync(service, path));

        File.WriteAllText(Path.Combine(_root, ".editorconfig"), "root = true\n[*.vb]\ndotnet_sort_system_directives_first = false\n");

        Assert.True(
            await BecomesTrueAsync(async () =>
            {
                var preview = await service.PreviewTidyImportsAsync(path);

                return preview.CanApply && preview.Changes[0].NewText.StartsWith("Imports Microsoft", StringComparison.Ordinal);
            }),
            "Sort Imports kept the .editorconfig of the load.");
    }
}
