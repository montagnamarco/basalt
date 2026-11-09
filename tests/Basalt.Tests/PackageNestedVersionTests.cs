using System.Diagnostics;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Avalonia.Threading;
using Basalt.Core.Localization;
using Basalt.Shell;
using Basalt.Workspace;

namespace Basalt.Tests;

public sealed class PackageNestedVersionTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("basalt-package-nested-version-").FullName;
    private string ProjectPath => Path.Combine(_root, "Sample.vbproj");

    private const string ProjectXml = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup><TargetFramework>net10.0</TargetFramework><Description>unsaved text</Description></PropertyGroup>
          <ItemGroup>
            <!-- Keep this comment and package metadata. -->
            <PackageReference Include="Example.Package">
              <Version>1.2.3</Version>
              <PrivateAssets>all</PrivateAssets>
            </PackageReference>
          </ItemGroup>
        </Project>
        """;

    [Fact]
    public async Task NestedVersionUpdatePreservesTextAndChangesTheEvaluatedSdkMetadata()
    {
        await File.WriteAllTextAsync(ProjectPath, ProjectXml);
        Assert.Equal("1.2.3", await EvaluateVersionAsync());
        Assert.Equal("1.2.3", Assert.Single(ProjectReferenceEditor.GetPackageReferences(ProjectXml)).Version);

        var updated = ProjectReferenceEditor.AddPackageReference(ProjectXml, "example.package", "2.3.4");
        Assert.Equal(ProjectXml.Replace("<Version>1.2.3</Version>", "<Version>2.3.4</Version>", StringComparison.Ordinal), updated);
        await File.WriteAllTextAsync(ProjectPath, updated);
        Assert.Equal("2.3.4", await EvaluateVersionAsync());
    }

    [Fact]
    public void InlineNestedVersionIsListedAndUpdatedWithoutMovingOtherText()
    {
        const string project = "<Project><ItemGroup><PackageReference Include=\"Example.Package\"><Version>1.2.3</Version><PrivateAssets>all</PrivateAssets></PackageReference></ItemGroup></Project>";
        Assert.Equal("1.2.3", Assert.Single(ProjectReferenceEditor.GetPackageReferences(project)).Version);
        var updated = ProjectReferenceEditor.AddPackageReference(project, "Example.Package", "2.3.4");
        Assert.Equal(project.Replace("<Version>1.2.3</Version>", "<Version>2.3.4</Version>", StringComparison.Ordinal), updated);
    }

    [Theory]
    [InlineData("<PackageReference Include=\"Example.Package\"><Version Condition=\"'$(Configuration)'=='Debug'\">1.2.3</Version></PackageReference>")]
    [InlineData("<PackageReference Include=\"Example.Package\"><Version>$(PackageVersion)</Version></PackageReference>")]
    [InlineData("<PackageReference Include=\"Example.Package\"><Version>1.2.3</Version><Version>2.0.0</Version></PackageReference>")]
    [InlineData("<PackageReference Include=\"Example.Package\" Version=\"1.2.3\"><Version>1.2.3</Version></PackageReference>")]
    [InlineData("<PackageReference Include=\"Example.Package\" Version=\"1.2.3\" /><PackageReference Include=\"example.package\" Version=\"2.0.0\" />")]
    [InlineData("<PackageReference Include=\"Example.Package\" Version=\"1.2.3\" /><PackageReference Update=\"Example.Package\" Version=\"2.0.0\" />")]
    [InlineData("<PackageReference Include=\"Example.Package\" Version=\"1.2.3\" /><PackageReference Update=\"Example.*\" Version=\"9.0.0\" />")]
    [InlineData("<PackageReference Include=\"Example.Package\" Version=\"1.2.3\" /><PackageReference Update=\"Other;Example.*\" Version=\"9.0.0\" />")]
    [InlineData("<PackageReference Include=\"Other;Example.Package\" Version=\"1.2.3\" />")]
    [InlineData("<PackageReference Include=\"$(Packages)\" Version=\"1.2.3\" />")]
    [InlineData("<PackageReference Include=\"Example.Package\" Version=\"1.2.3\" /><PackageReference Update=\"Unrelated.*\" Version=\"9.0.0\" />")]
    [InlineData("<PackageReference Include=\"Example.Package\" Version=\"1.2.3\" /><PackageReference Update=\"Example%2A\" Version=\"9.0.0\" />")]
    [InlineData("<PackageReference Include=\"Example.Package\" Version=\"1.2.3\" /><PackageReference Update=\"Example.Package;Other\" Version=\"2.0.0\" />")]
    [InlineData("<PackageReference Include=\"Example.Package\"><Version>1.2.3<!-- note --></Version></PackageReference>")]
    [InlineData("<PackageReference Include=\"Example.Package\"><x:Version xmlns:x=\"urn:foreign\">1.2.3</x:Version></PackageReference>")]
    public void AmbiguousOrComputedExistingReferencesRefuseTheUpdate(string items)
    {
        var project = "<Project><ItemGroup>" + items + "</ItemGroup></Project>";
        Assert.Throws<PackageReferenceEditException>(() => ProjectReferenceEditor.AddPackageReference(project, "Example.Package", "3.0.0"));
    }

    [Fact]
    public void AConditionedContainingItemGroupRefusesTheUpdate()
    {
        const string project = "<Project><ItemGroup Condition=\"'$(Configuration)'=='Debug'\"><PackageReference Include=\"Example.Package\"><Version>1.2.3</Version></PackageReference></ItemGroup></Project>";
        Assert.Throws<PackageReferenceEditException>(() => ProjectReferenceEditor.AddPackageReference(project, "Example.Package", "3.0.0"));
    }

    [Theory]
    [InlineData("$(PackageVersion)")]
    [InlineData("@(Versions)")]
    [InlineData("%(Metadata)")]
    [InlineData("1.2.3\n2.0.0")]
    public void ComputedOrMultilineNewVersionIsRefused(string version)
    {
        Assert.Throws<PackageReferenceEditException>(() => ProjectReferenceEditor.AddPackageReference(ProjectXml, "Example.Package", version));
    }

    [Theory]
    [InlineData("\r")]
    [InlineData("\r\n")]
    [InlineData("\n")]
    public void NamespacedProjectAndLineEndingsKeepOriginalFormatting(string newline)
    {
        var project = "<Project xmlns='http://schemas.microsoft.com/developer/msbuild/2003'>\n<ItemGroup>\n<PackageReference Include='Example.Package'>\n<Version> 1.2.3 </Version>\n</PackageReference>\n</ItemGroup>\n</Project>".Replace("\n", newline);
        var updated = ProjectReferenceEditor.AddPackageReference(project, "example.package", "2.3.4");
        Assert.Equal(project.Replace(" 1.2.3 ", " 2.3.4 ", StringComparison.Ordinal), updated);
    }

    [Theory]
    [InlineData("<PackageReference Include='Example.Package'><Version>&#49;.2.3</Version></PackageReference>", "&#49;.2.3", "2.3.4")]
    [InlineData("<PackageReference Include='Example.Package' Version='1.2.3' />", "Version='1.2.3'", "Version='2.3.4'")]
    public void NonBmpBeforeTheEditedNodePreservesOffsetsAndOtherText(string item, string oldText, string newText)
    {
        var project = "<Project><PropertyGroup><Description>🙂</Description></PropertyGroup><ItemGroup>" + item + "</ItemGroup></Project>";
        var updated = ProjectReferenceEditor.AddPackageReference(project, "Example.Package", "2.3.4");
        Assert.Equal(project.Replace(oldText, newText, StringComparison.Ordinal), updated);
    }

    [Fact]
    public void ProjectExtensionsPackageMetadataCannotBeUpdatedAsAProjectItem()
    {
        const string project = "<Project><ProjectExtensions><ItemGroup><PackageReference Include=\"Example.Package\"><Version>1.2.3</Version></PackageReference></ItemGroup></ProjectExtensions></Project>";
        Assert.Empty(ProjectReferenceEditor.GetPackageReferences(project));
        Assert.Throws<PackageReferenceEditException>(() => ProjectReferenceEditor.AddPackageReference(project, "Example.Package", "3.0.0"));
    }

    [AvaloniaFact]
    public void MultilineNewVersionShowsAReasonWithoutChangingTheProject()
    {
        var dialog = ReferencesDialog.CreateForProject(ProjectPath, [], ProjectXml, _ => { });
        var priorMessage = dialog.PackageMessageForTests;
        dialog.SetPackageFieldsForTests("Example.Package", "\n3.0.0\n");
        dialog.AddPackageFromFields();
        Assert.Equal(ProjectXml, dialog.WorkingXmlForTests);
        Assert.NotEqual(priorMessage, dialog.PackageMessageForTests);
    }

    [Fact]
    public void ForeignProjectWrapperIsNotTreatedAsAnMsBuildItem()
    {
        const string project = "<Project xmlns:x=\"urn:foreign\"><x:Project><ItemGroup><PackageReference Include=\"Example.Package\"><Version>1.2.3</Version></PackageReference></ItemGroup></x:Project></Project>";
        Assert.Empty(ProjectReferenceEditor.GetPackageReferences(project));
        Assert.Throws<PackageReferenceEditException>(() => ProjectReferenceEditor.AddPackageReference(project, "Example.Package", "3.0.0"));
    }

    [AvaloniaFact]
    public void ComputedNewVersionShowsAReasonWithoutChangingTheProject()
    {
        var dialog = ReferencesDialog.CreateForProject(ProjectPath, [], ProjectXml, _ => { });
        var priorMessage = dialog.PackageMessageForTests;
        dialog.SetPackageFieldsForTests("Example.Package", "$(NextVersion)");
        dialog.AddPackageFromFields();
        Assert.Equal(ProjectXml, dialog.WorkingXmlForTests);
        Assert.NotEqual(priorMessage, dialog.PackageMessageForTests);
    }

    [AvaloniaFact]
    public void InstalledNestedVersionCanBeStagedAndCancelOrAcceptPreservesTheDisk()
    {
        File.WriteAllText(ProjectPath, ProjectXml.Replace("unsaved text", "disk text", StringComparison.Ordinal));
        var disk = File.ReadAllText(ProjectPath);
        string? accepted = null;
        var cancel = ReferencesDialog.CreateForProject(ProjectPath, [], ProjectXml, _ => throw new InvalidOperationException());
        cancel.SelectInstalledPackageForTests(0);
        Assert.Equal("1.2.3", cancel.PackageVersionForTests);
        cancel.SetPackageFieldsForTests("Example.Package", "2.3.4");
        cancel.AddPackageFromFields();
        Assert.Contains("<Version>2.3.4</Version>", cancel.WorkingXmlForTests);
        cancel.CancelButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Null(cancel.AcceptedXml);
        Assert.Equal(disk, File.ReadAllText(ProjectPath));

        var accept = ReferencesDialog.CreateForProject(ProjectPath, [], ProjectXml, text => accepted = text);
        accept.SetPackageFieldsForTests("Example.Package", "2.3.4");
        accept.AddPackageFromFields();
        accept.OkButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(ProjectXml.Replace("<Version>1.2.3</Version>", "<Version>2.3.4</Version>", StringComparison.Ordinal), accepted);
        Assert.Equal(disk, File.ReadAllText(ProjectPath));
    }

    [AvaloniaFact]
    public void AmbiguousUpdateDisplaysAReasonAndKeepsProjectTextUnchanged()
    {
        var project = ProjectXml.Replace("<Version>1.2.3</Version>", "<Version>$(PackageVersion)</Version>", StringComparison.Ordinal);
        var dialog = ReferencesDialog.CreateForProject(ProjectPath, [], project, _ => { });
        var priorMessage = dialog.PackageMessageForTests;
        dialog.SetPackageFieldsForTests("Example.Package", "3.0.0");
        dialog.AddPackageFromFields();
        Assert.Equal(project, dialog.WorkingXmlForTests);
        Assert.NotEqual(priorMessage, dialog.PackageMessageForTests);
        Assert.False(string.IsNullOrWhiteSpace(dialog.PackageMessageForTests));
    }

    [AvaloniaTheory]
    [InlineData(0)]
    [InlineData(1)]
    public void RemovingInlinePackagesRefusesWithoutLosingUnsavedTextOrDisk(int selectedIndex)
    {
        const string project = "<Project><ItemGroup><PackageReference Include=\"One\" Version=\"1.0\" /><PackageReference Include=\"Two\" Version=\"2.0\" /></ItemGroup></Project>";
        File.WriteAllText(ProjectPath, "<Project />");
        var discoveryCalls = 0;
        var dialog = new ReferencesDialog(ProjectPath, [], project, _ => throw new InvalidOperationException(),
            packageCatalogFactory: () => throw new InvalidOperationException(),
            sourceDiscovery: (_, _) =>
            {
                discoveryCalls++;
                throw new InvalidOperationException();
            });
        dialog.Show();
        try
        {
            dialog.GetVisualDescendants().OfType<TabControl>().Single().SelectedIndex = 2;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0, discoveryCalls);
            dialog.SelectInstalledPackageForTests(selectedIndex);
            var remove = dialog.GetVisualDescendants().OfType<Button>()
                .Single(button => Equals(button.Content, Localizer.Get(StringKeys.ReferencesRemove)));
            remove.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(project, dialog.WorkingXmlForTests);
            Assert.Equal(Localizer.Get(StringKeys.ReferencesPackageEditAmbiguous), dialog.PackageMessageForTests);
            Assert.Equal("<Project />", File.ReadAllText(ProjectPath));
            dialog.CancelButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Null(dialog.AcceptedXml);
        }
        finally
        {
            if (dialog.IsVisible) dialog.Close();
        }
    }

    [Theory]
    [InlineData("<Project>\r<ItemGroup>\r<PackageReference Include=\"One\" Version=\"1.0\" />\r</ItemGroup>\r</Project>")]
    [InlineData("<m:Project xmlns:m=\"http://schemas.microsoft.com/developer/msbuild/2003\">\n<m:ItemGroup>\n<m:PackageReference Include=\"One\" Version=\"1.0\" />\n</m:ItemGroup>\n</m:Project>")]
    public void RemovingCrOnlyOrPrefixedItemsIsRefused(string project)
    {
        Assert.Throws<PackageReferenceEditException>(() => ProjectReferenceEditor.RemovePackageReference(project, "One"));
    }

    [Fact]
    public void RemovingAnIsolatedPackagePreservesAllOtherText()
    {
        const string project = "<Project>\n  <ItemGroup>\n    <!-- keep -->\n    <PackageReference Include=\"One\" Version=\"1.0\" />\n    <PackageReference Include=\"Two\" Version=\"2.0\" />\n  </ItemGroup>\n</Project>";
        var expected = project.Replace("    <PackageReference Include=\"One\" Version=\"1.0\" />\n", "", StringComparison.Ordinal);
        Assert.Equal(expected, ProjectReferenceEditor.RemovePackageReference(project, "One"));
    }

    [Theory]
    [InlineData("<Project><ItemGroup Condition=\"'$(Configuration)'=='Debug'\"><PackageReference Include=\"One\" Version=\"1.0\" /></ItemGroup></Project>")]
    [InlineData("<Project><ItemGroup><PackageReference Include=\"One\" Version=\"1.0\" /><PackageReference Include=\"One\" Version=\"2.0\" /></ItemGroup></Project>")]
    public void RemovingConditionalOrDuplicatePackagesIsRefused(string project)
    {
        Assert.Throws<PackageReferenceEditException>(() => ProjectReferenceEditor.RemovePackageReference(project, "One"));
    }

    private async Task<string?> EvaluateVersionAsync()
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = _root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var argument in new[] { "msbuild", ProjectPath, "-noAutoResponse", "-verbosity:quiet", "-getItem:PackageReference" })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        await errors;
        Assert.Equal(0, process.ExitCode);
        using var document = JsonDocument.Parse(await output);
        var references = document.RootElement.GetProperty("Items").GetProperty("PackageReference").EnumerateArray().ToArray();
        return Assert.Single(references).GetProperty("Version").GetString();
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
