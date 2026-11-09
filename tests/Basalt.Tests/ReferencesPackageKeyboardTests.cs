using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Avalonia.Threading;
using Basalt.Core.Localization;
using Basalt.Shell;
using Basalt.Workspace;

namespace Basalt.Tests;

public sealed class ReferencesPackageKeyboardTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("basalt-references-package-keys-").FullName;

    private const string ProjectXml = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework>
          </PropertyGroup>
        </Project>
        """;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [AvaloniaTheory]
    [InlineData(0)]
    [InlineData(1)]
    public void EnterInEitherPackageFieldAddsAndLeavesTheDialogOpen(int fieldIndex)
    {
        var (dialog, projectPath) = CreateDialog();
        dialog.Show();
        SelectPackagesTab(dialog);
        var packageFields = FindPackageFields(dialog);

        packageFields[fieldIndex].Text = fieldIndex == 0 ? "Humanizer" : "2.14.1";
        packageFields[1 - fieldIndex].Text = fieldIndex == 0 ? "2.14.1" : "Humanizer";
        Press(dialog, packageFields[fieldIndex], Key.Enter);

        var references = ProjectReferenceEditor.GetPackageReferences(dialog.WorkingXmlForTests);
        Assert.Single(references);
        Assert.Equal("Humanizer", references[0].Id);
        Assert.Equal("2.14.1", references[0].Version);
        Assert.Null(dialog.AcceptedXml);
        Assert.True(dialog.IsVisible);
        Assert.True(File.Exists(projectPath));
    }

    [AvaloniaFact]
    public void EscapeInAPackageFieldStillCancelsTheDialog()
    {
        var (dialog, projectPath) = CreateDialog();
        var original = File.ReadAllText(projectPath);
        dialog.Show();
        SelectPackagesTab(dialog);
        var packageFields = FindPackageFields(dialog);
        packageFields[0].Text = "Humanizer";
        packageFields[1].Text = "2.14.1";
        Press(dialog, packageFields[0], Key.Escape);

        Assert.False(dialog.IsVisible);
        Assert.Null(dialog.AcceptedXml);
        Assert.Equal(original, File.ReadAllText(projectPath));
    }

    [AvaloniaFact]
    public void EnterOutsideThePackageFieldsStillAcceptsTheDialog()
    {
        var (dialog, projectPath) = CreateDialog();
        dialog.Show();
        dialog.Focus();
        Press(dialog, dialog, Key.Enter);

        Assert.False(dialog.IsVisible);
        Assert.Equal(ProjectXml, File.ReadAllText(projectPath));
        Assert.Equal(ProjectXml, dialog.AcceptedXml);
    }

    [AvaloniaFact]
    public void EnterWithAMissingVersionShowsValidationAndKeepsTheDialogOpen()
    {
        var (dialog, _) = CreateDialog();
        dialog.Show();
        SelectPackagesTab(dialog);
        var packageFields = FindPackageFields(dialog);
        packageFields[0].Text = "Humanizer";
        packageFields[1].Text = " ";
        Press(dialog, packageFields[1], Key.Enter);

        Assert.Empty(ProjectReferenceEditor.GetPackageReferences(dialog.WorkingXmlForTests));
        Assert.True(dialog.PackageManagedCentrallyMessageVisibleForTests);
        Assert.Null(dialog.AcceptedXml);
        Assert.True(dialog.IsVisible);
    }

    [AvaloniaFact]
    public void EnterUpdatesAnExistingPackageWithoutAddingADuplicate()
    {
        const string projectXml = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="humanizer" Version="2.0.0" />
              </ItemGroup>
            </Project>
            """;
        var (dialog, _) = CreateDialog(projectXml);
        dialog.Show();
        SelectPackagesTab(dialog);
        var packageFields = FindPackageFields(dialog);
        packageFields[0].Text = "Humanizer";
        packageFields[1].Text = "2.14.1";

        Press(dialog, packageFields[1], Key.Enter);

        var reference = Assert.Single(ProjectReferenceEditor.GetPackageReferences(dialog.WorkingXmlForTests));
        Assert.Equal("humanizer", reference.Id);
        Assert.Equal("2.14.1", reference.Version);
        Assert.Null(dialog.AcceptedXml);
        Assert.True(dialog.IsVisible);
    }

    private (ReferencesDialog Dialog, string ProjectPath) CreateDialog(string projectXml = ProjectXml)
    {
        var projectPath = Path.Combine(_root, "App.vbproj");
        File.WriteAllText(projectPath, projectXml);

        var discoveryCalls = 0;
        var dialog = new ReferencesDialog(projectPath, [], projectXml,
            packageCatalogFactory: () => throw new InvalidOperationException(),
            sourceDiscovery: (_, _) =>
            {
                discoveryCalls++;
                throw new InvalidOperationException();
            });
        dialog.Opened += (_, _) => Assert.Equal(0, discoveryCalls);

        return (dialog, projectPath);
    }

    private static TextBox[] FindPackageFields(ReferencesDialog dialog)
    {
        var tabs = dialog.GetVisualDescendants().OfType<TabControl>().Single();
        tabs.SelectedIndex = 2;

        Dispatcher.UIThread.RunJobs();
        dialog.UpdateLayout();
        dialog.ScrollPackagePageToEndForTests();
        Dispatcher.UIThread.RunJobs();
        dialog.UpdateLayout();

        var fields = dialog.GetVisualDescendants().OfType<TextBox>().ToArray();
        return
        [
            fields.Single(field => field.PlaceholderText == Localizer.Get(StringKeys.ReferencesPackageId)),
            fields.Single(field => field.PlaceholderText == Localizer.Get(StringKeys.ReferencesPackageVersion))
        ];
    }

    private static void SelectPackagesTab(ReferencesDialog dialog) =>
        dialog.GetVisualDescendants().OfType<TabControl>().Single().SelectedIndex = 2;

    private static void Press(Window window, Control target, Key key)
    {
        target.Focus();
        window.KeyPress(key, RawInputModifiers.None,
            key == Key.Enter ? PhysicalKey.Enter : PhysicalKey.Escape, null);
    }
}
