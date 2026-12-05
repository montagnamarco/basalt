using System.Text;
using Basalt.Workspace;

namespace Basalt.Tests;

/// <summary>
/// Unit tests for the filesystem side of Solution Explorer's Rename and
/// Delete (<see cref="ExplorerFileOperations"/>) — no window, no Avalonia,
/// no Roslyn, just a temporary directory.
/// </summary>
public sealed class ExplorerFileOperationsTests
{
    private static string TempDirectory() =>
        Directory.CreateTempSubdirectory("basalt-explorer-fileops-").FullName;

    [Fact]
    public void RenameMovesAFileToItsNewName()
    {
        var root = TempDirectory();
        var oldPath = Path.Combine(root, "Old.vb");
        File.WriteAllText(oldPath, "Module Old\nEnd Module\n");

        var newPath = ExplorerFileOperations.Rename(oldPath, "New.vb", isDirectory: false);

        Assert.Equal(Path.Combine(root, "New.vb"), newPath);
        Assert.False(File.Exists(oldPath));
        Assert.True(File.Exists(newPath));
        Assert.Equal("Module Old\nEnd Module\n", File.ReadAllText(newPath));
    }

    [Fact]
    public void RenameMovesAFolderAndEverythingInsideIt()
    {
        var root = TempDirectory();
        var oldFolder = Path.Combine(root, "OldFolder");
        Directory.CreateDirectory(oldFolder);
        File.WriteAllText(Path.Combine(oldFolder, "Inner.vb"), "Module Inner\nEnd Module\n");

        var newFolder = ExplorerFileOperations.Rename(oldFolder, "NewFolder", isDirectory: true);

        Assert.Equal(Path.Combine(root, "NewFolder"), newFolder);
        Assert.False(Directory.Exists(oldFolder));
        Assert.True(File.Exists(Path.Combine(newFolder, "Inner.vb")));
    }

    /// <summary>
    /// A rename that only changes letter case must still change what the
    /// filesystem reports, on Windows and macOS where a direct move onto a
    /// path that only differs by case is a no-op rather than a rename —
    /// the reason <see cref="ExplorerFileOperations.Rename"/> moves through
    /// a throwaway name first.
    /// </summary>
    [Fact]
    public void RenameWithOnlyACaseChangeStillChangesTheStoredName()
    {
        var root = TempDirectory();
        var oldPath = Path.Combine(root, "lowercase.vb");
        File.WriteAllText(oldPath, "Module LowerCase\nEnd Module\n");

        var newPath = ExplorerFileOperations.Rename(oldPath, "Lowercase.vb", isDirectory: false);

        Assert.Equal(Path.Combine(root, "Lowercase.vb"), newPath);
        Assert.True(File.Exists(newPath));
        Assert.Equal("Module LowerCase\nEnd Module\n", File.ReadAllText(newPath));

        var storedName = Path.GetFileName(Directory.EnumerateFiles(root).Single());
        Assert.Equal("Lowercase.vb", storedName, StringComparer.Ordinal);
    }

    [Fact]
    public void CaseOnlyRenameRestoresTheSourceWhenTheDestinationIsOccupied()
    {
        var root = TempDirectory();
        try
        {
            var source = Path.Combine(root, "Form.vb");
            var destination = Path.Combine(root, "form.vb");
            File.WriteAllText(source, "Public Class OriginalForm");
            Assert.SkipWhen(File.Exists(destination), "The temporary filesystem is case-insensitive.");
            File.WriteAllText(destination, "Public Class OtherForm");

            Assert.Throws<IOException>(() => ExplorerFileOperations.Rename(source, "form.vb", isDirectory: false));

            Assert.Equal("Public Class OriginalForm", File.ReadAllText(source));
            Assert.Equal("Public Class OtherForm", File.ReadAllText(destination));
            Assert.Equal(2, Directory.GetFileSystemEntries(root).Length);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void RenameToItsOwnUnchangedNameDoesNothing()
    {
        var root = TempDirectory();
        var path = Path.Combine(root, "Same.vb");
        File.WriteAllText(path, "Module Same\nEnd Module\n");

        var result = ExplorerFileOperations.Rename(path, "Same.vb", isDirectory: false);

        Assert.Equal(path, result);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void RenameRefusesAnAlreadyExistingName()
    {
        var root = TempDirectory();
        var oldPath = Path.Combine(root, "Old.vb");
        File.WriteAllText(oldPath, "Module Old\nEnd Module\n");
        File.WriteAllText(Path.Combine(root, "Taken.vb"), "Module Taken\nEnd Module\n");

        Assert.Throws<IOException>(() => ExplorerFileOperations.Rename(oldPath, "Taken.vb", isDirectory: false));
    }

    [Fact]
    public void DeleteRemovesAFile()
    {
        var root = TempDirectory();
        var path = Path.Combine(root, "Gone.vb");
        File.WriteAllText(path, "Module Gone\nEnd Module\n");

        ExplorerFileOperations.Delete(path, isDirectory: false);

        Assert.False(File.Exists(path));
    }

    [Fact]
    public void DeleteRemovesAFolderAndEverythingInsideIt()
    {
        var root = TempDirectory();
        var folder = Path.Combine(root, "GoneFolder");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "Inner.vb"), "Module Inner\nEnd Module\n");

        ExplorerFileOperations.Delete(folder, isDirectory: true);

        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public void FormCompanionsFindsTheDesignerAndResxNextToAFormsVbFile()
    {
        var root = TempDirectory();
        var formPath = Path.Combine(root, "Form1.vb");
        var designerPath = Path.Combine(root, "Form1.Designer.vb");
        var resxPath = Path.Combine(root, "Form1.resx");
        File.WriteAllText(formPath, "Public Class Form1\nEnd Class\n");
        File.WriteAllText(designerPath, "Partial Class Form1\nEnd Class\n");
        File.WriteAllText(resxPath, "<root></root>\n");

        var companions = ExplorerFileOperations.FormCompanions(formPath);

        Assert.Equal(2, companions.Count);
        Assert.Contains(designerPath, companions);
        Assert.Contains(resxPath, companions);
    }

    /// <summary>Most .vb files are not a form and have neither companion.</summary>
    [Fact]
    public void FormCompanionsIsEmptyForAPlainVbFile()
    {
        var root = TempDirectory();
        var path = Path.Combine(root, "Module1.vb");
        File.WriteAllText(path, "Module Module1\nEnd Module\n");

        Assert.Empty(ExplorerFileOperations.FormCompanions(path));
    }

    /// <summary>Asking from the generated Designer.vb half never reports itself as its own companion.</summary>
    [Fact]
    public void FormCompanionsIsEmptyWhenAskedFromTheDesignerFileItself()
    {
        var root = TempDirectory();
        var designerPath = Path.Combine(root, "Form1.Designer.vb");
        File.WriteAllText(Path.Combine(root, "Form1.vb"), "Public Class Form1\nEnd Class\n");
        File.WriteAllText(designerPath, "Partial Class Form1\nEnd Class\n");

        Assert.Empty(ExplorerFileOperations.FormCompanions(designerPath));
    }

    /// <summary>
    /// Renaming a form's own .vb file carries its Designer.vb and .resx
    /// along with it under the new name, the way Visual Studio renames all
    /// three together.
    /// </summary>
    [Fact]
    public void RenameFileCarriesTheDesignerAndResxCompanionsAlong()
    {
        var root = TempDirectory();
        var formPath = Path.Combine(root, "Form1.vb");
        var designerPath = Path.Combine(root, "Form1.Designer.vb");
        var resxPath = Path.Combine(root, "Form1.resx");
        File.WriteAllText(formPath, "Public Class Form1\nEnd Class\n");
        File.WriteAllText(designerPath, "Partial Class Form1\nEnd Class\n");
        File.WriteAllText(resxPath, "<root></root>\n");

        var moves = ExplorerFileOperations.RenameFile(formPath, "Renamed.vb");

        var newFormPath = Path.Combine(root, "Renamed.vb");
        var newDesignerPath = Path.Combine(root, "Renamed.Designer.vb");
        var newResxPath = Path.Combine(root, "Renamed.resx");

        Assert.Equal(3, moves.Count);
        Assert.Contains((formPath, newFormPath), moves);
        Assert.Contains((designerPath, newDesignerPath), moves);
        Assert.Contains((resxPath, newResxPath), moves);

        Assert.True(File.Exists(newFormPath));
        Assert.True(File.Exists(newDesignerPath));
        Assert.True(File.Exists(newResxPath));
        Assert.False(File.Exists(formPath));
        Assert.False(File.Exists(designerPath));
        Assert.False(File.Exists(resxPath));
    }

    /// <summary>
    /// When a companion's target name is already taken, the whole rename is
    /// rolled back rather than leaving the form split between its old and
    /// new name — the primary file renamed but a companion stranded under
    /// the old one.
    /// </summary>
    [Fact]
    public void RenameFileRollsBackWhenACompanionsTargetNameIsTaken()
    {
        var root = TempDirectory();
        var formPath = Path.Combine(root, "Form1.vb");
        var designerPath = Path.Combine(root, "Form1.Designer.vb");
        File.WriteAllText(formPath, "Public Class Form1\nEnd Class\n");
        File.WriteAllText(designerPath, "Partial Class Form1\nEnd Class\n");
        // Already occupies the Designer.vb companion's computed target name.
        File.WriteAllText(Path.Combine(root, "Renamed.Designer.vb"), "' in the way\n");

        Assert.Throws<IOException>(() => ExplorerFileOperations.RenameFile(formPath, "Renamed.vb"));

        Assert.True(File.Exists(formPath), "the primary file was left renamed after the rollback");
        Assert.True(File.Exists(designerPath), "the Designer.vb companion was left stranded after the rollback");
        Assert.False(File.Exists(Path.Combine(root, "Renamed.vb")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RenameFilePreservesAnUndecodableProjectAndRestoresAllNames(bool withByteOrderMark)
    {
        var root = TempDirectory();
        var project = Path.Combine(root, "App.vbproj");
        var form = Path.Combine(root, "Form1.vb");
        var designer = Path.Combine(root, "Form1.Designer.vb");
        var resources = Path.Combine(root, "Form1.resx");
        byte[] preamble = withByteOrderMark ? [0xEF, 0xBB, 0xBF] : [];
        byte[] projectBytes =
        [
            ..preamble,
            .."<Project><!--"u8,
            0xFF,
            .."--><ItemGroup><Compile Update='Form1.Designer.vb'/></ItemGroup></Project>"u8
        ];
        File.WriteAllBytes(project, projectBytes);
        File.WriteAllText(form, "Public Class Form1\r\nEnd Class\r\n");
        File.WriteAllText(designer, "Partial Class Form1\r\nEnd Class\r\n");
        File.WriteAllText(resources, "<root/>");

        Assert.Throws<IOException>(() =>
            ExplorerFileOperations.RelocateFile(form, root, "Renamed.vb", updateProjectItems: true));

        Assert.Equal(projectBytes, File.ReadAllBytes(project));
        Assert.Equal("Public Class Form1\r\nEnd Class\r\n", File.ReadAllText(form));
        Assert.Equal("Partial Class Form1\r\nEnd Class\r\n", File.ReadAllText(designer));
        Assert.Equal("<root/>", File.ReadAllText(resources));
        Assert.Equal(4, Directory.GetFileSystemEntries(root).Length);
    }

    /// <summary>
    /// The pair Visual Studio writes for every form follows the rename, so
    /// the Designer.vb stays nested under its form when the project goes
    /// back to Visual Studio; nothing else in the project file changes.
    /// </summary>
    [Fact]
    public void RenameFileRewritesTheProjectsDependentUponPair()
    {
        var root = TempDirectory();
        var project = Path.Combine(root, "App.vbproj");
        var projectText = """
            <Project Sdk="Microsoft.NET.Sdk">
              <!-- kept as written -->
              <ItemGroup>
                <Compile Update="Form1.Designer.vb">
                  <DependentUpon>Form1.vb</DependentUpon>
                </Compile>
                <EmbeddedResource Update="Form1.resx">
                  <DependentUpon>Form1.vb</DependentUpon>
                </EmbeddedResource>
                <Compile Update="Form10.Designer.vb">
                  <DependentUpon>Form10.vb</DependentUpon>
                </Compile>
              </ItemGroup>
            </Project>
            """;
        File.WriteAllText(project, projectText);
        File.WriteAllText(Path.Combine(root, "Form1.vb"), "Public Class Form1\nEnd Class\n");
        File.WriteAllText(Path.Combine(root, "Form1.Designer.vb"), "Partial Class Form1\nEnd Class\n");
        File.WriteAllText(Path.Combine(root, "Form1.resx"), "<root />");

        var moves = ExplorerFileOperations.RenameFile(Path.Combine(root, "Form1.vb"), "MainForm.vb");
        Assert.Equal(project, ExplorerFileOperations.RewriteProjectItems(moves));

        var expected = projectText
            .Replace("Update=\"Form1.Designer.vb\"", "Update=\"MainForm.Designer.vb\"")
            .Replace("Update=\"Form1.resx\"", "Update=\"MainForm.resx\"")
            .Replace("<DependentUpon>Form1.vb</DependentUpon>", "<DependentUpon>MainForm.vb</DependentUpon>");

        Assert.Equal(expected, File.ReadAllText(project));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ProjectRenamePreservesItsByteOrderMarkAndLineEndings(bool bigEndian)
    {
        var root = TempDirectory();
        try
        {
            var project = Path.Combine(root, "App.vbproj");
            var form = Path.Combine(root, "Form.vb");
            const string original = "<Project>\r\n<!-- Crème -->\r\n<ItemGroup>\r\n"
                + "<Compile Include=\"Form.vb\" />\r\n</ItemGroup>\r\n</Project>\r\n";
            var encoding = new UnicodeEncoding(bigEndian, byteOrderMark: true);
            File.WriteAllText(project, original, encoding);
            File.WriteAllText(form, "Public Class Form");

            ExplorerFileOperations.RelocateFile(form, root, "MainForm.vb", updateProjectItems: true);

            var expected = original.Replace("Form.vb", "MainForm.vb", StringComparison.Ordinal);
            Assert.Equal(encoding.GetPreamble().Concat(encoding.GetBytes(expected)).ToArray(), File.ReadAllBytes(project));
            Assert.Equal(2, Directory.GetFileSystemEntries(root).Length);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>A plain .vb file with no companions renames exactly as <see cref="Rename"/> alone would.</summary>
    [Fact]
    public void ReadOnlyProjectRollsBackTheFormAndItsCompanions()
    {
        var root = TempDirectory();
        var project = Path.Combine(root, "App.vbproj");
        var oldForm = Path.Combine(root, "Form1.vb");
        var oldDesigner = Path.Combine(root, "Form1.Designer.vb");
        var oldResources = Path.Combine(root, "Form1.resx");
        const string projectText = """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup><Compile Update="Form1.Designer.vb" /></ItemGroup>
            </Project>
            """;

        File.WriteAllText(project, projectText);
        File.WriteAllText(oldForm, "Public Class Form1");
        File.WriteAllText(oldDesigner, "Partial Class Form1");
        File.WriteAllText(oldResources, "<root />");
        var originalAttributes = File.GetAttributes(project);
        File.SetAttributes(project, originalAttributes | FileAttributes.ReadOnly);

        try
        {
            var failure = Record.Exception(() => ExplorerFileOperations.RelocateFile(
                oldForm, root, "MainForm.vb", updateProjectItems: true));

            Assert.True(failure is IOException or UnauthorizedAccessException, failure?.ToString());
            Assert.Equal(projectText, File.ReadAllText(project));
            Assert.Equal("Public Class Form1", File.ReadAllText(oldForm));
            Assert.Equal("Partial Class Form1", File.ReadAllText(oldDesigner));
            Assert.Equal("<root />", File.ReadAllText(oldResources));
            Assert.Empty(Directory.GetFiles(root, "MainForm*"));
        }
        finally
        {
            File.SetAttributes(project, originalAttributes);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ProjectRenamePreservesSeparatorsQuotesAndEscapedFileNames()
    {
        var root = TempDirectory();
        try
        {
            var folder = Directory.CreateDirectory(Path.Combine(root, "Forms")).FullName;
            var project = Path.Combine(root, "App.vbproj");
            var form = Path.Combine(folder, "A&B.vb");
            const string projectText = """
                <Project>
                  <!-- Keep Include='Forms/A&amp;B.vb' in this comment. -->
                  <PropertyGroup>
                    <Description>Keep Include='Forms/A&amp;B.vb' as documentation.</Description>
                  </PropertyGroup>
                  <ItemGroup>
                    <Compile Include="Other.vb" Label="Include='Forms/A&amp;B.vb'" />
                    <Compile Include = 'Forms/A&amp;B.vb' />
                    <Compile Update="Forms\A&amp;B.Designer.vb">
                      <DependentUpon> A&amp;B.vb </DependentUpon>
                    </Compile>
                  </ItemGroup>
                </Project>
                """;
            File.WriteAllText(project, projectText);
            File.WriteAllText(form, "Public Class Entry");
            File.WriteAllText(Path.Combine(folder, "A&B.Designer.vb"), "Partial Class Entry");

            ExplorerFileOperations.RelocateFile(form, folder, "C&D.vb", updateProjectItems: true);

            var expected = projectText
                .Replace("Include = 'Forms/A&amp;B.vb'", "Include = 'Forms/C&amp;D.vb'", StringComparison.Ordinal)
                .Replace("Forms\\A&amp;B.Designer.vb", "Forms\\C&amp;D.Designer.vb", StringComparison.Ordinal)
                .Replace("> A&amp;B.vb <", "> C&amp;D.vb <", StringComparison.Ordinal);
            Assert.Equal(expected, File.ReadAllText(project));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ProjectRenameLeavesNonItemAttributesInCustomTargetsUntouched()
    {
        var root = TempDirectory();
        try
        {
            var project = Path.Combine(root, "App.vbproj");
            var form = Path.Combine(root, "Form1.vb");
            const string projectText = """
                <Project xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
                  <ItemGroup>
                    <Compile Include='Form1.vb' />
                  </ItemGroup>
                  <Target Name="PrepareInput">
                    <CustomTask Include='Form1.vb' Update='Form1.vb' Remove='Form1.vb' />
                    <ItemGroup>
                      <DesignInput Include='Form1.vb' />
                    </ItemGroup>
                  </Target>
                </Project>
                """;
            File.WriteAllText(project, projectText);
            File.WriteAllText(form, "Public Class Form1");

            ExplorerFileOperations.RelocateFile(form, root, "MainForm.vb", updateProjectItems: true);

            var expected = projectText
                .Replace("<Compile Include='Form1.vb'", "<Compile Include='MainForm.vb'", StringComparison.Ordinal)
                .Replace("<DesignInput Include='Form1.vb'", "<DesignInput Include='MainForm.vb'", StringComparison.Ordinal);
            Assert.Equal(expected, File.ReadAllText(project));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ProjectRenamePreservesPackageIdsThatMatchTheFileName()
    {
        var root = TempDirectory();
        try
        {
            var project = Path.Combine(root, "App.vbproj");
            var form = Path.Combine(root, "Form1.vb");
            const string projectText = """
                <Project>
                  <ItemGroup>
                    <Compile Update="Form1.vb" />
                    <PackageReference Include="Form1.vb" Version="1.0.0" />
                    <PackageVersion Update="Form1.vb" Version="1.0.0" />
                    <PackageDownload Include="Form1.vb" Version="[1.0.0]" />
                  </ItemGroup>
                </Project>
                """;
            File.WriteAllText(project, projectText);
            File.WriteAllText(form, "Public Class Form1");

            ExplorerFileOperations.RelocateFile(form, root, "MainForm.vb", updateProjectItems: true);

            var expected = projectText.Replace("<Compile Update=\"Form1.vb\"",
                "<Compile Update=\"MainForm.vb\"", StringComparison.Ordinal);
            Assert.Equal(expected, File.ReadAllText(project));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ReadOnlyProjectRollsBackTheFolderAndItsContents()
    {
        var root = TempDirectory();
        var project = Path.Combine(root, "App.vbproj");
        var folder = Directory.CreateDirectory(Path.Combine(root, "Original")).FullName;
        var form = Path.Combine(folder, "Form.vb");
        File.WriteAllText(project, "<Project><ItemGroup><Compile Include='Original/Form.vb'/></ItemGroup></Project>");
        File.WriteAllText(form, "Public Class Form");
        var originalProject = File.ReadAllBytes(project);
        var originalAttributes = File.GetAttributes(project);
        File.SetAttributes(project, originalAttributes | FileAttributes.ReadOnly);
        try
        {
            Assert.Throws<UnauthorizedAccessException>(() =>
                ExplorerFileOperations.RelocateProjectDirectory(folder, root, "Renamed"));

            Assert.Equal(originalProject, File.ReadAllBytes(project));
            Assert.Equal("Public Class Form", File.ReadAllText(form));
            Assert.False(Directory.Exists(Path.Combine(root, "Renamed")));
        }
        finally
        {
            File.SetAttributes(project, originalAttributes);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void FolderRenameUpdatesGlobPrefixesWithoutChangingThePatterns()
    {
        var root = TempDirectory();
        try
        {
            var folder = Directory.CreateDirectory(Path.Combine(root, "Forms")).FullName;
            var project = Path.Combine(root, "App.vbproj");
            const string original = """
                <Project>
                  <ItemGroup>
                    <Compile Include="Forms\**\*.vb;FormsBackup\**\*.vb;$(SourceRoot)/Forms/**/*.vb"
                             Exclude="Forms/**/*.generated.vb"/>
                    <Compile Remove="Forms/Generated/Form?.vb"/>
                    <EmbeddedResource Update="Forms/**/*.resx"/>
                  </ItemGroup>
                </Project>
                """;
            File.WriteAllText(project, original);

            ExplorerFileOperations.RelocateProjectDirectory(folder, root, "Screens");

            var expected = original
                .Replace("Include=\"Forms\\", "Include=\"Screens\\", StringComparison.Ordinal)
                .Replace("Exclude=\"Forms/", "Exclude=\"Screens/", StringComparison.Ordinal)
                .Replace("Remove=\"Forms/", "Remove=\"Screens/", StringComparison.Ordinal)
                .Replace("Update=\"Forms/", "Update=\"Screens/", StringComparison.Ordinal);
            Assert.Equal(expected, File.ReadAllText(project));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void FolderRenameUpdatesLocalImportsOnly()
    {
        var root = TempDirectory();
        try
        {
            var folder = Directory.CreateDirectory(Path.Combine(root, "Build")).FullName;
            var project = Path.Combine(root, "App.vbproj");
            const string original = """
                <Project>
                  <Import Project="Build/Local.props" />
                  <Import Project="Build/Sdk.props" Sdk="External.Sdk" />
                  <ImportGroup>
                    <Import Project='Build\Local.targets' Condition=' Exists( &quot;Build\Local.targets&quot; ) ' />
                    <Import Project='$(SharedRoot)/Build/Shared.targets' />
                    <Import Project='$(OtherTargets)' Condition="Exists('Build/Local.targets') And Exists('Other.targets')" />
                    <Import Project='$(OtherTargets)' Condition="!exists('Build/First.props') Or (Exists('Build/Second.props') And Exists('$(Root)/Build/Third.props'))" />
                    <Import Project='$(OtherTargets)' Condition="&quot;Exists('Build/AsText.props')&quot; == 'text'" />
                  </ImportGroup>
                  <Target Name="AfterBuild">
                    <CustomTask Project="Build/Local.props" />
                  </Target>
                </Project>
                """;
            File.WriteAllText(project, original);

            ExplorerFileOperations.RelocateProjectDirectory(folder, root, "Infrastructure");

            var expected = original
                .Replace("<Import Project=\"Build/Local.props\"", "<Import Project=\"Infrastructure/Local.props\"", StringComparison.Ordinal)
                .Replace("Project='Build\\Local.targets'", "Project='Infrastructure\\Local.targets'", StringComparison.Ordinal)
                .Replace("&quot;Build\\Local.targets&quot;", "&quot;Infrastructure\\Local.targets&quot;", StringComparison.Ordinal)
                .Replace("Exists('Build/Local.targets')", "Exists('Infrastructure/Local.targets')", StringComparison.Ordinal)
                .Replace("exists('Build/First.props')", "exists('Infrastructure/First.props')", StringComparison.Ordinal)
                .Replace("Exists('Build/Second.props')", "Exists('Infrastructure/Second.props')", StringComparison.Ordinal);
            Assert.Equal(expected, File.ReadAllText(project));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void FolderRenameUpdatesLinksInAllProjects()
    {
        var root = TempDirectory();
        try
        {
            var folder = Directory.CreateDirectory(Path.Combine(root, "Forms")).FullName;
            var sibling = Directory.CreateDirectory(Path.Combine(root, "Other")).FullName;
            var owner = Path.Combine(root, "App.vbproj");
            var consumer = Path.Combine(sibling, "Other.vbproj");
            File.WriteAllText(owner, "<Project><ItemGroup><Compile Include='Forms/Form.vb'/></ItemGroup></Project>");
            File.WriteAllText(consumer, """
                <Project><ItemGroup><Compile Include='../Forms/Form.vb' Link='Linked/Form.vb'/></ItemGroup></Project>
                """);
            File.WriteAllText(Path.Combine(folder, "Form.vb"), "Public Class Form");

            var renamed = ExplorerFileOperations.RelocateProjectDirectory(folder, root, "Screens", [owner, consumer]);

            Assert.True(File.Exists(Path.Combine(renamed, "Form.vb")));
            Assert.Contains("Include='Screens/Form.vb'", File.ReadAllText(owner));
            Assert.Contains("Include='../Screens/Form.vb' Link='Linked/Form.vb'", File.ReadAllText(consumer));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void FolderRenameRollsBackTheFirstProjectWhenTheSecondProjectIsReadOnly()
    {
        var root = TempDirectory();
        var folder = Directory.CreateDirectory(Path.Combine(root, "Forms")).FullName;
        var first = Path.Combine(root, "App.vbproj");
        var second = Path.Combine(root, "Other.vbproj");
        const string text = "<Project><ItemGroup><Compile Include='Forms/Form.vb'/></ItemGroup></Project>";
        File.WriteAllText(first, text);
        File.WriteAllText(second, text);
        var originalBytes = File.ReadAllBytes(first);
        var originalAttributes = File.GetAttributes(second);
        File.SetAttributes(second, originalAttributes | FileAttributes.ReadOnly);
        try
        {
            Assert.Throws<UnauthorizedAccessException>(() =>
                ExplorerFileOperations.RelocateProjectDirectory(folder, root, "Screens", [first, second]));

            Assert.Equal(originalBytes, File.ReadAllBytes(first));
            Assert.Equal(originalBytes, File.ReadAllBytes(second));
            Assert.True(Directory.Exists(folder));
            Assert.False(Directory.Exists(Path.Combine(root, "Screens")));
            Assert.Equal(3, Directory.GetFileSystemEntries(root).Length);
        }
        finally
        {
            File.SetAttributes(second, originalAttributes);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void SharedFormRenameRollsBackItsCompanionsWhenAProjectIsReadOnly()
    {
        var root = TempDirectory();
        var first = Path.Combine(root, "App.vbproj");
        var second = Path.Combine(root, "Other.vbproj");
        const string text = "<Project><ItemGroup><Compile Include='Form.vb'/></ItemGroup></Project>";
        File.WriteAllText(first, text);
        File.WriteAllText(second, text);
        var originalBytes = File.ReadAllBytes(first);
        var names = new[] { "Form.vb", "Form.Designer.vb", "Form.resx" };
        foreach (var name in names)
            File.WriteAllText(Path.Combine(root, name), name);
        var originalAttributes = File.GetAttributes(second);
        File.SetAttributes(second, originalAttributes | FileAttributes.ReadOnly);
        try
        {
            Assert.Throws<UnauthorizedAccessException>(() =>
                ExplorerFileOperations.RelocateFile(Path.Combine(root, "Form.vb"), root, "MainForm.vb",
                    updateProjectItems: true, projects: [first, second]));

            Assert.Equal(originalBytes, File.ReadAllBytes(first));
            Assert.Equal(originalBytes, File.ReadAllBytes(second));
            foreach (var name in names)
                Assert.Equal(name, File.ReadAllText(Path.Combine(root, name)));
            Assert.Equal(5, Directory.GetFileSystemEntries(root).Length);
        }
        finally
        {
            File.SetAttributes(second, originalAttributes);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void MovingAProjectFolderUpdatesBothSolutionFormats()
    {
        var root = TempDirectory();
        try
        {
            foreach (var extension in new[] { ".sln", ".slnx" })
            {
                var location = Directory.CreateDirectory(Path.Combine(root, extension.TrimStart('.'))).FullName;
                var source = Directory.CreateDirectory(Path.Combine(location, "Old")).FullName;
                var project = Path.Combine(source, "App.vbproj");
                var solution = Path.Combine(location, "Test" + extension);
                File.WriteAllText(project, "<Project />");
                var original = extension == ".sln"
                    ? """
                      Microsoft Visual Studio Solution File, Format Version 12.00
                      Project("{F184B08F-C81C-45F6-A57F-5ABD9991F28F}") = "App", "Old\App.vbproj", "{00000000-0000-0000-0000-000000000001}"
                      EndProject
                      Global
                      EndGlobal
                      """
                    : """
                      <Solution>
                        <!-- <Project Path="Old/App.vbproj" /> -->
                        <Folder Name="/Apps/"><Project Path='Old/App.vbproj' /></Folder>
                      </Solution>
                      """;
                File.WriteAllText(solution, original);

                var destination = ExplorerFileOperations.RelocateProjectDirectory(source, location, "New",
                    [project], solutionPath: solution);

                var expected = original.Replace(extension == ".sln" ? "\"Old\\App.vbproj\"" : "'Old/App.vbproj'",
                    extension == ".sln" ? "\"New\\App.vbproj\"" : "'New/App.vbproj'", StringComparison.Ordinal);
                Assert.Equal(expected, File.ReadAllText(solution));
                Assert.True(File.Exists(Path.Combine(destination, "App.vbproj")));
                Assert.False(Directory.Exists(source));
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ReadOnlySolutionRollsBackAMovedProjectFolder()
    {
        var root = TempDirectory();
        var folder = Directory.CreateDirectory(Path.Combine(root, "Old")).FullName;
        var project = Path.Combine(folder, "App.vbproj");
        var solution = Path.Combine(root, "Test.slnx");
        File.WriteAllText(project, "<Project />");
        File.WriteAllText(solution, "<Solution><Project Path='Old/App.vbproj'/></Solution>");
        var original = File.ReadAllBytes(solution);
        var attributes = File.GetAttributes(solution);
        File.SetAttributes(solution, attributes | FileAttributes.ReadOnly);
        try
        {
            Assert.Throws<UnauthorizedAccessException>(() =>
                ExplorerFileOperations.RelocateProjectDirectory(folder, root, "New", [project], solutionPath: solution));

            Assert.Equal(original, File.ReadAllBytes(solution));
            Assert.True(File.Exists(project));
            Assert.False(Directory.Exists(Path.Combine(root, "New")));
            Assert.Equal(2, Directory.GetFileSystemEntries(root).Length);
        }
        finally
        {
            File.SetAttributes(solution, attributes);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void MovingAProjectDeeperRebasesItsExternalReferences()
    {
        var root = TempDirectory();
        try
        {
            var source = Directory.CreateDirectory(Path.Combine(root, "Old")).FullName;
            var destination = Directory.CreateDirectory(Path.Combine(root, "Container")).FullName;
            var project = Path.Combine(source, "App.vbproj");
            var solution = Path.Combine(root, "Test.slnx");
            const string original = """
                <Project>
                  <Import Project="../Build/Shared.props" Condition="'$(Configuration)' == 'Debug' And Exists('../Build/Shared.props')"/>
                  <ItemGroup>
                    <ProjectReference Include="..\Lib\Lib.vbproj"/>
                    <Reference Include="Prebuilt">
                      <HintPath Condition="'$(Configuration)' == 'Debug'">  ../Libraries/Prebuilt.dll  </HintPath>
                      <HintPath Condition="'$(Configuration)' == 'Release'">$(LibraryRoot)/Prebuilt.dll</HintPath>
                    </Reference>
                    <Compile Include="Views/**/*.vb"/>
                    <Compile Include="../Common/Shared.vb" Link="Shared.vb"/>
                  </ItemGroup>
                </Project>
                """;
            File.WriteAllText(project, original);
            File.WriteAllText(solution, "<Solution><Project Path='Old/App.vbproj'/></Solution>");

            var moved = ExplorerFileOperations.RelocateProjectDirectory(source, destination, "New",
                [project], solutionPath: solution);

            var expected = original.Replace("../Build/", "../../Build/", StringComparison.Ordinal)
                .Replace("..\\Lib\\", "..\\..\\Lib\\", StringComparison.Ordinal)
                .Replace("../Libraries/", "../../Libraries/", StringComparison.Ordinal)
                .Replace("../Common/", "../../Common/", StringComparison.Ordinal);
            Assert.Equal(expected, File.ReadAllText(Path.Combine(moved, "App.vbproj")));
            Assert.Contains("Path='Container/New/App.vbproj'", File.ReadAllText(solution));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void MovingAFormPreservesAnAbsoluteProjectItem()
    {
        var root = TempDirectory();
        try
        {
            var project = Path.Combine(root, "App.vbproj");
            var form = Path.Combine(root, "Form1.vb");
            var destination = Directory.CreateDirectory(Path.Combine(root, "Forms")).FullName;
            var newForm = Path.Combine(destination, "MainForm.vb");
            const string projectText = """
                <Project>
                  <ItemGroup>
                    <Compile Include="FORM_PATH">
                      <Link>Linked\Form1.vb</Link>
                    </Compile>
                  </ItemGroup>
                </Project>
                """;
            File.WriteAllText(project, projectText.Replace("FORM_PATH", form, StringComparison.Ordinal));
            File.WriteAllText(form, "Public Class Form1");

            ExplorerFileOperations.RelocateFile(form, destination, "MainForm.vb", updateProjectItems: true);

            Assert.Equal(projectText.Replace("FORM_PATH", newForm, StringComparison.Ordinal), File.ReadAllText(project));
            Assert.True(File.Exists(newForm));
            Assert.False(File.Exists(form));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ProjectRenameRewritesOnlyTheLiteralMemberOfAnItemList()
    {
        var root = TempDirectory();
        try
        {
            var project = Path.Combine(root, "App.vbproj");
            var form = Path.Combine(root, "Old;Name.vb");
            const string projectText = """
                <Project>
                  <ItemGroup>
                    <Compile Include="Other.vb; Old%3BName.vb ; **/*.vb; @(Items->'prefix;Old%3BName.vb;suffix')" />
                  </ItemGroup>
                </Project>
                """;
            File.WriteAllText(project, projectText);
            File.WriteAllText(form, "Public Class Entry");

            ExplorerFileOperations.RelocateFile(form, root, "New;Name.vb", updateProjectItems: true);

            var expected = projectText.Replace("; Old%3BName.vb ;", "; New%3BName.vb ;", StringComparison.Ordinal);
            Assert.Equal(expected, File.ReadAllText(project));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void RenameKeepsDependentUponForAnUnrelatedFormInAnotherFolder()
    {
        var root = TempDirectory();
        try
        {
            var first = Directory.CreateDirectory(Path.Combine(root, "First")).FullName;
            var second = Directory.CreateDirectory(Path.Combine(root, "Second")).FullName;
            var project = Path.Combine(root, "App.vbproj");
            const string projectText = """
                <Project>
                  <ItemGroup>
                    <Compile Update="./First/../First/Form1.Designer.vb">
                      <DependentUpon>Form1.vb</DependentUpon>
                    </Compile>
                    <Compile Update="Second/Form1.Designer.vb">
                      <DependentUpon>Form1.vb</DependentUpon>
                    </Compile>
                  </ItemGroup>
                </Project>
                """;
            File.WriteAllText(project, projectText);
            foreach (var folder in new[] { first, second })
            {
                File.WriteAllText(Path.Combine(folder, "Form1.vb"), "Public Class Form1");
                File.WriteAllText(Path.Combine(folder, "Form1.Designer.vb"), "Partial Class Form1");
            }

            ExplorerFileOperations.RelocateFile(Path.Combine(first, "Form1.vb"), first, "MainForm.vb",
                updateProjectItems: true);

            var result = System.Xml.Linq.XDocument.Load(project).Descendants("Compile")
                .ToDictionary(item => (string)item.Attribute("Update")!, item => item.Element("DependentUpon")?.Value);
            Assert.Equal("MainForm.vb", result["./First/../First/MainForm.Designer.vb"]);
            Assert.Equal("Form1.vb", result["Second/Form1.Designer.vb"]);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void RenameFileWithNoCompanionsMovesOnlyTheOneFile()
    {
        var root = TempDirectory();
        var path = Path.Combine(root, "Module1.vb");
        File.WriteAllText(path, "Module Module1\nEnd Module\n");

        var moves = ExplorerFileOperations.RenameFile(path, "Renamed.vb");

        var move = Assert.Single(moves);
        Assert.Equal(path, move.OldPath);
        Assert.Equal(Path.Combine(root, "Renamed.vb"), move.NewPath);
    }
}
