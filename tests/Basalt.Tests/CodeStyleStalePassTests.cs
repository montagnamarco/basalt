using Avalonia.Headless.XUnit;
using Basalt.Core.Settings;
using Basalt.Shell.ViewModels;

namespace Basalt.Tests;

/// <summary>
/// A code style changed twice in a row leaves the problems of the last one, however long the first
/// check of the open files takes.
/// </summary>
/// <remarks>
/// Every change of the style starts a check of the open files; arrowing a severity combo in Settings
/// started several. The older one, slow because it was the first to build the compilation, could finish
/// last and report the rules that were already gone. Defect reintroduced once: the check reported
/// whatever it had computed as long as the text was the same, with no regard for a newer style. The
/// held-check test failed with the old rule still listed.
/// </remarks>
[Collection(SettingsFileCollection.Name)]
public sealed class CodeStyleStalePassTests : IDisposable
{
    private const string Field = "dotnet_style_qualification_for_field";

    private readonly string _root = Directory.CreateTempSubdirectory("basalt-style-stale-").FullName;

    private readonly string _settingsFile = Path.Combine(
        Path.GetTempPath(), "basalt-style-stale-" + Guid.NewGuid().ToString("N") + ".json");

    private readonly string? _previousSettings = Environment.GetEnvironmentVariable("BASALT_SETTINGS");

    public CodeStyleStalePassTests() => Environment.SetEnvironmentVariable("BASALT_SETTINGS", _settingsFile);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("BASALT_SETTINGS", _previousSettings);

        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
        try { File.Delete(_settingsFile); } catch (IOException) { }
    }

    private static IdeSettings WithSeverity(CodeStyleSeverity severity)
    {
        var settings = new IdeSettings();
        settings.CodeStyle.Set(CodeStyleCatalog.Find(Field)!, new CodeStyleChoice("true", severity));

        return settings;
    }

    private static async Task<bool> WaitUntilAsync(TestWindow host, Func<bool> condition, int passes = 600)
    {
        for (var pass = 0; pass < passes; pass++)
        {
            if (condition()) return true;

            await host.SettleAsync(1);
        }

        return condition();
    }

    private static bool Has(MainWindowViewModel viewModel, string id) => viewModel.Diagnostics.Any(d => d.Id == id);

    private async Task<(TestWindow Host, MainWindowViewModel ViewModel)> OpenFileAsync()
    {
        var project = Path.Combine(_root, "Style.vbproj");
        File.WriteAllText(project, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Library</OutputType>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);

        var program = Path.Combine(_root, "Probe.vb");
        File.WriteAllText(program,
            "Public Class Probe\n    Private _count As Integer\n    Public Sub M()\n        _count = 1\n        Dim x As Integer = y\n    End Sub\nEnd Class\n");

        var host = new TestWindow(project);
        await host.SettleAsync(10);

        var viewModel = (MainWindowViewModel)host.Window.DataContext!;
        Assert.True(await WaitUntilAsync(host, () => viewModel.StartupProject is not null && !viewModel.IsBusy), "the project never loaded.");

        await viewModel.OpenFileAsync(program);
        Assert.True(await WaitUntilAsync(host, () => Has(viewModel, "BC30451")), "the file was never checked.");

        return (host, viewModel);
    }

    [AvaloniaFact]
    public async Task AFirstCheckThatFinishesAfterTheSecondDoesNotBringBackTheOldRules()
    {
        var (host, viewModel) = await OpenFileAsync();
        using var _ = host;

        var computed = 0;
        var firstHeld = new TaskCompletionSource();
        var releaseFirst = new TaskCompletionSource();
        var firstReleased = false;

        viewModel.DiagnosticsComputedForTests = async _ =>
        {
            if (Interlocked.Increment(ref computed) != 1) return;

            firstHeld.SetResult();
            await releaseFirst.Task;
            firstReleased = true;
        };

        viewModel.ApplyCodeStyle(WithSeverity(CodeStyleSeverity.Warning));
        await firstHeld.Task.WaitAsync(TimeSpan.FromSeconds(60));

        viewModel.ApplyCodeStyle(new IdeSettings());

        Assert.True(await WaitUntilAsync(host, () => Volatile.Read(ref computed) >= 2), "the second check never ran.");
        Assert.True(await WaitUntilAsync(host, () => !Has(viewModel, "IDE0009")), "the second check never reported.");

        releaseFirst.SetResult();
        Assert.True(await WaitUntilAsync(host, () => firstReleased), "the first check never finished.");
        await host.SettleAsync(20);

        Assert.False(Has(viewModel, "IDE0009"), "the first check, slower, brought back the rule that was switched off.");
        Assert.True(Has(viewModel, "BC30451"), "the compiler's own error was lost.");
    }

    [AvaloniaFact]
    public async Task ARunOfQuickChangesEndsWithTheProblemsOfTheLastOne()
    {
        var (host, viewModel) = await OpenFileAsync();
        using var _ = host;

        viewModel.ApplyCodeStyle(WithSeverity(CodeStyleSeverity.Suggestion));
        viewModel.ApplyCodeStyle(WithSeverity(CodeStyleSeverity.Warning));
        viewModel.ApplyCodeStyle(WithSeverity(CodeStyleSeverity.Silent));
        viewModel.ApplyCodeStyle(WithSeverity(CodeStyleSeverity.Warning));

        Assert.True(await WaitUntilAsync(host, () => Has(viewModel, "IDE0009")), "the last rule never showed.");

        await host.SettleAsync(100);

        Assert.True(Has(viewModel, "IDE0009"), "an older check removed the last rule.");

        viewModel.ApplyCodeStyle(WithSeverity(CodeStyleSeverity.Warning));
        viewModel.ApplyCodeStyle(new IdeSettings());

        Assert.True(await WaitUntilAsync(host, () => !Has(viewModel, "IDE0009")), "the rule is still listed after it was switched off.");

        await host.SettleAsync(100);

        Assert.False(Has(viewModel, "IDE0009"), "an older check brought the rule back.");
    }
}
