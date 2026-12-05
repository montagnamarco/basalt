using System.Text;
using Basalt.Workspace;

namespace Basalt.Tests;

/// <summary>
/// The plain-filesystem half of Visual Studio parity for "Project resource file": finding the
/// .vbproj a form belongs to, listing My Project\Resources.resx, and importing a new file the
/// way VbMyResourcesResXFileCodeGenerator would. No Avalonia: <see cref="WinFormsImageEditorUiTests"/>
/// proves the dialog and the designer actually agree with this.
/// </summary>
public sealed class WinFormsProjectResourcesTests : IDisposable
{
    [Fact]
    public void MissingImportSourceLeavesTheProjectAndResourcesUntouched()
    {
        var project = WriteProject("App/App.vbproj", Vbproj());
        var originalProject = File.ReadAllBytes(project);
        var source = Path.Combine(Path.GetDirectoryName(project)!, "Missing.png");

        Assert.Throws<FileNotFoundException>(() => WinFormsProjectResources.Import(project, source, isIcon: false));

        Assert.Equal(originalProject, File.ReadAllBytes(project));
        Assert.Empty(Directory.GetDirectories(Path.GetDirectoryName(project)!));
    }

    private readonly string _root = Directory.CreateTempSubdirectory("basalt-project-resources-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string WriteProject(string relativePath, string content)
    {
        var path = Path.GetFullPath(relativePath, _root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private static string Vbproj(string rootNamespace = "App") => $"""
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework>
            <RootNamespace>{rootNamespace}</RootNamespace>
          </PropertyGroup>
        </Project>
        """;

    private static byte[] TinyPng { get; } = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4];

    private string WritePng(string name)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllBytes(path, TinyPng);
        return path;
    }

    // ---- FindProject -----------------------------------------------------

    [Fact]
    public void FindProjectWalksUpFromTheFormToItsVbproj()
    {
        var project = WriteProject("App/App.vbproj", Vbproj());
        var formPath = Path.Combine(_root, "App", "gui", "Form1.Designer.vb");
        Directory.CreateDirectory(Path.GetDirectoryName(formPath)!);
        File.WriteAllText(formPath, "Partial Class Form1\nEnd Class\n");

        Assert.Equal(project, WinFormsProjectResources.FindProject(formPath));
    }

    [Fact]
    public void FindProjectIsNullWhenTheNearestProjectIsACsproj()
    {
        WriteProject("App/App.csproj", "<Project />");
        var formPath = Path.Combine(_root, "App", "Form1.Designer.vb");
        File.WriteAllText(formPath, "");

        Assert.Null(WinFormsProjectResources.FindProject(formPath));
    }

    [Fact]
    public void FindProjectIsNullForABareFileNameWithNoRealFolder()
    {
        // What the headless designer tests pass for their in-memory documents: this must not
        // throw trying to enumerate an empty directory.
        Assert.Null(WinFormsProjectResources.FindProject("MainForm.Designer.vb"));
    }

    // ---- RootNamespace -----------------------------------------------------

    [Fact]
    public void RootNamespaceReadsTheProjectElementWhenPresent()
    {
        var project = WriteProject("App/App.vbproj", Vbproj("Contoso.App"));
        Assert.Equal("Contoso.App", WinFormsProjectResources.RootNamespace(project));
    }

    [Fact]
    public void RootNamespaceFallsBackToTheProjectFileNameWhenAbsent()
    {
        var project = WriteProject("App/App.vbproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);
        Assert.Equal("App", WinFormsProjectResources.RootNamespace(project));
    }

    // ---- ListEntries -----------------------------------------------------

    [Fact]
    public void ListEntriesIsEmptyWithoutAResourcesResx()
    {
        var project = WriteProject("App/App.vbproj", Vbproj());
        Assert.Empty(WinFormsProjectResources.ListEntries(project));
    }

    [Fact]
    public void ListEntriesResolvesAResXFileRefRelativeToMyProject()
    {
        var project = WriteProject("App/App.vbproj", Vbproj());
        var imageDirectory = Path.Combine(_root, "App", "Resources");
        Directory.CreateDirectory(imageDirectory);
        File.WriteAllBytes(Path.Combine(imageDirectory, "Logo.png"), TinyPng);
        WriteProject("App/My Project/Resources.resx", WinFormsResourceDocumentTemplate.Empty.Replace(
            "</root>",
            "  <data name=\"Logo\" type=\"System.Resources.ResXFileRef, System.Windows.Forms\">" +
            "<value>..\\Resources\\Logo.png;System.Drawing.Bitmap, System.Drawing, Version=4.0.0.0, " +
            "Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a</value></data>\n</root>"));

        var entries = WinFormsProjectResources.ListEntries(project);
        var entry = Assert.Single(entries);
        Assert.Equal("Logo", entry.Name);
        Assert.False(entry.IsIcon);
        Assert.Equal(TinyPng, entry.Bytes);
    }

    [Fact]
    public void ListEntriesDecodesAnEmbeddedByteArrayEntryTooNotOnlyResXFileRef()
    {
        var project = WriteProject("App/App.vbproj", Vbproj());
        var (value, typeName, mimeType) = WinFormsImageResources.Encode(TinyPng, isIcon: true);
        var resources = new WinFormsResourceDocument(WinFormsResourceDocumentTemplate.Empty)
            .SetValue("EmbeddedIcon", value, typeName, mimeType);
        WriteProject("App/My Project/Resources.resx", resources);

        var entry = Assert.Single(WinFormsProjectResources.ListEntries(project));
        Assert.Equal("EmbeddedIcon", entry.Name);
        Assert.True(entry.IsIcon);
        Assert.Equal(TinyPng, entry.Bytes);
    }

    // ---- Import -----------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedPublicationRemovesOnlyEmptyDirectoriesCreatedForTheImport(bool externalFile)
    {
        var existingDirectory = Directory.CreateDirectory(Path.Combine(_root, "Existing")).FullName;
        var newDirectory = Path.Combine(existingDirectory, "Generated");
        var changedProject = WriteProject("App.vbproj", "current project");
        WinFormsResourcePublication.Output[] outputs =
        [
            new(Path.Combine(newDirectory, "Nested", "Resources.resx"), null, "generated resource"u8.ToArray()),
            new(changedProject, File.ReadAllBytes(changedProject), "generated project"u8.ToArray())
        ];

        var userFile = Path.Combine(newDirectory, "notes.txt");
        Assert.Throws<IOException>(() => WinFormsResourcePublication.Publish(outputs,
            beforeReplace: _ => throw new IOException("Project publication failed."),
            beforeRollback: _ =>
            {
                if (externalFile) File.WriteAllText(userFile, "user notes");
            }));

        Assert.True(Directory.Exists(existingDirectory));
        Assert.Equal(externalFile, Directory.Exists(newDirectory));
        if (externalFile) Assert.Equal(userFile, Assert.Single(Directory.GetFileSystemEntries(newDirectory)));
        Assert.Equal("current project", File.ReadAllText(changedProject));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RollbackLeavesALateExternalEditAtItsOriginalPath(bool existingFile)
    {
        var path = Path.Combine(_root, "Resources.resx");
        var original = existingFile ? "original"u8.ToArray() : null;
        if (original is not null) File.WriteAllBytes(path, original);
        var changedDestination = WriteProject("Changed.vbproj", "current project");
        WinFormsResourcePublication.Output[] outputs =
        [
            new(path, original, "generated resource"u8.ToArray()),
            new(changedDestination, File.ReadAllBytes(changedDestination), "generated project"u8.ToArray())
        ];
        var externalEdit = "external edit"u8.ToArray();

        var failure = Assert.ThrowsAny<IOException>(() => WinFormsResourcePublication.Publish(outputs,
            beforeReplace: destination =>
            {
                if (PathIdentity.Same(destination, changedDestination))
                    throw new IOException("Project publication failed.");
            },
            beforeRollback: destination => File.WriteAllBytes(destination, externalEdit)));

        Assert.Equal(externalEdit, File.ReadAllBytes(path));
        Assert.Empty(Directory.GetFiles(_root, "*.recovery"));
        Assert.Contains(PathIdentity.Canonical(path), failure.Message, PathIdentity.Comparison);
        if (original is not null)
        {
            var backup = Assert.Single(Directory.GetFiles(_root, "*.bak"));
            Assert.Contains(Path.GetFileName(backup), failure.Message, StringComparison.Ordinal);
            Assert.Equal(original, File.ReadAllBytes(backup));
        }
        else
        {
            Assert.Empty(Directory.GetFiles(_root, "*.bak"));
        }
    }

    [Fact]
    public void RollbackLeavesAProtectedFileAndReportsItsOriginalBackup()
    {
        var resources = WriteProject("Resources.resx", "original resource");
        var project = WriteProject("App.vbproj", "current project");
        WinFormsResourcePublication.Output[] outputs =
        [
            new(resources, File.ReadAllBytes(resources), "updated resource"u8.ToArray()),
            new(project, File.ReadAllBytes(project), "updated project"u8.ToArray())
        ];

        try
        {
            var failure = Assert.ThrowsAny<IOException>(() => WinFormsResourcePublication.Publish(outputs,
                beforeReplace: destination =>
                {
                    if (PathIdentity.Same(destination, project))
                        throw new IOException("Project publication failed.");
                },
                beforeRollback: path => File.SetAttributes(path, FileAttributes.ReadOnly)));

            Assert.Equal("updated resource", File.ReadAllText(resources));
            Assert.True((File.GetAttributes(resources) & FileAttributes.ReadOnly) != 0);
            var backup = Assert.Single(Directory.GetFiles(_root, ".basalt-resource-*.bak"));
            Assert.Contains(Path.GetFileName(backup), failure.Message, StringComparison.Ordinal);
            Assert.Equal("original resource", File.ReadAllText(backup));
            Assert.Equal("current project", File.ReadAllText(project));
        }
        finally
        {
            File.SetAttributes(resources, FileAttributes.Normal);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DesignerPublicationRequiresARecoveryRecordBeforeReplacingAFile(bool fromEditor)
    {
        var resources = WriteProject("Resources.resx", "original resource");
        var recovery = WriteProject("recovery", "a file blocks the recovery directory");
        var output = new WinFormsResourcePublication.Output(
            resources, "original resource"u8.ToArray(), "updated resource"u8.ToArray());

        if (fromEditor)
        {
            using var session = new WinFormsResourcePublication.SaveSession(recovery);
            Assert.ThrowsAny<IOException>(() => session.Publish(output));
            session.Revert();
        }
        else
        {
            Assert.ThrowsAny<IOException>(() =>
                WinFormsResourcePublication.Publish([output], recoveryDirectory: recovery));
        }

        Assert.Equal("original resource", File.ReadAllText(resources));
        Assert.Equal("a file blocks the recovery directory", File.ReadAllText(recovery));
        Assert.Empty(Directory.GetFiles(_root, ".basalt-resource-*"));
    }

    [Fact]
    public void DesignerSaveJournalReportsBackupsOnlyAfterTheWriterCloses()
    {
        var recovery = Path.Combine(_root, "recovery");
        var resources = WriteProject("Resources.resx", "original resource");
        var session = new WinFormsResourcePublication.SaveSession(recovery);
        using (session)
        {
            session.Publish(new(resources, File.ReadAllBytes(resources), "generated resource"u8.ToArray()));
            Assert.Single(Directory.GetFiles(recovery, "*.designer-save.jsonl"));
            Assert.Empty(DesignerSaveJournal.FindBackups(recovery));

            File.WriteAllText(resources, "independent edit");
            Assert.Throws<IOException>(session.Revert);
        }

        var backup = Assert.Single(DesignerSaveJournal.FindBackups(recovery));
        Assert.Equal(PathIdentity.Canonical(resources), backup.Destination);
        Assert.Equal("original resource", File.ReadAllText(backup.BackupPath!));
        Assert.Equal("independent edit", File.ReadAllText(resources));
    }

    [Fact]
    public void CompletedDesignerSaveRemovesItsJournal()
    {
        var recovery = Path.Combine(_root, "recovery");
        var resources = WriteProject("Resources.resx", "original resource");
        using (var session = new WinFormsResourcePublication.SaveSession(recovery))
            session.Publish(new(resources, File.ReadAllBytes(resources), "generated resource"u8.ToArray()));

        Assert.Empty(Directory.GetFiles(recovery));
        Assert.Empty(Directory.GetFiles(_root, ".basalt-resource-*"));
        Assert.Equal("generated resource", File.ReadAllText(resources));
    }

    [Fact]
    public void FailingResourceBatchRetainsTheOriginalProjectAndResourceBackups()
    {
        var recovery = Path.Combine(_root, "recovery");
        var resources = WriteProject("Resources.resx", "original resource");
        var designer = WriteProject("Resources.Designer.vb", "original designer");
        var project = WriteProject("App.vbproj", "original project");
        var image = Path.Combine(_root, "logo.png");
        var originals = new[] { resources, designer, project }
            .ToDictionary(PathIdentity.Canonical, File.ReadAllText, PathIdentity.Comparer);
        WinFormsResourcePublication.Output[] outputs =
        [
            new(resources, File.ReadAllBytes(resources), "generated resource"u8.ToArray()),
            new(designer, File.ReadAllBytes(designer), "generated designer"u8.ToArray()),
            new(project, File.ReadAllBytes(project), "generated project"u8.ToArray()),
            new(image, null, TinyPng)
        ];

        var backupsVisibleDuringRollback = false;
        Assert.Throws<IOException>(() => WinFormsResourcePublication.Publish(outputs,
            beforeReplace: destination =>
            {
                if (PathIdentity.Same(destination, project))
                    File.WriteAllText(image, "independent image");
            },
            beforeRollback: destination =>
            {
                backupsVisibleDuringRollback |= DesignerSaveJournal.FindBackups(recovery).Count != 0;
                File.WriteAllText(destination, "independent edit");
            },
            recoveryDirectory: recovery));

        Assert.False(backupsVisibleDuringRollback);
        var backups = DesignerSaveJournal.FindBackups(recovery);
        Assert.Equal(3, backups.Count);
        foreach (var backup in backups)
        {
            Assert.Equal(originals[backup.Destination], File.ReadAllText(backup.BackupPath!));
            Assert.Equal("independent edit", File.ReadAllText(backup.Destination));
        }
        Assert.Equal("independent image", File.ReadAllText(image));
    }

    [Fact]
    public void DesignerBackupRestorePublishesAllOriginalsAndKeepsTheCopies()
    {
        var (group, backups) = PrepareDesignerBackupGroup();

        Assert.True(DesignerSaveJournal.Restore(group));

        foreach (var backup in backups)
        {
            Assert.Equal("original", File.ReadAllText(backup.Destination));
            Assert.Equal("original", File.ReadAllText(backup.BackupPath!));
        }
        Assert.False(File.Exists(group.JournalPath));
    }

    [Fact]
    public async Task DesignerBackupRestoreChecksAlreadyRestoredFilesUnderTheGroupLock()
    {
        var (group, backups) = PrepareDesignerBackupGroup();
        var restored = backups[0].Destination;
        File.WriteAllText(restored, "original");

        using var restoreStarted = new ManualResetEventSlim();
        Task<bool>? restore = null;
        FilePublicationLock.Run(restored, () =>
        {
            restore = Task.Run(() =>
            {
                restoreStarted.Set();
                return DesignerSaveJournal.Restore(group);
            });
            Assert.True(restoreStarted.Wait(TimeSpan.FromSeconds(5)));
            // Give the restore a chance to read and publish the other files without this lock.
            ((IAsyncResult)restore).AsyncWaitHandle.WaitOne(TimeSpan.FromMilliseconds(300));
            File.WriteAllText(restored, "independent edit");
        });

        Assert.NotNull(restore);
        Assert.False(await restore.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("independent edit", File.ReadAllText(restored));
        Assert.All(backups.Skip(1), backup => Assert.Equal("published", File.ReadAllText(backup.Destination)));
        Assert.True(File.Exists(group.JournalPath));
    }

    [Fact]
    public void PublishedDesignerSaveDoesNotOfferToUndoCompletedWrites()
    {
        var (group, backups) = PrepareDesignerBackupGroup(includeCreatedFile: true);
        File.AppendAllText(group.JournalPath, "\"published\"\n");

        Assert.Empty(DesignerSaveJournal.FindGroups(Path.GetDirectoryName(group.JournalPath)!));
        Assert.False(DesignerSaveJournal.Restore(group));

        Assert.All(backups[..^1], backup => Assert.Equal("published", File.ReadAllText(backup.Destination)));
        Assert.Equal("new image", File.ReadAllText(backups[^1].Destination));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("already removed")]
    [InlineData("retired")]
    [InlineData("destination")]
    [InlineData("backup")]
    [InlineData("interrupted")]
    [InlineData("trailing record")]
    [InlineData("incomplete marker")]
    public void StartupRetiresOnlyVerifiedBackupsOfCompletedSaves(string? scenario)
    {
        var (group, backups) = PrepareDesignerBackupGroup(includeCreatedFile: true);
        var firstBackup = backups[0].BackupPath!;
        if (scenario != "interrupted")
            File.AppendAllText(group.JournalPath, scenario == "incomplete marker" ? "\"published\"" : "\"published\"\n");
        if (scenario == "trailing record") File.AppendAllText(group.JournalPath, "truncated record\n");
        if (scenario == "already removed") File.Delete(firstBackup);
        if (scenario == "retired") File.Move(firstBackup, firstBackup + ".retired");
        if (scenario == "destination") File.WriteAllText(backups[0].Destination, "external");
        if (scenario == "backup") File.WriteAllText(firstBackup, "external");

        DesignerSaveJournal.CleanPublishedBackups(Path.GetDirectoryName(group.JournalPath)!);

        var keepBackups = scenario is "destination" or "backup" or "interrupted" or "trailing record" or "incomplete marker";
        Assert.Equal(keepBackups, File.Exists(group.JournalPath));
        Assert.All(backups[..^1], backup => Assert.Equal(keepBackups, File.Exists(backup.BackupPath)));
        Assert.False(File.Exists(firstBackup + ".retired"));
        Assert.Equal(scenario == "destination" ? "external" : "published", File.ReadAllText(backups[0].Destination));
        Assert.Equal("new image", File.ReadAllText(backups[^1].Destination));
        if (scenario == "incomplete marker")
        {
            var interrupted = Assert.Single(DesignerSaveJournal.FindGroups(Path.GetDirectoryName(group.JournalPath)!));
            Assert.False(interrupted.CanRestore);
        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, false, true)]
    public void DesignerBackupRestoreChecksNewFilesBeforeChangingTheGroup(bool changed, bool alreadyRemoved, bool stageExists)
    {
        var (group, backups) = PrepareDesignerBackupGroup(includeCreatedFile: true);
        var created = backups[^1].Destination;
        if (alreadyRemoved)
            File.Delete(created);
        else if (changed)
            File.WriteAllText(created, "independent edit");
        if (stageExists)
            File.WriteAllText(backups[^1].CreationStagePath!, "new image");

        var conflict = changed || stageExists;
        Assert.Equal(!conflict, DesignerSaveJournal.Restore(group));

        foreach (var backup in backups[..^1])
            Assert.Equal(conflict ? "published" : "original", File.ReadAllText(backup.Destination));
        if (conflict)
            Assert.Equal(changed ? "independent edit" : "new image", File.ReadAllText(created));
        else
            Assert.False(File.Exists(created));
    }

    [Fact]
    public void InterruptedImageImportRegistersTheStageBeforeReplacingOtherFiles()
    {
        var (group, backups) = PrepareDesignerBackupGroup(includeCreatedFile: true);
        var image = backups[^1];
        File.Move(image.Destination, image.CreationStagePath!);
        var recovery = Path.GetDirectoryName(group.JournalPath)!;
        var project = WriteProject("Second.vbproj", "baseline");
        var destination = PathIdentity.Canonical(Path.Combine(_root, "second.png"));
        WinFormsResourcePublication.Output[] outputs =
        [
            new(project, "baseline"u8.ToArray(), "updated"u8.ToArray()),
            new(destination, null, "staged image"u8.ToArray())
        ];

        WinFormsResourcePublication.Publish(outputs, beforeReplace: _ =>
        {
            var registered = Directory.GetFiles(recovery, "*.designer-save.jsonl");
            Assert.Equal(2, registered.Length);
        }, recoveryDirectory: recovery);

        Assert.True(DesignerSaveJournal.Restore(group));
        Assert.False(File.Exists(image.CreationStagePath));
        Assert.All(backups[..^1], backup => Assert.Equal("original", File.ReadAllText(backup.Destination)));
    }

    [Fact]
    public void InterruptedImageRestorePreservesAnAlteredStageAndThePublishedFiles()
    {
        var (group, backups) = PrepareDesignerBackupGroup(includeCreatedFile: true);
        var image = backups[^1];
        File.Delete(image.Destination);
        File.WriteAllText(image.CreationStagePath!, "independent edit");

        Assert.False(DesignerSaveJournal.Restore(group));

        Assert.Equal("independent edit", File.ReadAllText(image.CreationStagePath!));
        Assert.All(backups[..^1], backup => Assert.Equal("published", File.ReadAllText(backup.Destination)));
        Assert.True(File.Exists(group.JournalPath));
    }

    [Fact]
    public void ExistingResourceStageIsRegisteredBeforeTheFirstReplacement()
    {
        var recovery = Path.Combine(_root, "recovery");
        var destination = WriteProject("Only.resx", "original");
        var output = new WinFormsResourcePublication.Output(destination, "original"u8.ToArray(), "prepared"u8.ToArray());

        WinFormsResourcePublication.Publish([output], beforeReplace: _ =>
        {
            Assert.Single(Directory.GetFiles(recovery, "*.designer-save.jsonl"));
            Assert.Single(Directory.GetFiles(_root, ".basalt-resource-*.stage"));
        }, recoveryDirectory: recovery);

        Assert.Equal("prepared", File.ReadAllText(destination));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecoveryRemovesOnlyAnUnchangedUnpublishedReplacementStage(bool altered)
    {
        var recovery = Path.Combine(_root, "recovery");
        var path = PathIdentity.Canonical(WriteProject("Only.resx", "original"));
        var artifactPrefix = Path.Combine(Path.GetDirectoryName(path)!, $".basalt-resource-{Guid.NewGuid():N}");
        var stage = artifactPrefix + ".stage";
        File.WriteAllText(stage, altered ? "external edit" : "prepared");
        var journal = new DesignerSaveJournal(recovery);
        journal.Record(new DesignerSaveJournal.Backup(path, artifactPrefix + ".bak",
            DesignerSaveJournal.Digest("original"u8.ToArray()), DesignerSaveJournal.Digest("prepared"u8.ToArray()),
            ReplacementStagePath: stage));
        journal.Close(keep: true);

        var group = Assert.Single(DesignerSaveJournal.FindGroups(recovery));
        Assert.Equal(!altered, DesignerSaveJournal.Restore(group));

        Assert.Equal("original", File.ReadAllText(path));
        Assert.Equal(altered, File.Exists(stage));
        Assert.Equal(altered, File.Exists(group.JournalPath));
    }

    [Fact]
    public void RecoveryRejectsAnArtifactThatIsAlsoARecordedDestination()
    {
        var recovery = Path.Combine(_root, "recovery");
        var original = PathIdentity.Canonical(WriteProject("Only.resx", "original"));
        var artifactPrefix = Path.Combine(Path.GetDirectoryName(original)!, $".basalt-resource-{Guid.NewGuid():N}");
        var stage = artifactPrefix + ".stage";
        File.WriteAllText(stage, "prepared");
        var originalDigest = DesignerSaveJournal.Digest("original"u8.ToArray());
        var preparedDigest = DesignerSaveJournal.Digest("prepared"u8.ToArray());
        var journal = new DesignerSaveJournal(recovery);
        journal.Record(new DesignerSaveJournal.Backup(original, artifactPrefix + ".bak", originalDigest,
            preparedDigest, ReplacementStagePath: stage));
        journal.Record(new DesignerSaveJournal.Backup(stage,
            Path.Combine(Path.GetDirectoryName(stage)!, $".basalt-resource-{Guid.NewGuid():N}.bak"),
            preparedDigest, originalDigest));
        journal.Close(keep: true);

        var group = Assert.Single(DesignerSaveJournal.FindGroups(recovery));
        Assert.False(DesignerSaveJournal.Restore(group));
        Assert.Equal("prepared", File.ReadAllText(stage));
    }

    [Fact]
    public void FailedRecoveryReinstatesAFileThatItAlreadyRemoved()
    {
        var image = WriteProject("logo.png", "new image");
        var project = WriteProject("App.vbproj", "published project");
        WinFormsResourcePublication.Output[] outputs =
        [
            new(image, File.ReadAllBytes(image), null),
            new(project, File.ReadAllBytes(project), "original project"u8.ToArray())
        ];

        Assert.Throws<IOException>(() => WinFormsResourcePublication.Publish(outputs, beforeReplace: path =>
        {
            if (PathIdentity.Same(path, project))
                File.WriteAllText(project, "independent edit");
        }));

        Assert.Equal("new image", File.ReadAllText(image));
        Assert.Equal("independent edit", File.ReadAllText(project));
        Assert.Empty(Directory.GetFiles(_root, ".basalt-resource-*"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void DesignerBackupRestoreRefusesTheWholeGroupWhenOneFileCannotBeVerified(bool changeBackup, bool removeBackup)
    {
        var (group, backups) = PrepareDesignerBackupGroup();
        var last = backups[^1];
        var conflictPath = changeBackup ? last.BackupPath! : last.Destination;
        if (removeBackup)
            File.Delete(conflictPath);
        else
            File.WriteAllText(conflictPath, "independent edit");

        var current = Assert.Single(DesignerSaveJournal.FindGroups(Path.GetDirectoryName(group.JournalPath)!));
        Assert.False(DesignerSaveJournal.Restore(current));

        foreach (var backup in backups[..^1])
            Assert.Equal("published", File.ReadAllText(backup.Destination));
        if (!removeBackup) Assert.Equal("independent edit", File.ReadAllText(conflictPath));
        Assert.True(File.Exists(group.JournalPath));
    }

    private (DesignerSaveJournal.Group Group, DesignerSaveJournal.Backup[] Backups) PrepareDesignerBackupGroup(
        bool includeCreatedFile = false)
    {
        var recovery = Path.Combine(_root, "recovery");
        var journal = new DesignerSaveJournal(recovery);
        var names = new[] { "Resources.resx", "Resources.Designer.vb", "App.vbproj" };
        var backups = new List<DesignerSaveJournal.Backup>();
        foreach (var name in names)
        {
            var destination = WriteProject(name, "published");
            var copy = WriteProject($".basalt-resource-{Guid.NewGuid():N}.bak", "original");
            var backup = new DesignerSaveJournal.Backup(PathIdentity.Canonical(destination), PathIdentity.Canonical(copy),
                DesignerSaveJournal.Digest("original"u8.ToArray()), DesignerSaveJournal.Digest("published"u8.ToArray()));
            backups.Add(backup);
            journal.Record(backup);
        }
        if (includeCreatedFile)
        {
            var image = PathIdentity.Canonical(WriteProject("logo.png", "new image"));
            var stage = Path.Combine(Path.GetDirectoryName(image)!, $".basalt-resource-{Guid.NewGuid():N}.stage");
            var created = new DesignerSaveJournal.Backup(image, null,
                PublishedDigest: DesignerSaveJournal.Digest("new image"u8.ToArray()), CreationStagePath: stage);
            backups.Add(created);
            journal.Record(created);
        }
        journal.Close(keep: true);
        return (Assert.Single(DesignerSaveJournal.FindGroups(recovery)), backups.ToArray());
    }

    [Fact]
    public void PublicationRollsBackWhenALaterDestinationBecomesReadOnly()
    {
        var resources = WriteProject("Resources.resx", "original resource");
        var designer = WriteProject("Resources.Designer.vb", "original designer");
        WinFormsResourcePublication.Output[] outputs =
        [
            new(resources, File.ReadAllBytes(resources), "updated resource"u8.ToArray()),
            new(designer, File.ReadAllBytes(designer), "updated designer"u8.ToArray())
        ];

        try
        {
            Assert.ThrowsAny<UnauthorizedAccessException>(() => WinFormsResourcePublication.Publish(outputs,
                beforeReplace: destination =>
                {
                    if (PathIdentity.Same(destination, designer))
                        File.SetAttributes(designer, FileAttributes.ReadOnly);
                }));

            Assert.Equal("original resource", File.ReadAllText(resources));
            Assert.Equal("original designer", File.ReadAllText(designer));
            Assert.True((File.GetAttributes(designer) & FileAttributes.ReadOnly) != 0);
            Assert.Empty(Directory.GetFiles(_root, ".basalt-resource-*"));
        }
        finally
        {
            File.SetAttributes(designer, FileAttributes.Normal);
        }
    }

    [Fact]
    public void StaleProjectStopsPublicationBeforeReplacingAnyOutput()
    {
        var resources = WriteProject("Resources.resx", "original resource");
        var designer = WriteProject("Resources.Designer.vb", "original designer");
        var project = WriteProject("App.vbproj", "independent project edit");
        WinFormsResourcePublication.Output[] outputs =
        [
            new(resources, File.ReadAllBytes(resources), "updated resource"u8.ToArray()),
            new(designer, File.ReadAllBytes(designer), "updated designer"u8.ToArray()),
            new(project, "original project"u8.ToArray(), "updated project"u8.ToArray())
        ];

        var attempted = new List<string>();
        Assert.Throws<IOException>(() => WinFormsResourcePublication.Publish(outputs, beforeReplace: attempted.Add));

        Assert.Empty(attempted);
        Assert.Equal("original resource", File.ReadAllText(resources));
        Assert.Equal("original designer", File.ReadAllText(designer));
        Assert.Equal("independent project edit", File.ReadAllText(project));
        Assert.Empty(Directory.GetFiles(_root, ".basalt-resource-*"));
    }

    [Fact]
    public async Task PublicationKeepsEarlierDestinationsLockedUntilProjectRollback()
    {
        var resources = WriteProject("Resources.resx", "original resource");
        var designer = WriteProject("Resources.Designer.vb", "original designer");
        var project = WriteProject("App.vbproj", "original project");
        WinFormsResourcePublication.Output[] outputs =
        [
            new(resources, File.ReadAllBytes(resources), "updated resource"u8.ToArray()),
            new(designer, File.ReadAllBytes(designer), "updated designer"u8.ToArray()),
            new(project, File.ReadAllBytes(project), "updated project"u8.ToArray())
        ];

        using var writerStarted = new ManualResetEventSlim();
        using var writerAcquiredLock = new ManualResetEventSlim();
        Task? writer = null;
        string? textSeenByWriter = null;
        var started = false;
        var enteredDuringPublication = false;
        Assert.Throws<IOException>(() => WinFormsResourcePublication.Publish(outputs, beforeReplace: destination =>
        {
            if (!PathIdentity.Same(destination, project)) return;

            writer = Task.Run(() =>
            {
                writerStarted.Set();
                FilePublicationLock.Run(PathIdentity.Canonical(resources), () =>
                {
                    writerAcquiredLock.Set();
                    textSeenByWriter = File.ReadAllText(resources);
                    File.WriteAllText(resources, "independent edit");
                });
            });
            started = writerStarted.Wait(TimeSpan.FromSeconds(5));
            enteredDuringPublication = started && writerAcquiredLock.Wait(TimeSpan.FromMilliseconds(300));
            throw new IOException("Project publication failed.");
        }));

        Assert.NotNull(writer);
        await writer.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(started);
        Assert.False(enteredDuringPublication);
        Assert.Equal("original resource", textSeenByWriter);
        Assert.Equal("independent edit", File.ReadAllText(resources));
        Assert.Equal("original designer", File.ReadAllText(designer));
        Assert.Equal("original project", File.ReadAllText(project));
        Assert.Empty(Directory.GetFiles(_root, ".basalt-resource-*"));
    }

    [Fact]
    public void ReplacementStagesPrivatelyAndRetainsPermissionsChangedBeforePublication()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Unix file modes require Unix.");
            return;
        }

        var path = WriteProject("Resources.resx", "original resource");
        const UnixFileMode privateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        const UnixFileMode sharedMode = privateMode | UnixFileMode.GroupRead;
        File.SetUnixFileMode(path, sharedMode);
        WinFormsResourcePublication.Output[] outputs =
        [
            new(path, File.ReadAllBytes(path), "updated resource"u8.ToArray())
        ];

        WinFormsResourcePublication.Publish(outputs, beforeReplace: _ =>
        {
            if (OperatingSystem.IsWindows()) return;

            var stagedPath = Assert.Single(Directory.GetFiles(_root, ".basalt-resource-*.stage"));
            Assert.Equal(privateMode, File.GetUnixFileMode(stagedPath));
            File.SetUnixFileMode(path, privateMode);
        });

        Assert.Equal(privateMode, File.GetUnixFileMode(path));
        Assert.Equal("updated resource", File.ReadAllText(path));
    }

    [Fact]
    public void PublicationLeavesAnExternallyEditedResourceInPlace()
    {
        var resx = WriteProject("App/My Project/Resources.resx", "original resource");
        var designer = Path.Combine(Path.GetDirectoryName(resx)!, "Resources.Designer.vb");
        WinFormsResourcePublication.Output[] outputs =
        [
            new(designer, null, "generated designer"u8.ToArray()),
            new(resx, File.ReadAllBytes(resx), "generated resource"u8.ToArray())
        ];
        var externalEdit = "external edit"u8.ToArray();
        var rollbackPaths = new List<string>();

        Assert.Throws<IOException>(() => WinFormsResourcePublication.Publish(outputs,
            beforeReplace: destination => File.WriteAllBytes(destination, externalEdit),
            beforeRollback: rollbackPaths.Add));

        Assert.True(PathIdentity.Same(designer, Assert.Single(rollbackPaths)));
        Assert.Equal(externalEdit, File.ReadAllBytes(resx));
        Assert.False(File.Exists(designer));
        Assert.Equal(resx, Assert.Single(Directory.GetFiles(Path.GetDirectoryName(resx)!)));
    }

    [Fact]
    public void DestinationFailureRestoresExistingFilesAndRemovesNewMetadata()
    {
        var project = WriteProject("App/App.vbproj", Vbproj());
        var originalProject = File.ReadAllBytes(project);
        var resx = WriteProject("App/My Project/Resources.resx", WinFormsResourceDocumentTemplate.Empty);
        var originalResx = File.ReadAllBytes(resx);
        var designer = WinFormsProjectResources.ResourcesDesignerVbPath(project);
        var occupiedTarget = Path.Combine(Path.GetDirectoryName(project)!, "Resources", "logo.png");
        Directory.CreateDirectory(occupiedTarget);

        var error = Record.Exception(() => WinFormsProjectResources.Import(project, WritePng("logo.png"), isIcon: false));
        Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());

        Assert.Equal(originalProject, File.ReadAllBytes(project));
        Assert.Equal(originalResx, File.ReadAllBytes(resx));
        Assert.False(File.Exists(designer));
        Assert.Empty(Directory.GetFileSystemEntries(occupiedTarget));
        Assert.Equal(resx, Assert.Single(Directory.GetFiles(Path.GetDirectoryName(resx)!)));
    }

    [Fact]
    public void ImportPreservesEncodingAndLineEndingsOfExistingVisualStudioFiles()
    {
        var originalProject = Vbproj("Contoso.App");
        var project = WriteProject("App/App.vbproj", originalProject);
        WinFormsProjectResources.Import(project, WritePng("first.png"), isIcon: false);
        var resx = WinFormsProjectResources.ResourcesResxPath(project);
        var designer = WinFormsProjectResources.ResourcesDesignerVbPath(project);
        var files = new (string Path, string Text, Encoding Encoding)[]
        {
            (project, originalProject, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true)),
            (resx, File.ReadAllText(resx), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true)),
            (designer, File.ReadAllText(designer), Encoding.Unicode)
        };
        foreach (var file in files)
            File.WriteAllText(file.Path, file.Text.ReplaceLineEndings("\r\n"), file.Encoding);

        WinFormsProjectResources.Import(project, WritePng("second.png"), isIcon: false);

        foreach (var file in files)
        {
            Assert.True(File.ReadAllBytes(file.Path).AsSpan().StartsWith(file.Encoding.Preamble), file.Path);
            var text = File.ReadAllText(file.Path);
            Assert.Equal(text.ReplaceLineEndings("\r\n"), text);
        }
        Assert.Contains("name=\"second\"", File.ReadAllText(resx), StringComparison.Ordinal);
    }

    [Fact]
    public void ImportCreatesResourcesResxDesignerVbAndTheProjectItemsWhenNoneExistYet()
    {
        var project = WriteProject("App/App.vbproj", Vbproj("Contoso.App"));
        var png = WritePng("logo.png");

        var entry = WinFormsProjectResources.Import(project, png, isIcon: false);

        Assert.Equal("logo", entry.Name);
        Assert.False(entry.IsIcon);
        Assert.Equal(TinyPng, entry.Bytes);

        var resxPath = WinFormsProjectResources.ResourcesResxPath(project);
        var designerPath = WinFormsProjectResources.ResourcesDesignerVbPath(project);
        Assert.True(File.Exists(resxPath));
        Assert.True(File.Exists(designerPath));

        var resxText = File.ReadAllText(resxPath);
        Assert.Contains(
            "<data name=\"logo\" type=\"System.Resources.ResXFileRef, System.Windows.Forms\">" +
            "<value>..\\Resources\\logo.png;System.Drawing.Bitmap, System.Drawing, Version=4.0.0.0, " +
            "Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a</value></data>", resxText, StringComparison.Ordinal);
        Assert.DoesNotContain("xml:space", resxText.Substring(resxText.IndexOf("name=\"logo\"", StringComparison.Ordinal)));

        var designerText = File.ReadAllText(designerPath);
        Assert.Contains("Namespace My.Resources", designerText, StringComparison.Ordinal);
        Assert.Contains("Friend Module Resources", designerText, StringComparison.Ordinal);
        Assert.Contains(
            "New Global.System.Resources.ResourceManager(\"Contoso.App.Resources\", GetType(Resources).Assembly)",
            designerText, StringComparison.Ordinal);
        Assert.Contains("Friend ReadOnly Property logo() As System.Drawing.Bitmap", designerText, StringComparison.Ordinal);
        Assert.Contains(
            "Return CType(ResourceManager.GetObject(\"logo\", resourceCulture), System.Drawing.Bitmap)",
            designerText, StringComparison.Ordinal);

        var copied = Path.Combine(WinFormsProjectResources.ImportedFilesDirectory(project), "logo.png");
        Assert.True(File.Exists(copied));
        Assert.Equal(TinyPng, File.ReadAllBytes(copied));

        var projectText = File.ReadAllText(project);
        Assert.Contains("VbMyResourcesResXFileCodeGenerator", projectText, StringComparison.Ordinal);
        Assert.Contains("CustomToolNamespace>My.Resources<", projectText, StringComparison.Ordinal);
        Assert.Contains("DependentUpon>Resources.resx<", projectText, StringComparison.Ordinal);
    }

    [Fact]
    public void ImportOfAnIconWritesTheIconType()
    {
        var project = WriteProject("App/App.vbproj", Vbproj());
        var icon = Path.Combine(_root, "spinner.ico");
        File.WriteAllBytes(icon, TinyPng);

        var entry = WinFormsProjectResources.Import(project, icon, isIcon: true);

        Assert.True(entry.IsIcon);
        var designerText = File.ReadAllText(WinFormsProjectResources.ResourcesDesignerVbPath(project));
        Assert.Contains("Friend ReadOnly Property spinner() As System.Drawing.Icon", designerText, StringComparison.Ordinal);
        var resxText = File.ReadAllText(WinFormsProjectResources.ResourcesResxPath(project));
        Assert.Contains("System.Drawing.Icon, System.Drawing, Version=4.0.0.0", resxText, StringComparison.Ordinal);
    }

    [Fact]
    public void ImportingTwoFilesWithTheSameNameGetsAUniqueSecondNameAndKeepsTheFirstEntryIntact()
    {
        var project = WriteProject("App/App.vbproj", Vbproj());
        var first = WritePng("icon.png");
        var secondSource = Path.Combine(_root, "nested", "icon.png");
        Directory.CreateDirectory(Path.GetDirectoryName(secondSource)!);
        File.WriteAllBytes(secondSource, TinyPng);

        var firstEntry = WinFormsProjectResources.Import(project, first, isIcon: false);
        var resxAfterFirst = File.ReadAllText(WinFormsProjectResources.ResourcesResxPath(project));

        var secondEntry = WinFormsProjectResources.Import(project, secondSource, isIcon: false);

        Assert.Equal("icon", firstEntry.Name);
        Assert.NotEqual(firstEntry.Name, secondEntry.Name);
        Assert.StartsWith("icon", secondEntry.Name, StringComparison.Ordinal);

        var resxAfterSecond = File.ReadAllText(WinFormsProjectResources.ResourcesResxPath(project));
        Assert.Contains(resxAfterFirst.Replace("</root>", ""), resxAfterSecond, StringComparison.Ordinal);

        var entries = WinFormsProjectResources.ListEntries(project);
        Assert.Equal(2, entries.Count);
    }

    [Fact]
    public void ImportTwiceDoesNotDuplicateTheProjectItemGroup()
    {
        var project = WriteProject("App/App.vbproj", Vbproj());
        WinFormsProjectResources.Import(project, WritePng("a.png"), isIcon: false);
        WinFormsProjectResources.Import(project, WritePng("b.png"), isIcon: false);

        var projectText = File.ReadAllText(project);
        var occurrences = projectText.Split("VbMyResourcesResXFileCodeGenerator").Length - 1;
        Assert.Equal(1, occurrences);
    }

    // ---- RootNamespace: explicit empty vs. absent -----------------------------------------

    [Fact]
    public void RootNamespaceIsEmptyWhenTheElementIsPresentButExplicitlyEmpty()
    {
        // <RootNamespace></RootNamespace> is a deliberate "no root namespace" in Visual
        // Basic (see VbProjectFile.SetPropertyAllowingEmpty), not the same as the element
        // being absent, which falls back to the project's file name instead.
        var project = WriteProject("App/App.vbproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <RootNamespace></RootNamespace>
              </PropertyGroup>
            </Project>
            """);
        Assert.Equal("", WinFormsProjectResources.RootNamespace(project));
    }

    // ---- Import: name collisions with VB reserved words and generated members -------------

    [Fact]
    public void ImportEscapesAFileNameThatIsAVbReservedWord()
    {
        var project = WriteProject("App/App.vbproj", Vbproj());
        var png = WritePng("End.png");

        var entry = WinFormsProjectResources.Import(project, png, isIcon: false);

        // "End" does not compile as "Friend ReadOnly Property End() As ...": Visual Studio's
        // StronglyTypedResourceBuilder prefixes an underscore for exactly this reason.
        Assert.Equal("_End", entry.Name);
        var designerText = File.ReadAllText(WinFormsProjectResources.ResourcesDesignerVbPath(project));
        Assert.Contains("Friend ReadOnly Property _End() As System.Drawing.Bitmap", designerText, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ResourceManager")]
    [InlineData("Culture")]
    public void ImportEscapesAFileNameThatCollidesWithAnAlreadyGeneratedMember(string reservedMemberName)
    {
        // ResourceManager and Culture are never resx entries, so they are not already in
        // existingNames the way a second "logo" import would be; they still have to be
        // avoided, or the generated module would declare the property twice.
        var project = WriteProject("App/App.vbproj", Vbproj());
        var png = WritePng(reservedMemberName + ".png");

        var entry = WinFormsProjectResources.Import(project, png, isIcon: false);

        Assert.Equal("_" + reservedMemberName, entry.Name);
    }

    // ---- Import: tolerant of real Visual Studio formatting --------------------------------

    /// <summary>
    /// A real Visual Studio-authored Resources.Designer.vb and Resources.resx, reformatted
    /// with CRLF line endings and tabs instead of VS's own four spaces: the full generated
    /// header comment, attributes and ResourceManager/Culture members are all here, the same
    /// shape as <c>Fixtures/VisualStudio/formatting-utility/vb/Resources.Designer.vb</c>, not
    /// a trimmed-down stand-in for it.
    /// </summary>
    private static string TabIndentedDesignerVb(string rootNamespace) => string.Join("\r\n",
    [
        "'------------------------------------------------------------------------------",
        "' <auto-generated>",
        "'     This code was generated by a tool.",
        "'     Runtime Version:4.0.30319.1",
        "'",
        "'     Changes to this file may cause incorrect behavior and will be lost if",
        "'     the code is regenerated.",
        "' </auto-generated>",
        "'------------------------------------------------------------------------------",
        "",
        "Option Strict On",
        "Option Explicit On",
        "",
        "Imports System",
        "",
        "Namespace My.Resources",
        "",
        "\t'This class was auto-generated by the StronglyTypedResourceBuilder",
        "\t'class via a tool like ResGen or Visual Studio.",
        "\t'To add or remove a member, edit your .ResX file then rerun ResGen",
        "\t'with the /str option, or rebuild your VS project.",
        "\t'''<summary>",
        "\t'''  A strongly-typed resource class, for looking up localized strings, etc.",
        "\t'''</summary>",
        "\t<Global.System.CodeDom.Compiler.GeneratedCodeAttribute(\"System.Resources.Tools.StronglyTypedResourceBuilder\", \"4.0.0.0\"),  _",
        "\t Global.System.Diagnostics.DebuggerNonUserCodeAttribute(),  _",
        "\t Global.System.Runtime.CompilerServices.CompilerGeneratedAttribute(),  _",
        "\t Global.Microsoft.VisualBasic.HideModuleNameAttribute()>  _",
        "\tFriend Module Resources",
        "",
        "\t\tPrivate resourceMan As Global.System.Resources.ResourceManager",
        "",
        "\t\tPrivate resourceCulture As Global.System.Globalization.CultureInfo",
        "",
        "\t\t'''<summary>",
        "\t\t'''  Returns the cached ResourceManager instance used by this class.",
        "\t\t'''</summary>",
        "\t\t<Global.System.ComponentModel.EditorBrowsableAttribute(Global.System.ComponentModel.EditorBrowsableState.Advanced)>  _",
        "\t\tFriend ReadOnly Property ResourceManager() As Global.System.Resources.ResourceManager",
        "\t\t\tGet",
        "\t\t\t\tIf Object.ReferenceEquals(resourceMan, Nothing) Then",
        $"\t\t\t\t\tDim temp As Global.System.Resources.ResourceManager = New Global.System.Resources.ResourceManager(\"{rootNamespace}.Resources\", GetType(Resources).Assembly)",
        "\t\t\t\t\tresourceMan = temp",
        "\t\t\t\tEnd If",
        "\t\t\t\tReturn resourceMan",
        "\t\t\tEnd Get",
        "\t\tEnd Property",
        "",
        "\t\t'''<summary>",
        "\t\t'''  Overrides the current thread's CurrentUICulture property for all",
        "\t\t'''  resource lookups using this strongly typed resource class.",
        "\t\t'''</summary>",
        "\t\t<Global.System.ComponentModel.EditorBrowsableAttribute(Global.System.ComponentModel.EditorBrowsableState.Advanced)>  _",
        "\t\tFriend Property Culture() As Global.System.Globalization.CultureInfo",
        "\t\t\tGet",
        "\t\t\t\tReturn resourceCulture",
        "\t\t\tEnd Get",
        "\t\t\tSet",
        "\t\t\t\tresourceCulture = value",
        "\t\t\tEnd Set",
        "\t\tEnd Property",
        "\tEnd Module",
        "End Namespace",
        "",
    ]);

    [Fact]
    public void ImportEditsARealisticVisualStudioAuthoredDesignerVbIndentedWithTabsAndCrlf()
    {
        var project = WriteProject("App/App.vbproj", Vbproj("Contoso.App"));
        WriteProject("App/My Project/Resources.Designer.vb", TabIndentedDesignerVb("Contoso.App"));
        var png = WritePng("logo.png");

        var entry = WinFormsProjectResources.Import(project, png, isIcon: false);

        Assert.Equal("logo", entry.Name);
        var designerText = File.ReadAllText(WinFormsProjectResources.ResourcesDesignerVbPath(project));
        Assert.Contains("Friend ReadOnly Property logo() As System.Drawing.Bitmap", designerText, StringComparison.Ordinal);
        Assert.Contains(
            "Return CType(ResourceManager.GetObject(\"logo\", resourceCulture), System.Drawing.Bitmap)",
            designerText, StringComparison.Ordinal);
        // The new property is inserted inside the module, not appended after it.
        Assert.True(designerText.IndexOf("Friend ReadOnly Property logo()", StringComparison.Ordinal)
            < designerText.LastIndexOf("End Module", StringComparison.Ordinal));
        // The new property's own indentation matches its tab-indented neighbours, rather
        // than the four spaces this would have hard-coded before this fix.
        Assert.Contains("\t\tFriend ReadOnly Property logo()", designerText, StringComparison.Ordinal);
        // Still compiles as the same module: every pre-existing member survives untouched.
        Assert.Contains("\t\tFriend Property Culture() As Global.System.Globalization.CultureInfo", designerText, StringComparison.Ordinal);
    }

    // ---- Import: a malformed Resources.Designer.vb is rejected, changing nothing ----------

    [Fact]
    public void ImportThrowsAndChangesNothingWhenDesignerVbHasNoClosingEndModule()
    {
        var project = WriteProject("App/App.vbproj", Vbproj("Contoso.App"));
        const string malformedDesigner = """
            Namespace My.Resources
                Friend Module Resources
                    ' Hand-edited: the closing "End Module" was deleted by mistake.
            End Namespace
            """;
        var designerPath = WriteProject("App/My Project/Resources.Designer.vb", malformedDesigner);
        var png = WritePng("logo.png");

        Assert.Throws<FormatException>(() => WinFormsProjectResources.Import(project, png, isIcon: false));

        // Nothing was written: not the resx, not the copied file, not the project items,
        // and not the malformed Designer.vb itself.
        Assert.Equal(malformedDesigner, File.ReadAllText(designerPath));
        Assert.False(File.Exists(WinFormsProjectResources.ResourcesResxPath(project)));
        Assert.False(Directory.Exists(WinFormsProjectResources.ImportedFilesDirectory(project)));
        Assert.DoesNotContain("VbMyResourcesResXFileCodeGenerator", File.ReadAllText(project), StringComparison.Ordinal);
    }

    [Fact]
    public void ImportThrowsAndChangesNothingWhenResourcesResxHasTheWrongRootElement()
    {
        var project = WriteProject("App/App.vbproj", Vbproj("Contoso.App"));
        // Hand-edited into something that is no longer a resx at all, not merely
        // reformatted: well-formed XML, but not the document Import can edit.
        const string malformedResx = """
            <?xml version="1.0" encoding="utf-8"?>
            <resources>
              <data name="Old"><value>1</value></data>
            </resources>
            """;
        var resxPath = WriteProject("App/My Project/Resources.resx", malformedResx);
        var png = WritePng("logo.png");

        Assert.Throws<FormatException>(() => WinFormsProjectResources.Import(project, png, isIcon: false));

        // Nothing was written: not Resources.Designer.vb, not the copied file, not the
        // malformed resx itself, which is left exactly as it was found.
        Assert.Equal(malformedResx, File.ReadAllText(resxPath));
        Assert.False(File.Exists(WinFormsProjectResources.ResourcesDesignerVbPath(project)));
        Assert.False(Directory.Exists(WinFormsProjectResources.ImportedFilesDirectory(project)));
    }
}
