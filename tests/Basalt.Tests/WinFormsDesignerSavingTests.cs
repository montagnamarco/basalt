using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Basalt.Core.Localization;
using Basalt.Shell.Controls;
using Basalt.Shell.ViewModels;
using Basalt.Workspace;

namespace Basalt.Tests;

public class WinFormsDesignerSavingTests
{
    [AvaloniaFact]
    public async Task ChangedResourceStopsFormSaveBeforePublishingTheDesigner()
    {
        var folder = Directory.CreateTempSubdirectory("basalt-stale-form-companion-").FullName;
        try
        {
            var codePath = Path.Combine(folder, "MainForm.vb");
            var designerPath = Path.Combine(folder, "MainForm.Designer.vb");
            var resourcePath = Path.Combine(folder, "MainForm.resx");
            await File.WriteAllTextAsync(codePath, "Partial Class MainForm\nEnd Class");
            await File.WriteAllTextAsync(designerPath, WinFormsDesignerDocumentTests.Source);
            await File.WriteAllTextAsync(resourcePath, "<root />");
            var originalDesigner = await File.ReadAllBytesAsync(designerPath);
            using var host = new TestWindow();
            var model = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
            model.FormatOnSave = false;
            await model.OpenFileAsync(resourcePath);
            await model.OpenFileAsync(designerPath);
            var resource = model.OpenDocuments.Single(document => document.FilePath == resourcePath);
            var designer = model.OpenDocuments.Single(document => document.FilePath == designerPath);
            designer.Text += "\n' Form edit";
            resource.Text = "<root><data name='Text'><value>Local</value></data></root>";
            const string external = "<root><data name='Text'><value>External</value></data></root>";
            await File.WriteAllTextAsync(resourcePath, external);

            var designerPublished = false;
            designer.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(EditorDocumentViewModel.IsModified) && !designer.IsModified)
                    designerPublished = true;
            };

            var conflict = await Assert.ThrowsAsync<IOException>(() => model.SaveDocumentWithStatusAsync(designer));

            Assert.Contains(resourcePath, conflict.Message, StringComparison.Ordinal);
            Assert.False(designerPublished);
            Assert.True(designer.IsModified);
            Assert.True(resource.IsModified);
            Assert.Equal(originalDesigner, await File.ReadAllBytesAsync(designerPath));
            Assert.Equal(external, await File.ReadAllTextAsync(resourcePath));
            Assert.Empty(Directory.GetFiles(folder, ".basalt-resource-*"));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task SaveAllWaitsForAnInProgressFormSave()
    {
        var folder = Directory.CreateTempSubdirectory("basalt-overlapping-form-save-").FullName;
        try
        {
            var codePath = Path.Combine(folder, "MainForm.vb");
            var designerPath = Path.Combine(folder, "MainForm.Designer.vb");
            var resourcePath = Path.Combine(folder, "MainForm.resx");
            await File.WriteAllTextAsync(codePath, "Partial Class MainForm\nEnd Class");
            await File.WriteAllTextAsync(designerPath, WinFormsDesignerDocumentTests.Source);
            await File.WriteAllTextAsync(resourcePath, "<root />");

            using var host = new TestWindow();
            var model = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
            model.FormatOnSave = false;
            await model.OpenFileAsync(codePath);
            await model.OpenFileAsync(resourcePath);
            var code = model.OpenDocuments.Single(document => document.FilePath == codePath);
            var resource = model.OpenDocuments.Single(document => document.FilePath == resourcePath);
            code.Text += "\n' Form edit";
            resource.Text = "<root><data name='Text'><value>Edited</value></data></root>";

            Task? saveAll = null;
            code.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(EditorDocumentViewModel.IsModified) && !code.IsModified)
                    saveAll ??= model.SaveAllAsync();
            };

            await model.SaveDocumentWithStatusAsync(code);
            Assert.NotNull(saveAll);
            await saveAll;
            Assert.Equal(code.Text, await File.ReadAllTextAsync(codePath));
            Assert.Equal(resource.Text, await File.ReadAllTextAsync(resourcePath));
            Assert.False(code.IsModified);
            Assert.False(resource.IsModified);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task SavingDesignerCodeRefreshesTheVisibleFormAndKeepsItsSelection()
    {
        var folder = Directory.CreateTempSubdirectory("basalt-visible-form-code-save-");
        try
        {
            var path = Path.Combine(folder.FullName, "MainForm.Designer.vb");
            await File.WriteAllTextAsync(path, WinFormsDesignerDocumentTests.Source);
            await File.WriteAllTextAsync(Path.Combine(folder.FullName, "MainForm.vb"), "Partial Class MainForm\nEnd Class");
            using var host = new TestWindow();
            var model = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
            model.FormatOnSave = false;
            await model.OpenFileAsync(path);
            var source = Assert.IsType<EditorDocumentViewModel>(model.ActiveDocument);
            await model.OpenFileAsync(path, inDesigner: true);
            await host.SettleAsync();
            var designer = Assert.IsType<EditorDocumentViewModel>(model.ActiveDocument);
            var view = Assert.Single(host.Window.GetVisualDescendants().OfType<WinFormsDesignerView>());
            var surface = Assert.Single(view.GetVisualDescendants().OfType<WinFormsDesignSurface>());
            var session = Assert.IsType<WinFormsDesignerSession>(view.DesignerSession);
            surface.Select(session.FindControl("Button1"));

            source.Text = source.Text.Replace("Before", "Saved while visible", StringComparison.Ordinal);
            await model.SaveDocumentWithStatusAsync(source);
            Assert.Equal(source.Text, await File.ReadAllTextAsync(path));
            Assert.Equal(source.Text, designer.Text);
            await host.SettleAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (view.DesignerSession?.FindControl("Button1")?.Text != "Saved while visible"
                && !timeout.IsCancellationRequested)
                await Task.Delay(20);

            Assert.Same(designer, model.ActiveDocument);
            Assert.False(designer.IsModified);
            var rendered = Assert.Single(surface.RootForm!.Controls.Find("Button1", searchAllChildren: true));
            Assert.True(rendered.Text == "Saved while visible",
                string.Join(Environment.NewLine, view.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>()
                    .Select(label => label.Text)));
            Assert.Same(rendered, Assert.Single(surface.SelectedControls));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [AvaloniaFact]
    public Task SaveFromDesignerPersistsBothPartsOfTheForm() => SaveBothPartsAsync(saveFromDesigner: true);

    [AvaloniaFact]
    public Task SaveFromCodePersistsBothPartsOfTheForm() => SaveBothPartsAsync(saveFromDesigner: false);

    [AvaloniaTheory]
    [InlineData("MainForm.vb", false)]
    [InlineData("MainForm.Designer.vb", false)]
    [InlineData("MainForm.resx", false)]
    [InlineData("MainForm.Designer.vb", true)]
    [InlineData("MainForm.it.resx", true)]
    public async Task SaveFromAnyCompanionPersistsTheModifiedFormBuffers(string initiatingFile, bool includeCultures)
    {
        var folder = Directory.CreateTempSubdirectory("basalt-form-resource-save-").FullName;
        try
        {
            var sources = new Dictionary<string, string>
            {
                ["MainForm.vb"] = "Partial Class MainForm\nEnd Class",
                ["MainForm.Designer.vb"] = WinFormsDesignerDocumentTests.Source,
                ["MainForm.resx"] = "<root><data name='Button1.Text'><value>Before</value></data></root>",
            };
            if (includeCultures)
            {
                sources["MainForm.it.resx"] = "<root />";
                sources["MainForm.fr-FR.resx"] = "<root />";
            }
            foreach (var (name, source) in sources)
            {
                await File.WriteAllTextAsync(Path.Combine(folder, name), source);
            }
            using var host = new TestWindow();
            var vm = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
            vm.FormatOnSave = false;
            foreach (var name in sources.Keys)
            {
                await vm.OpenFileAsync(Path.Combine(folder, name));
            }
            var documents = vm.OpenDocuments.Where(document => Path.GetDirectoryName(document.FilePath) == folder).ToArray();
            Assert.Equal(sources.Count, documents.Length);
            foreach (var document in documents)
            {
                document.Text = document.FilePath.EndsWith(".resx", StringComparison.Ordinal)
                    ? new WinFormsResourceDocument(document.Text).SetString("Button1.Text", "After")
                    : document.Text + "\n' Saved together";
                Assert.True(document.IsModified);
            }
            const string backupSource = "<root><data name='Other'><value>Backup</value></data></root>";
            var backupPath = Path.Combine(folder, "MainForm.backup.resx");
            await File.WriteAllTextAsync(backupPath, backupSource);
            await vm.OpenFileAsync(backupPath);
            var backup = Assert.IsType<EditorDocumentViewModel>(vm.ActiveDocument);
            backup.Text = new WinFormsResourceDocument(backup.Text).SetString("Other", "Unsaved");
            vm.ActivateFromTabSelection(documents.Single(document => Path.GetFileName(document.FilePath) == initiatingFile));
            await vm.SaveCommand.ExecuteAsync(null);
            Assert.Equal(Localizer.Get(StringKeys.StatusSavedMany, sources.Count), vm.StatusMessage);
            foreach (var document in documents)
            {
                Assert.Equal(document.Text, await File.ReadAllTextAsync(document.FilePath));
                Assert.False(document.IsModified);
            }
            Assert.True(backup.IsModified);
            Assert.Equal(backupSource, await File.ReadAllTextAsync(backupPath));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task StandaloneResourceSaveDoesNotSaveAnUnrelatedVisualBasicBuffer()
    {
        var folder = Directory.CreateTempSubdirectory("basalt-standalone-resource-save-").FullName;
        try
        {
            var codePath = Path.Combine(folder, "Strings.vb");
            var resourcePath = Path.Combine(folder, "Strings.resx");
            const string codeSource = "Module Strings\nEnd Module";
            await File.WriteAllTextAsync(codePath, codeSource);
            await File.WriteAllTextAsync(resourcePath, "<root />");
            using var host = new TestWindow();
            var vm = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
            vm.FormatOnSave = false;
            await vm.OpenFileAsync(codePath);
            await vm.OpenFileAsync(resourcePath);
            var code = vm.OpenDocuments.Single(document => document.FilePath == codePath);
            var resource = vm.OpenDocuments.Single(document => document.FilePath == resourcePath);
            code.Text += "\n' Keep this unsaved";
            resource.Text = "<root><data name='Key'><value>Saved</value></data></root>";
            vm.ActivateFromTabSelection(resource);
            await vm.SaveCommand.ExecuteAsync(null);
            Assert.True(code.IsModified);
            Assert.Equal(codeSource, await File.ReadAllTextAsync(codePath));
            Assert.False(resource.IsModified);
            Assert.Equal(resource.Text, await File.ReadAllTextAsync(resourcePath));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaveFromCleanDesignerPersistsOnlyDirtyResourceCompanion(bool readOnlyDesigner)
    {
        var folder = Directory.CreateTempSubdirectory("basalt-clean-designer-resource-save-").FullName;
        var designerPath = Path.Combine(folder, "MainForm.Designer.vb");
        try
        {
            var codePath = Path.Combine(folder, "MainForm.vb");
            var resourcePath = Path.Combine(folder, "MainForm.resx");
            const string codeSource = "Partial Class MainForm\nEnd Class";
            const string resourceSource = "<root><data name='Button1.Text'><value>Before</value></data></root>";
            await File.WriteAllTextAsync(designerPath, WinFormsDesignerDocumentTests.Source);
            await File.WriteAllTextAsync(codePath, codeSource);
            await File.WriteAllTextAsync(resourcePath, resourceSource);
            using var host = new TestWindow();
            var vm = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
            vm.FormatOnSave = false;
            await vm.OpenFileAsync(codePath);
            await vm.OpenFileAsync(resourcePath);
            await vm.OpenFileAsync(designerPath, inDesigner: true);
            var designer = vm.OpenDocuments.Single(document => document.FilePath == designerPath);
            var code = vm.OpenDocuments.Single(document => document.FilePath == codePath);
            var resource = vm.OpenDocuments.Single(document => document.FilePath == resourcePath);
            resource.Text = new WinFormsResourceDocument(resource.Text).SetString("Button1.Text", "After");
            Assert.False(designer.IsModified);
            Assert.False(code.IsModified);
            Assert.True(resource.IsModified);
            File.SetLastWriteTimeUtc(designerPath, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            var originalWriteTime = File.GetLastWriteTimeUtc(designerPath);
            if (readOnlyDesigner)
                File.SetAttributes(designerPath, File.GetAttributes(designerPath) | FileAttributes.ReadOnly);

            var designerSaved = false;
            designer.Saved += (_, _) => designerSaved = true;
            vm.ActivateFromTabSelection(designer);
            Assert.Same(designer, vm.ActiveDocument);
            await vm.SaveCommand.ExecuteAsync(null);
            Assert.Equal(resource.Text, await File.ReadAllTextAsync(resourcePath));
            Assert.False(resource.IsModified);
            Assert.False(designer.IsModified);
            Assert.False(code.IsModified);
            Assert.Equal(WinFormsDesignerDocumentTests.Source, designer.Text);
            Assert.Equal(WinFormsDesignerDocumentTests.Source, await File.ReadAllTextAsync(designerPath));
            Assert.Equal(originalWriteTime, File.GetLastWriteTimeUtc(designerPath));
            Assert.False(designerSaved);
            Assert.Equal(codeSource, await File.ReadAllTextAsync(codePath));
        }
        finally
        {
            if (File.Exists(designerPath)) File.SetAttributes(designerPath, FileAttributes.Normal);
            Directory.Delete(folder, recursive: true);
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompanionSaveResolvesBuffersReplacedOrClosedDuringEarlierSave(bool reopenResource)
    {
        var folder = Directory.CreateTempSubdirectory("basalt-replaced-resource-save-").FullName;
        try
        {
            var codePath = Path.Combine(folder, "MainForm.vb");
            var designerPath = Path.Combine(folder, "MainForm.Designer.vb");
            var resourcePath = Path.Combine(folder, "MainForm.resx");
            const string originalResource = "<root><data name='Text'><value>Original</value></data></root>";
            await File.WriteAllTextAsync(codePath, "Partial Class MainForm\nEnd Class");
            await File.WriteAllTextAsync(designerPath, WinFormsDesignerDocumentTests.Source);
            await File.WriteAllTextAsync(resourcePath, originalResource);
            using var host = new TestWindow();
            var vm = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
            vm.FormatOnSave = false;
            await vm.OpenFileAsync(codePath);
            await vm.OpenFileAsync(resourcePath);
            await vm.OpenFileAsync(designerPath, inDesigner: true);
            var code = vm.OpenDocuments.Single(document => document.FilePath == codePath);
            var oldResource = vm.OpenDocuments.Single(document => document.FilePath == resourcePath);
            var designer = vm.OpenDocuments.Single(document => document.FilePath == designerPath);
            code.Text += "\n' Trigger companion save";
            oldResource.Text = new WinFormsResourceDocument(originalResource).SetString("Text", "Obsolete buffer");
            EditorDocumentViewModel? replacement = null;
            var bufferChanged = false;
            code.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName != nameof(EditorDocumentViewModel.IsModified) || code.IsModified)
                {
                    return;
                }
                // Replace the tab at the real save completion boundary, before the
                // command continues to the next companion file.
                void ReplaceBuffer()
                {
                    vm.OpenDocuments.Remove(oldResource);
                    if (reopenResource)
                    {
                        replacement = new EditorDocumentViewModel(resourcePath, originalResource);
                        replacement.Text = new WinFormsResourceDocument(originalResource).SetString("Text", "Current buffer");
                        vm.OpenDocuments.Add(replacement);
                    }
                    bufferChanged = true;
                }
                if (Dispatcher.UIThread.CheckAccess())
                {
                    ReplaceBuffer();
                }
                else
                {
                    Dispatcher.UIThread.InvokeAsync(ReplaceBuffer).GetAwaiter().GetResult();
                }
            };
            vm.ActivateFromTabSelection(designer);
            await vm.SaveCommand.ExecuteAsync(null);
            Assert.True(bufferChanged);
            Assert.True(oldResource.IsModified);
            Assert.Equal(reopenResource ? replacement!.Text : originalResource,
                await File.ReadAllTextAsync(resourcePath));
            if (replacement is not null)
            {
                Assert.False(replacement.IsModified);
            }
            Assert.False(code.IsModified);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [AvaloniaTheory]
    [InlineData(false, "MainForm.resx")]
    [InlineData(true, "MainForm.resx")]
    [InlineData(false, "MainForm.it.resx")]
    [InlineData(true, "MainForm.it.resx")]
    public async Task ReadOnlyResourcePreventsPartialFormSave(bool makeReadOnlyDuringSave, string resourceName)
    {
        var folder = Directory.CreateTempSubdirectory("basalt-readonly-resource-save-").FullName;
        var resourcePath = Path.Combine(folder, resourceName);
        try
        {
            var codePath = Path.Combine(folder, "MainForm.vb");
            var designerPath = Path.Combine(folder, "MainForm.Designer.vb");
            await File.WriteAllTextAsync(codePath, "Partial Class MainForm\r\nEnd Class");
            await File.WriteAllTextAsync(designerPath, WinFormsDesignerDocumentTests.Source);
            await File.WriteAllTextAsync(resourcePath, "<root />");
            var originalCode = File.ReadAllBytes(codePath);
            var originalDesigner = File.ReadAllBytes(designerPath);
            var originalResource = File.ReadAllBytes(resourcePath);
            using var host = new TestWindow();
            var vm = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
            vm.FormatOnSave = false;
            await vm.OpenFileAsync(codePath);
            await vm.OpenFileAsync(resourcePath);
            await vm.OpenFileAsync(designerPath, inDesigner: true);
            foreach (var document in vm.OpenDocuments)
                document.Text += Environment.NewLine;

            var resourceLocked = false;
            void LockResource()
            {
                File.SetAttributes(resourcePath, File.GetAttributes(resourcePath) | FileAttributes.ReadOnly);
                resourceLocked = true;
            }

            var code = vm.OpenDocuments.Single(document => document.FilePath == codePath);
            vm.ActivateFromTabSelection(code);
            if (makeReadOnlyDuringSave)
            {
                code.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName == nameof(EditorDocumentViewModel.IsModified) && !code.IsModified)
                        LockResource();
                };
            }
            else
            {
                LockResource();
            }

            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => vm.SaveDocumentWithStatusAsync(code));

            Assert.True(resourceLocked);
            Assert.Equal(originalCode, File.ReadAllBytes(codePath));
            Assert.Equal(originalDesigner, File.ReadAllBytes(designerPath));
            Assert.Equal(originalResource, File.ReadAllBytes(resourcePath));
            Assert.All(vm.OpenDocuments, document => Assert.True(document.IsModified));
        }
        finally
        {
            if (File.Exists(resourcePath)) File.SetAttributes(resourcePath, FileAttributes.Normal);
            Directory.Delete(folder, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task ControlInsertionRemainsEditableAfterAReadOnlyDesignerSaveFails()
    {
        var folder = Directory.CreateTempSubdirectory("basalt-insert-readonly-designer-").FullName;
        var designerPath = Path.Combine(folder, "MainForm.Designer.vb");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(folder, "MainForm.vb"), "Partial Class MainForm\nEnd Class");
            await File.WriteAllTextAsync(designerPath, WinFormsDesignerDocumentTests.Source);
            var originalBytes = await File.ReadAllBytesAsync(designerPath);
            using var host = new TestWindow();
            var vm = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
            await vm.OpenFileAsync(designerPath, inDesigner: true);
            await host.SettleAsync();
            var designer = Assert.IsType<EditorDocumentViewModel>(vm.ActiveDocument);
            var view = Assert.Single(host.Window.GetVisualDescendants().OfType<WinFormsDesignerView>());
            var session = Assert.IsType<WinFormsDesignerSession>(view.DesignerSession);
            await view.RunEditForTestsAsync(() => session.AddControlAtAsync(typeof(System.Windows.Forms.Label),
                "Me", new System.Drawing.Point(20, 20)));
            Assert.Contains("New Global.System.Windows.Forms.Label()", designer.Text, StringComparison.Ordinal);
            var pendingText = designer.Text;
            File.SetAttributes(designerPath, File.GetAttributes(designerPath) | FileAttributes.ReadOnly);

            await vm.SaveCommand.ExecuteAsync(null);

            Assert.Contains(PathIdentity.Canonical(designerPath), vm.StatusMessage, StringComparison.Ordinal);
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(designerPath));
            Assert.Equal(pendingText, designer.Text);
            Assert.True(designer.IsModified);
            Assert.Contains(session.Form.Controls.Cast<System.Windows.Forms.Control>(), control => control.Name == "Label1");

            File.SetAttributes(designerPath, FileAttributes.Normal);
            await vm.SaveCommand.ExecuteAsync(null);

            Assert.Equal(pendingText, await File.ReadAllTextAsync(designerPath));
            Assert.False(designer.IsModified);
        }
        finally
        {
            if (File.Exists(designerPath)) File.SetAttributes(designerPath, FileAttributes.Normal);
            Directory.Delete(folder, recursive: true);
        }
    }

    [AvaloniaTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SavePreservesExternalFormChanges(bool useResourceCompanion, bool removeFile)
    {
        var folder = Directory.CreateTempSubdirectory("basalt-external-form-save-").FullName;
        try
        {
            var codePath = Path.Combine(folder, "MainForm.vb");
            var designerPath = Path.Combine(folder, "MainForm.Designer.vb");
            var resourcePath = Path.Combine(folder, "MainForm.resx");
            await File.WriteAllTextAsync(codePath, "Partial Class MainForm\r\nEnd Class");
            await File.WriteAllTextAsync(designerPath, WinFormsDesignerDocumentTests.Source);
            await File.WriteAllTextAsync(resourcePath, "<root />", System.Text.Encoding.Unicode);
            var originalCode = File.ReadAllBytes(codePath);
            using var host = new TestWindow();
            var vm = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
            vm.FormatOnSave = false;
            await vm.OpenFileAsync(codePath);
            if (useResourceCompanion) await vm.OpenFileAsync(resourcePath);
            foreach (var document in vm.OpenDocuments)
                document.Text += Environment.NewLine;

            var changedPath = useResourceCompanion ? resourcePath : codePath;
            if (removeFile)
                File.Delete(changedPath);
            else
                await File.AppendAllTextAsync(changedPath, Environment.NewLine + "External change",
                    useResourceCompanion ? System.Text.Encoding.Unicode : System.Text.Encoding.UTF8);
            var externalBytes = removeFile ? null : File.ReadAllBytes(changedPath);

            var code = vm.OpenDocuments.Single(document => document.FilePath == codePath);
            vm.ActivateFromTabSelection(code);
            var conflict = await Assert.ThrowsAsync<IOException>(() => vm.SaveDocumentWithStatusAsync(code));

            Assert.Contains(changedPath, conflict.Message);
            Assert.Equal(externalBytes, File.Exists(changedPath) ? File.ReadAllBytes(changedPath) : null);
            if (useResourceCompanion) Assert.Equal(originalCode, File.ReadAllBytes(codePath));
            Assert.All(vm.OpenDocuments, document => Assert.True(document.IsModified));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task SaveCommandReportsDiskConflictAndKeepsTheFormOpen()
    {
        var folder = Directory.CreateTempSubdirectory("basalt-form-save-command-conflict-").FullName;
        try
        {
            var codePath = Path.Combine(folder, "MainForm.vb");
            var designerPath = Path.Combine(folder, "MainForm.Designer.vb");
            await File.WriteAllTextAsync(codePath, "Partial Class MainForm\nEnd Class");
            await File.WriteAllTextAsync(designerPath, WinFormsDesignerDocumentTests.Source);
            using var host = new TestWindow();
            var vm = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
            vm.FormatOnSave = false;
            await vm.OpenFileAsync(designerPath, inDesigner: true);
            var designer = Assert.IsType<EditorDocumentViewModel>(vm.ActiveDocument);
            designer.Text += "\n' Unsaved change";
            var unsavedText = designer.Text;
            var externalText = WinFormsDesignerDocumentTests.Source + "\n' External change";
            await File.WriteAllTextAsync(designerPath, externalText);

            await vm.SaveCommand.ExecuteAsync(null);

            Assert.Contains(designerPath, vm.StatusMessage);
            Assert.Contains($"[save] {vm.StatusMessage}", vm.BuildOutput);
            Assert.Same(designer, vm.ActiveDocument);
            Assert.Equal(unsavedText, designer.Text);
            Assert.True(designer.IsModified);
            Assert.Equal(externalText, await File.ReadAllTextAsync(designerPath));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task SaveAllReportsOneFormFailureAndSavesIndependentDocuments()
    {
        var folder = Directory.CreateTempSubdirectory("basalt-form-save-all-conflict-").FullName;
        try
        {
            var codePath = Path.Combine(folder, "MainForm.vb");
            var designerPath = Path.Combine(folder, "MainForm.Designer.vb");
            var independentPath = Path.Combine(folder, "Independent.vb");
            const string originalCode = "Partial Class MainForm\nEnd Class";
            await File.WriteAllTextAsync(codePath, originalCode);
            await File.WriteAllTextAsync(designerPath, WinFormsDesignerDocumentTests.Source);
            await File.WriteAllTextAsync(independentPath, "Module Independent\nEnd Module");
            using var host = new TestWindow();
            var vm = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
            vm.FormatOnSave = false;
            await vm.OpenFileAsync(codePath);
            await vm.OpenFileAsync(designerPath, inDesigner: true);
            await vm.OpenFileAsync(independentPath);
            foreach (var document in vm.OpenDocuments)
                document.Text += "\n' Unsaved change";

            var externalText = WinFormsDesignerDocumentTests.Source + "\n' External change";
            await File.WriteAllTextAsync(designerPath, externalText);

            await Assert.ThrowsAsync<IOException>(() => vm.SaveAllAsync());
            Assert.All(vm.OpenDocuments, document => Assert.True(document.IsModified));

            await vm.SaveAllFromEditorAsync();

            Assert.Contains(designerPath, vm.StatusMessage);
            Assert.Single(vm.BuildOutput, line => line.StartsWith("[save]", StringComparison.Ordinal));
            Assert.Equal(originalCode, await File.ReadAllTextAsync(codePath));
            Assert.Equal(externalText, await File.ReadAllTextAsync(designerPath));
            var independent = vm.OpenDocuments.Single(document => document.FilePath == independentPath);
            Assert.Equal(independent.Text, await File.ReadAllTextAsync(independentPath));
            Assert.False(independent.IsModified);
            Assert.All(vm.OpenDocuments.Where(document => document != independent),
                document => Assert.True(document.IsModified));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SavingOneWinFormsTabKeepsTheOtherEditInMemory(bool saveDesigner)
    {
        var folder = Directory.CreateTempSubdirectory("basalt-winforms-companion-tabs-").FullName;
        try
        {
            var codePath = Path.Combine(folder, "MainForm.vb");
            var designerPath = Path.Combine(folder, "MainForm.Designer.vb");
            await File.WriteAllTextAsync(codePath, "Partial Class MainForm\nEnd Class");
            await File.WriteAllTextAsync(designerPath, WinFormsDesignerDocumentTests.Source);
            using var host = new TestWindow();
            var vm = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
            vm.FormatOnSave = false;
            await vm.OpenFileAsync(designerPath, inDesigner: true);
            var designer = Assert.IsType<EditorDocumentViewModel>(vm.ActiveDocument);
            await vm.OpenFileAsync(designerPath);
            var source = Assert.IsType<EditorDocumentViewModel>(vm.ActiveDocument);
            Assert.NotSame(designer, source);
            designer.Text += "\n' Unsaved designer text";
            source.Text += "\n' Unsaved source text";
            var saved = saveDesigner ? designer : source;
            var peer = saveDesigner ? source : designer;
            var peerText = peer.Text;
            vm.ActivateFromTabSelection(saved);

            await vm.SaveCommand.ExecuteAsync(null);

            Assert.Equal(saved.Text, await File.ReadAllTextAsync(designerPath));
            Assert.False(saved.IsModified);
            Assert.Equal(peerText, peer.Text);
            Assert.True(peer.IsModified);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [AvaloniaTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task SaveAllReportsTwoDirtyViewsBeforeWritingTheirSharedForm(bool continueSaving, bool useAlias)
    {
        Assert.SkipWhen(useAlias && OperatingSystem.IsWindows(), "Creating symbolic links on Windows needs additional privileges.");
        var folder = Directory.CreateTempSubdirectory("basalt-winforms-duplicate-save-all-").FullName;
        try
        {
            var designerPath = Path.Combine(folder, "MainForm.Designer.vb");
            var independentPath = Path.Combine(folder, "Independent.vb");
            const string originalIndependent = "Module Independent\nEnd Module";
            await File.WriteAllTextAsync(Path.Combine(folder, "MainForm.vb"), "Partial Class MainForm\nEnd Class");
            await File.WriteAllTextAsync(designerPath, WinFormsDesignerDocumentTests.Source);
            await File.WriteAllTextAsync(independentPath, originalIndependent);
            using var host = new TestWindow();
            var vm = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
            vm.FormatOnSave = false;
            await vm.OpenFileAsync(designerPath, inDesigner: true);
            var designer = Assert.IsType<EditorDocumentViewModel>(vm.ActiveDocument);
            var sourcePath = designerPath;
            if (useAlias)
            {
                var alias = Path.Combine(folder, "form-alias");
                Directory.CreateSymbolicLink(alias, folder);
                sourcePath = Path.Combine(alias, Path.GetFileName(designerPath));
            }
            await vm.OpenFileAsync(sourcePath);
            var source = Assert.IsType<EditorDocumentViewModel>(vm.ActiveDocument);
            await vm.OpenFileAsync(independentPath);
            var independent = Assert.IsType<EditorDocumentViewModel>(vm.ActiveDocument);
            designer.Text += "\n' Designer edit";
            source.Text += "\n' Source edit";
            independent.Text += "\n' Independent edit";
            var conflict = Localizer.Get(StringKeys.DesignerSaveMultipleEdits, designerPath);

            if (continueSaving)
            {
                await vm.SaveAllFromEditorAsync();
                Assert.Contains(conflict, vm.StatusMessage, StringComparison.Ordinal);
                Assert.Single(vm.BuildOutput, line => line.StartsWith("[save]", StringComparison.Ordinal));
            }
            else
            {
                var failure = await Assert.ThrowsAsync<IOException>(() => vm.SaveAllAsync());
                Assert.Equal(conflict, failure.Message);
            }

            Assert.Equal(WinFormsDesignerDocumentTests.Source, await File.ReadAllTextAsync(designerPath));
            Assert.EndsWith("' Designer edit", designer.Text, StringComparison.Ordinal);
            Assert.EndsWith("' Source edit", source.Text, StringComparison.Ordinal);
            Assert.True(designer.IsModified);
            Assert.True(source.IsModified);
            Assert.Equal(continueSaving ? independent.Text : originalIndependent, await File.ReadAllTextAsync(independentPath));
            Assert.Equal(!continueSaving, independent.IsModified);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task SavingAFormAlsoSavesADirtyResourceOpenedThroughASymbolicLink()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Creating symbolic links on Windows needs additional privileges.");
        var folder = Directory.CreateTempSubdirectory("basalt-winforms-aliased-resource-save-").FullName;
        try
        {
            var codePath = Path.Combine(folder, "MainForm.vb");
            var designerPath = Path.Combine(folder, "MainForm.Designer.vb");
            var resourcePath = Path.Combine(folder, "MainForm.resx");
            await File.WriteAllTextAsync(codePath, "Partial Class MainForm\nEnd Class");
            await File.WriteAllTextAsync(designerPath, WinFormsDesignerDocumentTests.Source);
            await File.WriteAllTextAsync(resourcePath, "<root />");
            var alias = Path.Combine(folder, "form-alias");
            Directory.CreateSymbolicLink(alias, folder);

            using var host = new TestWindow();
            var vm = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
            vm.FormatOnSave = false;
            await vm.OpenFileAsync(Path.Combine(alias, "MainForm.resx"));
            var resource = Assert.IsType<EditorDocumentViewModel>(vm.ActiveDocument);
            resource.Text = new WinFormsResourceDocument(resource.Text).SetString("Button1.Text", "Alias");
            await vm.OpenFileAsync(designerPath, inDesigner: true);
            var designer = Assert.IsType<EditorDocumentViewModel>(vm.ActiveDocument);
            designer.Text += "\n' Designer edit";

            await vm.SaveCommand.ExecuteAsync(null);

            Assert.Equal(designer.Text, await File.ReadAllTextAsync(designerPath));
            Assert.Equal(resource.Text, await File.ReadAllTextAsync(resourcePath));
            Assert.False(designer.IsModified);
            Assert.False(resource.IsModified);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SavingFormCodeFindsTheDirtyDesignerTabAmongDuplicateViews(bool bothViewsDirty)
    {
        var folder = Directory.CreateTempSubdirectory("basalt-winforms-duplicate-companions-").FullName;
        try
        {
            var codePath = Path.Combine(folder, "MainForm.vb");
            var designerPath = Path.Combine(folder, "MainForm.Designer.vb");
            await File.WriteAllTextAsync(codePath, "Partial Class MainForm\nEnd Class");
            await File.WriteAllTextAsync(designerPath, WinFormsDesignerDocumentTests.Source);
            using var host = new TestWindow();
            var vm = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
            vm.FormatOnSave = false;
            await vm.OpenFileAsync(designerPath);
            var source = Assert.IsType<EditorDocumentViewModel>(vm.ActiveDocument);
            await vm.OpenFileAsync(designerPath, inDesigner: true);
            var designer = Assert.IsType<EditorDocumentViewModel>(vm.ActiveDocument);
            designer.Text += "\n' Unsaved designer text";
            if (bothViewsDirty) source.Text += "\n' Unsaved source text";
            await vm.OpenFileAsync(codePath);
            var code = Assert.IsType<EditorDocumentViewModel>(vm.ActiveDocument);
            var originalCode = code.Text;
            code.Text += "\n' Unsaved form code";

            await vm.SaveCommand.ExecuteAsync(null);

            if (bothViewsDirty)
            {
                Assert.Contains(PathIdentity.Canonical(designerPath), vm.StatusMessage, StringComparison.Ordinal);
                Assert.Equal(originalCode, await File.ReadAllTextAsync(codePath));
                Assert.Equal(WinFormsDesignerDocumentTests.Source, await File.ReadAllTextAsync(designerPath));
                Assert.All(vm.OpenDocuments, document => Assert.True(document.IsModified));
                return;
            }

            Assert.Equal(code.Text, await File.ReadAllTextAsync(codePath));
            Assert.Equal(designer.Text, await File.ReadAllTextAsync(designerPath));
            Assert.Equal(designer.Text, source.Text);
            Assert.All(vm.OpenDocuments, document => Assert.False(document.IsModified));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static async Task SaveBothPartsAsync(bool saveFromDesigner)
    {
        var folder = Path.Combine(Path.GetTempPath(), "basalt-forms-save", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var designerPath = Path.Combine(folder, "MainForm.Designer.vb");
            var codePath = Path.Combine(folder, "MainForm.vb");
            const string codeSource = """
                Partial Class MainForm
                    Private Sub Clicked(sender As Object, e As System.EventArgs) Handles Button1.Click
                        System.Console.WriteLine("Preserve user code")
                    End Sub
                End Class
                """;
            await File.WriteAllTextAsync(designerPath, WinFormsDesignerDocumentTests.Source);
            await File.WriteAllTextAsync(codePath, codeSource);
            using var host = new TestWindow();
            var vm = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
            // This test verifies persistence; formatting has its own command tests.
            vm.FormatOnSave = false;
            await vm.OpenFileAsync(codePath);
            await vm.OpenFileAsync(designerPath, inDesigner: true);
            var code = Assert.Single(vm.OpenDocuments, document => document.FilePath == codePath);
            var designer = Assert.Single(vm.OpenDocuments, document => document.FilePath == designerPath);

            // Deleting a WithEvents control changes declarations and its companion Handles clause.
            designer.Text = new WinFormsDesignerDocument(designer.Text).RemoveControl("Button1");
            code.Text = WinFormsEventHandlers.RemoveControls(code.Text, "MainForm",
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Button1" });
            Assert.True(designer.IsModified);
            Assert.True(code.IsModified);
            Assert.Contains("Friend WithEvents Button1", await File.ReadAllTextAsync(designerPath));
            Assert.Contains("Handles Button1.Click", await File.ReadAllTextAsync(codePath));

            vm.ActivateFromTabSelection(saveFromDesigner ? designer : code);
            await vm.SaveCommand.ExecuteAsync(null);

            Assert.Equal(designer.Text, await File.ReadAllTextAsync(designerPath));
            Assert.Equal(code.Text, await File.ReadAllTextAsync(codePath));
            Assert.False(designer.IsModified);
            Assert.False(code.IsModified);
            Assert.DoesNotContain("Friend WithEvents Button1", await File.ReadAllTextAsync(designerPath));
            Assert.DoesNotContain("Handles Button1.Click", await File.ReadAllTextAsync(codePath));
            Assert.Contains("Preserve user code", await File.ReadAllTextAsync(codePath));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
