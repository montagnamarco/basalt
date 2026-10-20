using Avalonia.Headless.XUnit;
using Basalt.Core.Localization;
using Basalt.Core.Settings;
using Basalt.Designer;
using Basalt.Shell.ViewModels;
using Basalt.Workspace.Projects;

namespace Basalt.Tests;

/// <summary>
/// A path that is neither a solution nor a project, given on the command line or left in an old Recent entry
/// (a Visual Basic 6 .vbp, say), is refused before anything is closed: the solution in use stays open.
/// </summary>
[Collection(SettingsFileCollection.Name)]
public sealed class OpeningANonSolutionFileTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("basalt-open-refused-").FullName;

    private readonly string? _previousSettings = Environment.GetEnvironmentVariable("BASALT_SETTINGS");

    /// <summary>A settings file of this class's own, so the Recent list read back holds only what these tests opened.</summary>
    public OpeningANonSolutionFileTests() =>
        Environment.SetEnvironmentVariable("BASALT_SETTINGS", Path.Combine(_root, "settings.json"));

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("BASALT_SETTINGS", _previousSettings);

        try { Directory.Delete(_root, true); } catch { }
    }

    [AvaloniaTheory]
    [InlineData("Anagrafica.vbp")]
    [InlineData("Form1.frm")]
    [InlineData("notes.txt")]
    [InlineData("Makefile")]
    public async Task AFileThatIsNotASolutionOrAProjectLeavesTheOpenSolutionAsItWas(string fileName)
    {
        var created = await SolutionTemplates.CreateAsync(_root, "Kept", ProjectTemplate.ClassLibrary);
        var refused = Path.Combine(_root, fileName);
        await File.WriteAllTextAsync(refused, "not a solution");

        var openedPaths = new List<string>();
        using var viewModel = new MainWindowViewModel();
        viewModel.Opened += (_, opened) => openedPaths.Add(opened.Path);

        await viewModel.OpenSolutionAsync(created.SolutionPath);
        var sourceFile = Directory.EnumerateFiles(_root, "*.vb", SearchOption.AllDirectories).First();
        await viewModel.OpenFileAsync(sourceFile);
        var documentsBefore = viewModel.OpenDocuments.ToList();
        var recentBefore = new SettingsStore().Load().Recent.Solutions.ToList();
        openedPaths.Clear();

        await viewModel.OpenSolutionAsync(refused);

        Assert.Equal(created.SolutionPath, viewModel.SolutionPath);
        Assert.NotEmpty(documentsBefore);
        Assert.Equal(documentsBefore, viewModel.OpenDocuments.ToList());
        Assert.Same(documentsBefore[0], viewModel.ActiveDocument);
        Assert.Empty(openedPaths);
        Assert.Equal(recentBefore, new SettingsStore().Load().Recent.Solutions.ToList());
        Assert.Equal(Localizer.Get(StringKeys.StatusNotSolutionOrProject, fileName), viewModel.StatusMessage);
    }

    [Theory]
    [InlineData("A.sln", true)]
    [InlineData("A.SLNX", true)]
    [InlineData("A.vbproj", true)]
    [InlineData("A.csproj", true)]
    [InlineData("A.vbp", false)]
    [InlineData("A.vb", false)]
    [InlineData("vbproj", false)]
    [InlineData("", false)]
    public void OnlySolutionsAndProjectsAreOpenable(string path, bool expected)
    {
        Assert.Equal(expected, SolutionFile.IsOpenable(path));
    }
}
