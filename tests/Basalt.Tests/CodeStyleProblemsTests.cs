using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Basalt.Core.Localization;
using Basalt.Core.Settings;
using Basalt.Shell;
using Basalt.Shell.ViewModels;

namespace Basalt.Tests;

/// <summary>
/// The rules of the code style reach the problems of the files that are already open: when the
/// window starts, when the severity is changed in Settings and when an .editorconfig is edited on
/// disk, each without the user touching the text.
/// </summary>
/// <remarks>
/// Defects reintroduced once, each on its own: (1) the language service never announced a changed
/// style to the window, so the open file kept its old problems until it was edited: the Settings and
/// the view-model tests failed; (2) the startup call that hands the settings file's code style to the
/// language service was removed: the startup test failed; (3) the call in the window's ApplySettings
/// was removed: the Settings window test failed; (4) the .editorconfig watcher was not started: the
/// disk test failed.
/// </remarks>
[Collection(SettingsFileCollection.Name)]
public sealed class CodeStyleProblemsTests : IDisposable
{
    private const string Field = "dotnet_style_qualification_for_field";

    private readonly string _root = Directory.CreateTempSubdirectory("basalt-style-problems-").FullName;

    private readonly string _settingsFile = Path.Combine(
        Path.GetTempPath(), "basalt-style-problems-" + Guid.NewGuid().ToString("N") + ".json");

    private readonly string? _previousSettings = Environment.GetEnvironmentVariable("BASALT_SETTINGS");

    public CodeStyleProblemsTests() => Environment.SetEnvironmentVariable("BASALT_SETTINGS", _settingsFile);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("BASALT_SETTINGS", _previousSettings);

        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
        try { File.Delete(_settingsFile); } catch (IOException) { }
    }

    private static IdeSettings Warning()
    {
        var settings = new IdeSettings();
        settings.CodeStyle.Set(CodeStyleCatalog.Find(Field)!, new CodeStyleChoice("true", CodeStyleSeverity.Warning));

        return settings;
    }

    private static async Task<bool> WaitUntilAsync(TestWindow host, Func<bool> condition, int passes = 400)
    {
        for (var pass = 0; pass < passes; pass++)
        {
            if (condition()) return true;

            await host.SettleAsync(1);
        }

        return condition();
    }

    /// <summary>
    /// A project whose file has one compiler error, so that "the file has been checked" is something to
    /// wait for, and one unqualified field access that only a style rule reports.
    /// </summary>
    private async Task<(TestWindow Host, MainWindowViewModel ViewModel, string Program)> OpenFileAsync()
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

        return (host, viewModel, program);
    }

    private static bool Has(MainWindowViewModel viewModel, string id) => viewModel.Diagnostics.Any(d => d.Id == id);

    [AvaloniaFact]
    public async Task TheCodeStyleOfTheSettingsFileReachesAFileOpenedAtStartup()
    {
        new SettingsStore(_settingsFile).Save(Warning());

        var (host, viewModel, _) = await OpenFileAsync();
        using var _ = host;

        Assert.True(await WaitUntilAsync(host, () => Has(viewModel, "IDE0009")),
            "the style rule of the settings file never reached the problems.");
    }

    [AvaloniaFact]
    public async Task ASeverityChangedWhileAFileIsOpenUpdatesItsProblemsWithoutEditing()
    {
        var (host, viewModel, _) = await OpenFileAsync();
        using var _ = host;

        Assert.False(Has(viewModel, "IDE0009"));

        viewModel.ApplyCodeStyle(Warning());

        Assert.True(await WaitUntilAsync(host, () => Has(viewModel, "IDE0009")), "the raised rule never showed.");
        Assert.True(Has(viewModel, "BC30451"), "the compiler's own error was lost.");

        viewModel.ApplyCodeStyle(new IdeSettings());

        Assert.True(await WaitUntilAsync(host, () => !Has(viewModel, "IDE0009")), "the lowered rule is still listed.");
        Assert.True(Has(viewModel, "BC30451"));
    }

    [AvaloniaFact]
    public async Task ASeverityChosenInTheSettingsWindowUpdatesTheProblemsOfAnOpenFile()
    {
        var (host, viewModel, _) = await OpenFileAsync();
        using var _ = host;

        var menu = host.Window.MenuEntriesForTests();
        var tools = menu.First(entry => entry.Header == Localizer.Get(StringKeys.MenuTools));
        var settingsEntry = tools.Children!.First(entry => entry.Header == Localizer.Get(StringKeys.MenuToolsSettings));

        if (settingsEntry.Action is { } action) action();
        else settingsEntry.Command!.Execute(null);

        SettingsWindow? settings = null;

        Assert.True(await WaitUntilAsync(host, () => (settings = host.Window.OwnedWindows.OfType<SettingsWindow>().FirstOrDefault()) is not null));

        try
        {
            settings!.SelectCategoryForTests(settings.Categories.ToList().IndexOf(Localizer.Get(StringKeys.SettingsCodeStyle)));

            var boxes = ((Control)settings.CurrentPage!).GetLogicalDescendants().OfType<ComboBox>().ToList();

            boxes.Single(box => box.Name == "Option_" + Field + "_Value").SelectedIndex = 0;
            boxes.Single(box => box.Name == "Option_" + Field + "_Severity").SelectedIndex = 2;

            Assert.True(await WaitUntilAsync(host, () => Has(viewModel, "IDE0009")),
                "choosing the severity in Settings did not reach the open file.");
        }
        finally
        {
            settings!.Close();
        }
    }

    [AvaloniaFact]
    public async Task AnEditorConfigEditedOnDiskUpdatesTheProblemsOfAnOpenFile()
    {
        var (host, viewModel, _) = await OpenFileAsync();
        using var _ = host;

        Assert.False(Has(viewModel, "IDE0009"));

        var editorConfig = Path.Combine(_root, ".editorconfig");
        File.WriteAllText(editorConfig, "root = true\n[*.vb]\n" + Field + " = true:warning\n");

        Assert.True(await WaitUntilAsync(host, () => Has(viewModel, "IDE0009")),
            "the team's rule written to disk never showed in the problems.");

        File.Delete(editorConfig);

        Assert.True(await WaitUntilAsync(host, () => !Has(viewModel, "IDE0009")), "the deleted file's rule is still listed.");
    }
}
