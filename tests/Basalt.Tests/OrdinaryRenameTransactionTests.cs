using System.Collections.ObjectModel;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Basalt.Core.Localization;
using Basalt.Shell;
using Basalt.Shell.Controls;
using Basalt.Shell.ViewModels;
using Basalt.Workspace.Refactoring;

namespace Basalt.Tests;

[Collection(SettingsFileCollection.Name)]
public sealed class OrdinaryRenameTransactionTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("basalt-ordinary-rename-").FullName;
    private readonly string? _previousSettings = Environment.GetEnvironmentVariable("BASALT_SETTINGS");

    private const string DeclarationSource = """
        Public Class Calculator
            Public Function Price() As Integer
                Return 5
            End Function
        End Class
        """;

    private const string ConsumerSource = """
        Public Class Consumer
            Public Function Read(target As Calculator) As Integer
                Return target.Price()
            End Function
        End Class
        """;

    public OrdinaryRenameTransactionTests() =>
        Environment.SetEnvironmentVariable("BASALT_SETTINGS", Path.Combine(_root, "settings.json"));

    [AvaloniaFact]
    public async Task AnEditorAttachedWhileANewTargetIsAddedRecordsTheRealChange()
    {
        var path = Path.Combine(_root, "Target.vb");
        const string original = "Public Class Original\nEnd Class";
        const string updated = "Public Class Renamed\nEnd Class";
        await File.WriteAllTextAsync(path, original);
        using var host = new TestWindow();
        var shell = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
        var documents = new ObservableCollection<EditorDocumentViewModel>();
        CodeEditor? editor = null;
        documents.CollectionChanged += (_, args) =>
        {
            if (args.NewItems?[0] is EditorDocumentViewModel document)
                editor = new CodeEditor(document, shell);
        };
        var preview = new RefactoringPreview("Rename", [new(path, original, updated)]);
        var transaction = await EditorSmartTagTransaction.CaptureAsync(preview, documents);

        await transaction.ApplyAsync();

        Assert.NotNull(editor);
        var target = Assert.Single(documents);
        Assert.Equal(updated, target.Text);
        Assert.True(editor.DocumentForTests.UndoStack.CanUndo);
        editor.DocumentForTests.UndoStack.Undo();
        Assert.Equal(original, target.Text);
        Assert.False(target.IsModified);
        Assert.Equal(original, await File.ReadAllTextAsync(path));
    }

    [AvaloniaFact]
    public async Task ExistingEditorKeepsItsEarlierHistoryAfterARefactoring()
    {
        var path = Path.Combine(_root, "Existing.vb");
        const string original = "Public Class Original\nEnd Class";
        const string earlierEdit = "' Earlier edit\n" + original;
        const string updated = "' Earlier edit\nPublic Class Renamed\nEnd Class";
        await File.WriteAllTextAsync(path, original);
        using var host = new TestWindow();
        var shell = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
        var document = new EditorDocumentViewModel(path, original);
        var editor = new CodeEditor(document, shell);
        editor.DocumentForTests.Insert(0, "' Earlier edit\n");
        Assert.Equal(earlierEdit, document.Text);
        var documents = new ObservableCollection<EditorDocumentViewModel> { document };
        var preview = new RefactoringPreview("Rename", [new(path, earlierEdit, updated)]);
        var transaction = await EditorSmartTagTransaction.CaptureAsync(preview, documents);

        await transaction.ApplyAsync();
        editor.DocumentForTests.UndoStack.Undo();
        Assert.Equal(earlierEdit, document.Text);
        editor.DocumentForTests.UndoStack.Undo();
        Assert.Equal(original, document.Text);
        Assert.False(document.IsModified);
        Assert.Equal(original, await File.ReadAllTextAsync(path));
    }

    [AvaloniaTheory]
    [InlineData("edit")]
    [InlineData("mark-saved")]
    [InlineData("save")]
    [InlineData("retarget")]
    public async Task InterveningDocumentChangesInvalidateTheInitialHistory(string action)
    {
        var path = Path.Combine(_root, "Target.vb");
        await File.WriteAllTextAsync(path, "before");
        var document = new EditorDocumentViewModel(path, "before");
        document.StageInitialHistory("before", "after");
        document.Text = "after";
        document.ConfirmInitialHistory();

        switch (action)
        {
            case "edit":
                document.Text = "later";
                document.Text = "after";
                break;
            case "mark-saved":
                document.MarkSaved();
                break;
            case "save":
                await document.SaveAsync();
                break;
            case "retarget":
                document.Retarget(Path.Combine(_root, "Moved.vb"));
                break;
        }

        Assert.Null(document.TakeInitialHistory());
    }

    [AvaloniaFact]
    public async Task AFailedTransactionInvalidatesTheHistoryOfARetainedNewDocument()
    {
        var path = Path.Combine(_root, "Target.vb");
        await File.WriteAllTextAsync(path, "before");
        var documents = new ObservableCollection<EditorDocumentViewModel>();
        EditorDocumentViewModel? retained = null;
        documents.CollectionChanged += (_, args) =>
        {
            if (args.NewItems?[0] is not EditorDocumentViewModel document) return;

            retained = document;
            document.PropertyChanged += (_, change) =>
            {
                if (change.PropertyName == nameof(EditorDocumentViewModel.Text) && document.Text == "after")
                    document.Text = "later";
            };
        };
        var preview = new RefactoringPreview("Rename", [new(path, "before", "after")]);
        var transaction = await EditorSmartTagTransaction.CaptureAsync(preview, documents);

        await Assert.ThrowsAsync<InvalidOperationException>(() => transaction.ApplyAsync());

        Assert.NotNull(retained);
        Assert.Contains(retained, documents);
        Assert.Equal("later", retained.Text);
        using var host = new TestWindow();
        var shell = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
        var editor = new CodeEditor(retained, shell);
        Assert.False(editor.DocumentForTests.UndoStack.CanUndo);
        Assert.Equal("before", await File.ReadAllTextAsync(path));
    }

    [AvaloniaFact]
    public async Task RollbackInvalidatesASeedEvenWhenAnObserverRemovesTheNewDocument()
    {
        var path = Path.Combine(_root, "Removed.vb");
        await File.WriteAllTextAsync(path, "before");
        var documents = new ObservableCollection<EditorDocumentViewModel>();
        EditorDocumentViewModel? removed = null;
        documents.CollectionChanged += (_, args) =>
        {
            if (args.NewItems?[0] is not EditorDocumentViewModel document) return;

            removed = document;
            document.PropertyChanged += (_, change) =>
            {
                if (change.PropertyName == nameof(EditorDocumentViewModel.Text) && document.Text == "after")
                    documents.Remove(document);
            };
        };
        var preview = new RefactoringPreview("Rename", [new(path, "before", "after")]);
        var transaction = await EditorSmartTagTransaction.CaptureAsync(preview, documents);

        await Assert.ThrowsAsync<InvalidOperationException>(() => transaction.ApplyAsync());

        Assert.NotNull(removed);
        Assert.Equal("after", removed.Text);
        removed.ConfirmInitialHistory();
        Assert.Null(removed.TakeInitialHistory());
        Assert.Equal("before", await File.ReadAllTextAsync(path));
    }

    [AvaloniaFact]
    public async Task AnEditorAttachedDuringAFailedChangeDoesNotGainRejectedHistory()
    {
        var path = Path.Combine(_root, "Target.vb");
        await File.WriteAllTextAsync(path, "before");
        using var host = new TestWindow();
        var shell = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
        var documents = new ObservableCollection<EditorDocumentViewModel>();
        CodeEditor? editor = null;
        EditorDocumentViewModel? target = null;
        documents.CollectionChanged += (_, args) =>
        {
            if (args.NewItems?[0] is not EditorDocumentViewModel document) return;

            target = document;
            document.PropertyChanged += (_, change) =>
            {
                if (change.PropertyName != nameof(EditorDocumentViewModel.Text) || document.Text != "after") return;
                if (editor is not null) return;

                editor = new CodeEditor(document, shell);
                document.Text = "later";
            };
        };
        var preview = new RefactoringPreview("Rename", [new(path, "before", "after")]);
        var transaction = await EditorSmartTagTransaction.CaptureAsync(preview, documents);

        await Assert.ThrowsAsync<InvalidOperationException>(() => transaction.ApplyAsync());

        Assert.NotNull(editor);
        Assert.NotNull(target);
        Assert.Equal("later", target.Text);
        editor.DocumentForTests.UndoStack.Undo();
        Assert.Equal("after", target.Text);
        Assert.False(editor.DocumentForTests.UndoStack.CanUndo);
        Assert.Equal("before", await File.ReadAllTextAsync(path));
    }

    [AvaloniaFact]
    public async Task APreviouslyClosedRenameTargetKeepsItsNativeUndoAndRedo()
    {
        var (solution, declarationPath, consumerPath) = WriteSolution();
        using var host = new TestWindow();
        var shell = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
        await shell.OpenSolutionAsync(solution);
        await shell.OpenFileAsync(declarationPath);
        await host.SettleAsync();
        var declaration = Assert.Single(shell.OpenDocuments, document => document.FilePath == declarationPath);
        Assert.DoesNotContain(shell.OpenDocuments, document => document.FilePath == consumerPath);

        var (pending, preview) = await StartRenameAsync(host, declaration);
        try
        {
            Accept(preview);
            await pending.WaitAsync(TimeSpan.FromSeconds(30));
            await shell.OpenFileAsync(consumerPath);
            await host.SettleAsync();
            var consumer = Assert.Single(shell.OpenDocuments, document => document.FilePath == consumerPath);
            var renamedText = ConsumerSource.Replace("target.Price()", "target.UpdatedPrice()", StringComparison.Ordinal);
            Assert.Equal(renamedText, consumer.Text);
            Assert.True(consumer.IsModified);
            var editor = host.Window.CurrentEditorForTests();
            Assert.NotNull(editor);
            Assert.True(editor.CanUndo);

            editor.Undo();
            Assert.Equal(ConsumerSource, consumer.Text);
            Assert.False(consumer.IsModified);
            Assert.Equal(ConsumerSource, await File.ReadAllTextAsync(consumerPath));
            editor.Redo();
            Assert.Equal(renamedText, consumer.Text);
            Assert.True(consumer.IsModified);
            Assert.Equal(ConsumerSource, await File.ReadAllTextAsync(consumerPath));
        }
        finally
        {
            if (preview.IsVisible)
                preview.Close();
        }
    }

    [AvaloniaFact]
    public async Task RenamePreviewUsesUnsavedNonActiveBufferAndAppliesWithoutSaving()
    {
        var (solution, declarationPath, consumerPath) = WriteSolution();
        using var host = new TestWindow();
        var shell = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
        await shell.OpenSolutionAsync(solution);
        await shell.OpenFileAsync(consumerPath);
        await shell.OpenFileAsync(declarationPath);
        await host.SettleAsync();
        var declaration = Assert.Single(shell.OpenDocuments, document => document.FilePath == declarationPath);
        var consumer = Assert.Single(shell.OpenDocuments, document => document.FilePath == consumerPath);
        var unsavedConsumer = "' Keep this unsaved edit\n" + ConsumerSource;
        consumer.Text = unsavedConsumer;
        Assert.True(consumer.IsModified);

        var (pending, preview) = await StartRenameAsync(host, declaration);
        try
        {
            Accept(preview);
            await pending.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Contains("Function UpdatedPrice()", declaration.Text);
            Assert.Contains("target.UpdatedPrice()", consumer.Text);
            Assert.Contains("' Keep this unsaved edit", consumer.Text);
            Assert.True(declaration.IsModified);
            Assert.True(consumer.IsModified);
            Assert.Equal(DeclarationSource, await File.ReadAllTextAsync(declarationPath));
            Assert.Equal(ConsumerSource, await File.ReadAllTextAsync(consumerPath));
        }
        finally
        {
            if (preview.IsVisible)
                preview.Close();
        }
    }

    [AvaloniaFact]
    public async Task RenameRefusesAChangedBufferWhileThePreviewIsOpen()
    {
        var (solution, declarationPath, consumerPath) = WriteSolution();
        using var host = new TestWindow();
        var shell = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
        await shell.OpenSolutionAsync(solution);
        await shell.OpenFileAsync(consumerPath);
        await shell.OpenFileAsync(declarationPath);
        await host.SettleAsync();
        var declaration = Assert.Single(shell.OpenDocuments, document => document.FilePath == declarationPath);
        var consumer = Assert.Single(shell.OpenDocuments, document => document.FilePath == consumerPath);
        consumer.Text = "' First unsaved edit\n" + ConsumerSource;
        var (pending, preview) = await StartRenameAsync(host, declaration);
        try
        {
            var laterEdit = "' Later unsaved edit\n" + consumer.Text;
            consumer.Text = laterEdit;
            Accept(preview);
            await pending.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(DeclarationSource, declaration.Text);
            Assert.Equal(laterEdit, consumer.Text);
            Assert.True(consumer.IsModified);
            Assert.Contains(shell.BuildOutput, line => line.Contains(Localizer.Get(StringKeys.RenameChanged), StringComparison.Ordinal));
            Assert.Equal(DeclarationSource, await File.ReadAllTextAsync(declarationPath));
            Assert.Equal(ConsumerSource, await File.ReadAllTextAsync(consumerPath));
        }
        finally
        {
            if (preview.IsVisible)
                preview.Close();
        }
    }

    [AvaloniaFact]
    public async Task AnUnsavedConsumerOpenedThroughADirectoryAliasIsIncludedInThePreview()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Creating symbolic links requires privileges on Windows.");
        var (solution, declarationPath, consumerPath) = WriteSolution();
        var aliasDirectory = Path.Combine(_root, "Alias");
        Directory.CreateSymbolicLink(aliasDirectory, Path.Combine(_root, "Second"));
        var aliasPath = Path.Combine(aliasDirectory, "Consumer.vb");
        using var host = new TestWindow();
        var shell = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
        await shell.OpenSolutionAsync(solution);
        await shell.OpenFileAsync(aliasPath);
        await shell.OpenFileAsync(declarationPath);
        await host.SettleAsync();
        var declaration = Assert.Single(shell.OpenDocuments, document => document.FilePath == declarationPath);
        var alias = Assert.Single(shell.OpenDocuments, document => document.FilePath == aliasPath);
        alias.Text = "' Unsaved through alias\n" + ConsumerSource;

        var (pending, preview) = await StartRenameAsync(host, declaration);
        try
        {
            Accept(preview);
            await pending.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Contains("' Unsaved through alias", alias.Text);
            Assert.Contains("target.UpdatedPrice()", alias.Text);
            Assert.True(alias.IsModified);
            Assert.Equal(ConsumerSource, await File.ReadAllTextAsync(consumerPath));
        }
        finally
        {
            if (preview.IsVisible)
                preview.Close();
        }
    }

    [AvaloniaFact]
    public async Task RenameRefusesAnAliasRetargetedWhileThePreviewIsOpen()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Creating symbolic links requires privileges on Windows.");
        var (solution, declarationPath, consumerPath) = WriteSolution();
        var aliasDirectory = Path.Combine(_root, "Alias");
        var alternateDirectory = Directory.CreateDirectory(Path.Combine(_root, "Alternate")).FullName;
        var alternatePath = Path.Combine(alternateDirectory, "Consumer.vb");
        await File.WriteAllTextAsync(alternatePath, ConsumerSource);
        Directory.CreateSymbolicLink(aliasDirectory, Path.Combine(_root, "Second"));
        var aliasPath = Path.Combine(aliasDirectory, "Consumer.vb");
        using var host = new TestWindow();
        var shell = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
        await shell.OpenSolutionAsync(solution);
        await shell.OpenFileAsync(aliasPath);
        await shell.OpenFileAsync(declarationPath);
        await host.SettleAsync();
        var declaration = Assert.Single(shell.OpenDocuments, document => document.FilePath == declarationPath);
        var alias = Assert.Single(shell.OpenDocuments, document => document.FilePath == aliasPath);
        var unsavedSource = "' Unsaved through alias\n" + ConsumerSource;
        alias.Text = unsavedSource;

        var (pending, preview) = await StartRenameAsync(host, declaration);
        try
        {
            Directory.Delete(aliasDirectory);
            Directory.CreateSymbolicLink(aliasDirectory, alternateDirectory);
            Accept(preview);
            await pending.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(DeclarationSource, declaration.Text);
            Assert.Equal(unsavedSource, alias.Text);
            Assert.True(alias.IsModified);
            Assert.Contains(shell.BuildOutput, line => line.Contains(Localizer.Get(StringKeys.RenameChanged), StringComparison.Ordinal));
            Assert.Equal(DeclarationSource, await File.ReadAllTextAsync(declarationPath));
            Assert.Equal(ConsumerSource, await File.ReadAllTextAsync(consumerPath));
            Assert.Equal(ConsumerSource, await File.ReadAllTextAsync(alternatePath));
        }
        finally
        {
            if (preview.IsVisible)
                preview.Close();
        }
    }

    [AvaloniaFact]
    public async Task ADeclarationOpenedThroughADirectoryAliasCanBeRenamed()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Creating symbolic links requires privileges on Windows.");
        var (solution, declarationPath, consumerPath) = WriteSolution();
        var aliasDirectory = Path.Combine(_root, "Alias");
        Directory.CreateSymbolicLink(aliasDirectory, Path.Combine(_root, "First"));
        var aliasPath = Path.Combine(aliasDirectory, "Calculator.vb");
        using var host = new TestWindow();
        var shell = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
        await shell.OpenSolutionAsync(solution);
        await shell.OpenFileAsync(consumerPath);
        await shell.OpenFileAsync(aliasPath);
        await host.SettleAsync();
        var declaration = Assert.Single(shell.OpenDocuments, document => document.FilePath == aliasPath);
        var consumer = Assert.Single(shell.OpenDocuments, document => document.FilePath == consumerPath);
        declaration.Text = "' Unsaved declaration\n" + DeclarationSource;

        var (pending, preview) = await StartRenameAsync(host, declaration);
        try
        {
            Accept(preview);
            await pending.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Contains("' Unsaved declaration", declaration.Text);
            Assert.Contains("Function UpdatedPrice()", declaration.Text);
            Assert.Contains("target.UpdatedPrice()", consumer.Text);
            Assert.True(declaration.IsModified);
            Assert.Equal(DeclarationSource, await File.ReadAllTextAsync(declarationPath));
            Assert.Equal(ConsumerSource, await File.ReadAllTextAsync(consumerPath));
        }
        finally
        {
            if (preview.IsVisible)
                preview.Close();
        }
    }

    [AvaloniaFact]
    public async Task DistinctCaseSensitiveFilesAreNotMistakenForDuplicateBuffers()
    {
        var (solution, declarationPath, _) = WriteSolution();
        var upperPath = Path.Combine(_root, "First", "CaseProbe.vb");
        var lowerPath = Path.Combine(_root, "First", "caseprobe.vb");
        await File.WriteAllTextAsync(upperPath, "Public Class UpperProbe\nEnd Class");
        Assert.SkipWhen(File.Exists(lowerPath), "This filesystem is case-insensitive.");
        await File.WriteAllTextAsync(lowerPath, "Public Class LowerProbe\nEnd Class");
        using var host = new TestWindow();
        var shell = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
        await shell.OpenSolutionAsync(solution);
        await shell.OpenFileAsync(upperPath);
        await shell.OpenFileAsync(lowerPath);
        await shell.OpenFileAsync(declarationPath);
        await host.SettleAsync();
        var declaration = Assert.Single(shell.OpenDocuments, document => document.FilePath == declarationPath);

        var upper = Assert.Single(shell.OpenDocuments, document => document.FilePath == upperPath);
        var lower = Assert.Single(shell.OpenDocuments, document => document.FilePath == lowerPath);
        var (pending, preview) = await StartRenameAsync(host, declaration);
        Accept(preview);
        await pending.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Contains("Function UpdatedPrice()", declaration.Text);
        Assert.Equal("Public Class UpperProbe\nEnd Class", upper.Text);
        Assert.Equal("Public Class LowerProbe\nEnd Class", lower.Text);
        Assert.Equal(DeclarationSource, await File.ReadAllTextAsync(declarationPath));
    }

    [AvaloniaFact]
    public async Task TransactionRefusesAnUnrecognizedBufferOpenedAfterCapture()
    {
        var path = Path.Combine(_root, "Original.vb");
        const string original = "Public Class Original\nEnd Class";
        await File.WriteAllTextAsync(path, original);
        var document = new EditorDocumentViewModel(path, original);
        var documents = new ObservableCollection<EditorDocumentViewModel> { document };
        var preview = new RefactoringPreview("Rename", [new(path, original, "Public Class Renamed\nEnd Class")]);
        var transaction = await EditorSmartTagTransaction.CaptureAsync(preview, documents);
        var newPath = Path.Combine(_root, "Later.vb");
        documents.Add(new EditorDocumentViewModel(newPath, "later"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => transaction.ApplyAsync());

        Assert.Equal(original, document.Text);
        Assert.False(document.IsModified);
        Assert.Equal(original, await File.ReadAllTextAsync(path));
    }

    [AvaloniaFact]
    public async Task AnUnrelatedBufferOpenedDuringApplyDoesNotPreventRollback()
    {
        var path = Path.Combine(_root, "Original.vb");
        const string original = "Public Class Original\nEnd Class";
        await File.WriteAllTextAsync(path, original);
        var document = new EditorDocumentViewModel(path, original);
        var documents = new ObservableCollection<EditorDocumentViewModel> { document };
        var preview = new RefactoringPreview("Rename", [new(path, original, "Public Class Renamed\nEnd Class")]);
        var transaction = await EditorSmartTagTransaction.CaptureAsync(preview, documents);
        var laterDocument = new EditorDocumentViewModel(Path.Combine(_root, "Later.vb"), "later");
        document.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(EditorDocumentViewModel.Text)
                && document.Text != original && !documents.Contains(laterDocument))
                documents.Add(laterDocument);
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => transaction.ApplyAsync());

        Assert.Equal(original, document.Text);
        Assert.False(document.IsModified);
        Assert.Contains(laterDocument, documents);
        Assert.Equal("later", laterDocument.Text);
        Assert.Equal(original, await File.ReadAllTextAsync(path));
    }

    [AvaloniaFact]
    public async Task TransactionUpdatesTheCorrectCaseSensitiveBufferWhenTextsMatch()
    {
        var upperPath = Path.Combine(_root, "CaseProbe.vb");
        var lowerPath = Path.Combine(_root, "caseprobe.vb");
        const string original = "Public Class Same\nEnd Class";
        await File.WriteAllTextAsync(upperPath, original);
        Assert.SkipWhen(File.Exists(lowerPath), "This filesystem is case-insensitive.");
        await File.WriteAllTextAsync(lowerPath, original);
        var upper = new EditorDocumentViewModel(upperPath, original);
        var lower = new EditorDocumentViewModel(lowerPath, original);
        var documents = new ObservableCollection<EditorDocumentViewModel> { upper, lower };
        var preview = new RefactoringPreview("Rename", [new(lowerPath, original, "Public Class Renamed\nEnd Class")]);

        var transaction = await EditorSmartTagTransaction.CaptureAsync(preview, documents);
        await transaction.ApplyAsync();

        Assert.Equal(original, upper.Text);
        Assert.False(upper.IsModified);
        Assert.Equal("Public Class Renamed\nEnd Class", lower.Text);
        Assert.True(lower.IsModified);
        Assert.Equal(original, await File.ReadAllTextAsync(upperPath));
        Assert.Equal(original, await File.ReadAllTextAsync(lowerPath));
    }

    [AvaloniaFact]
    public async Task RenameRefusesTwoOpenAliasesOfTheSamePhysicalBuffer()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Creating symbolic links requires privileges on Windows.");
        var (solution, declarationPath, consumerPath) = WriteSolution();
        var aliasDirectory = Path.Combine(_root, "Alias");
        Directory.CreateSymbolicLink(aliasDirectory, Path.Combine(_root, "Second"));
        var aliasPath = Path.Combine(aliasDirectory, "Consumer.vb");
        using var host = new TestWindow();
        var shell = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
        await shell.OpenSolutionAsync(solution);
        await shell.OpenFileAsync(consumerPath);
        await shell.OpenFileAsync(aliasPath);
        await shell.OpenFileAsync(declarationPath);
        await host.SettleAsync();
        var declaration = Assert.Single(shell.OpenDocuments, document => document.FilePath == declarationPath);
        var alias = Assert.Single(shell.OpenDocuments, document => document.FilePath == aliasPath);
        alias.Text = "' Keep unsaved alias\n" + ConsumerSource;

        var pending = await RequestRenameAsync(host, declaration);
        try
        {
            await WaitUntilAsync(() => pending.IsCompleted
                || host.Window.OwnedWindows.OfType<RefactoringPreviewDialog>().Any(window => window.IsVisible));
            Assert.True(pending.IsCompleted, "Rename must refuse duplicate physical buffers before showing a preview.");
            await pending.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.DoesNotContain(host.Window.OwnedWindows.OfType<RefactoringPreviewDialog>(), window => window.IsVisible);
            Assert.Contains(shell.BuildOutput, line => line.Contains(Localizer.Get(StringKeys.RenameChanged), StringComparison.Ordinal));
            Assert.Equal("' Keep unsaved alias\n" + ConsumerSource, alias.Text);
            Assert.True(alias.IsModified);
            Assert.Equal(DeclarationSource, await File.ReadAllTextAsync(declarationPath));
            Assert.Equal(ConsumerSource, await File.ReadAllTextAsync(consumerPath));
        }
        finally
        {
            foreach (var preview in host.Window.OwnedWindows.OfType<RefactoringPreviewDialog>().ToArray())
                preview.Close();
            await pending.WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RenameRequiresModifiedRazorViewsToBeSaved(bool modified)
    {
        var (solution, declarationPath, _) = WriteSolution();
        var viewPath = Path.Combine(_root, "First", "View.vbhtml");
        const string viewSource = "<p>Hello</p>";
        await File.WriteAllTextAsync(viewPath, viewSource);
        using var host = new TestWindow();
        var shell = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
        await shell.OpenSolutionAsync(solution);
        await shell.OpenFileAsync(viewPath);
        await shell.OpenFileAsync(declarationPath);
        await host.SettleAsync();
        var declaration = Assert.Single(shell.OpenDocuments, document => document.FilePath == declarationPath);
        var view = Assert.Single(shell.OpenDocuments, document => document.FilePath == viewPath);
        if (modified)
            view.Text = "<p>Unsaved view</p>";

        var pending = await RequestRenameAsync(host, declaration);
        await WaitUntilAsync(() => pending.IsCompleted
            || host.Window.OwnedWindows.OfType<RefactoringPreviewDialog>().Any(window => window.IsVisible));
        if (modified)
        {
            await pending.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.DoesNotContain(host.Window.OwnedWindows.OfType<RefactoringPreviewDialog>(), window => window.IsVisible);
            Assert.Contains(shell.BuildOutput, line => line.Contains(Localizer.Get(StringKeys.RenameUnsavedView), StringComparison.Ordinal));
            Assert.Equal("<p>Unsaved view</p>", view.Text);
            Assert.True(view.IsModified);
        }
        else
        {
            var preview = Assert.Single(host.Window.OwnedWindows.OfType<RefactoringPreviewDialog>(), window => window.IsVisible);
            Assert.True(preview.CanApply);
            preview.Close();
            await pending.WaitAsync(TimeSpan.FromSeconds(30));
        }

        Assert.Equal(DeclarationSource, await File.ReadAllTextAsync(declarationPath));
        Assert.Equal(viewSource, await File.ReadAllTextAsync(viewPath));
    }

    private static async Task<(Task Pending, RefactoringPreviewDialog Preview)> StartRenameAsync(
        TestWindow host, EditorDocumentViewModel declaration)
    {
        var pending = await RequestRenameAsync(host, declaration);

        await WaitUntilAsync(() => host.Window.OwnedWindows.OfType<RefactoringPreviewDialog>().Any(window => window.IsVisible));
        var preview = Assert.Single(host.Window.OwnedWindows.OfType<RefactoringPreviewDialog>(), window => window.IsVisible);
        Assert.True(preview.CanApply);
        return (pending, preview);
    }

    private static async Task<Task> RequestRenameAsync(TestWindow host, EditorDocumentViewModel declaration)
    {
        var editor = host.Window.CurrentEditorForTests();
        Assert.NotNull(editor);
        editor.CaretOffset = declaration.Text.IndexOf("Price()", StringComparison.Ordinal) + 2;
        var rename = typeof(MainWindow).GetMethod("RenameSymbolAsync", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(rename);
        var pending = Assert.IsAssignableFrom<Task>(rename.Invoke(host.Window, null));

        await WaitUntilAsync(() => host.Window.OwnedWindows.Any(window => window.IsVisible));
        var prompt = Assert.Single(host.Window.OwnedWindows, window => window.IsVisible);
        var nameBox = Assert.Single(prompt.GetVisualDescendants().OfType<TextBox>());
        nameBox.Text = "UpdatedPrice";
        var confirm = Assert.Single(prompt.GetVisualDescendants().OfType<Button>(), button => button.IsDefault);
        confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        return pending;
    }

    private static void Accept(RefactoringPreviewDialog preview)
    {
        var button = Assert.Single(preview.GetVisualDescendants().OfType<Button>(), candidate => candidate.IsDefault);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 1000; attempt++)
        {
            if (condition())
                return;

            await Task.Delay(20);
        }

        Assert.Fail("The expected rename dialog did not appear.");
    }

    private (string Solution, string Declaration, string Consumer) WriteSolution()
    {
        var firstDirectory = Directory.CreateDirectory(Path.Combine(_root, "First")).FullName;
        var secondDirectory = Directory.CreateDirectory(Path.Combine(_root, "Second")).FullName;
        File.WriteAllText(Path.Combine(firstDirectory, "First.vbproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework><RootNamespace></RootNamespace></PropertyGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(secondDirectory, "Second.vbproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework><RootNamespace></RootNamespace></PropertyGroup>
              <ItemGroup><ProjectReference Include="../First/First.vbproj" /></ItemGroup>
            </Project>
            """);
        var declaration = Path.Combine(firstDirectory, "Calculator.vb");
        var consumer = Path.Combine(secondDirectory, "Consumer.vb");
        File.WriteAllText(declaration, DeclarationSource);
        File.WriteAllText(consumer, ConsumerSource);
        var solution = Path.Combine(_root, "Workspace.slnx");
        File.WriteAllText(solution, """
            <Solution><Project Path="First/First.vbproj" /><Project Path="Second/Second.vbproj" /></Solution>
            """);
        return (solution, declaration, consumer);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("BASALT_SETTINGS", _previousSettings);
        ScratchFolder.Delete(_root);
    }
}
