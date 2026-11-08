using System.Windows.Forms;
using System.Windows.Forms.Internal.Hosting;

namespace Basalt.Forms.Tests.Dialogs;

[Collection(SharedStateCollection.Name)]
public sealed class FileDialogValidationCompatibilityTests
{
    [Fact]
    public void Cancelling_FileOk_reopens_the_picker_with_the_selected_name()
    {
        using var swap = PickerSwap.Create();
        using var files = new TemporaryFiles();
        var firstFile = files.CreateFile("first.txt");
        var acceptedFile = files.CreateFile("accepted.txt");
        swap.Picker.OpenSelections.Enqueue([firstFile]);
        swap.Picker.OpenSelections.Enqueue([acceptedFile]);
        using var dialog = new OpenFileDialog();
        var fileOkCalls = 0;
        dialog.FileOk += (_, args) => args.Cancel = fileOkCalls++ == 0;

        var result = dialog.ShowDialog();

        Assert.Equal(DialogResult.OK, result);
        Assert.Equal(2, swap.Picker.OpenRequests.Count);
        Assert.Equal(firstFile, swap.Picker.OpenRequests[1].SuggestedFileName);
        Assert.Equal(acceptedFile, dialog.FileName);
        Assert.Equal(2, fileOkCalls);
    }

    [Fact]
    public void Invalid_selection_reopens_the_picker_with_the_selected_name()
    {
        using var swap = PickerSwap.Create();
        using var files = new TemporaryFiles();
        var missingFile = files.PathFor("missing.txt");
        var acceptedFile = files.CreateFile("accepted.txt");
        swap.Picker.OpenSelections.Enqueue([missingFile]);
        swap.Picker.OpenSelections.Enqueue([acceptedFile]);
        using var dialog = new OpenFileDialog();

        var result = dialog.ShowDialog();

        Assert.Equal(DialogResult.OK, result);
        Assert.Equal(2, swap.Picker.OpenRequests.Count);
        Assert.Equal(missingFile, swap.Picker.OpenRequests[1].SuggestedFileName);
        Assert.Equal(acceptedFile, dialog.FileName);
        Assert.Equal(
            [new ValidationRecord(missingFile, FileDialogValidationError.FileNotFound)],
            swap.Picker.ValidationErrors);
    }

    [Fact]
    public void Multiselect_validation_names_the_file_that_failed()
    {
        using var swap = PickerSwap.Create();
        using var files = new TemporaryFiles();
        var acceptedFile = files.CreateFile("accepted.txt");
        var missingFile = files.PathFor("missing.txt");
        swap.Picker.OpenSelections.Enqueue([acceptedFile, missingFile]);
        using var dialog = new OpenFileDialog { Multiselect = true };

        Assert.Equal(DialogResult.Cancel, dialog.ShowDialog());
        Assert.Equal(
            [new ValidationRecord(missingFile, FileDialogValidationError.FileNotFound)],
            swap.Picker.ValidationErrors);
    }

    [Fact]
    public void Explicit_picker_cancellation_ends_the_retry_loop()
    {
        using var swap = PickerSwap.Create();
        using var files = new TemporaryFiles();
        swap.Picker.OpenSelections.Enqueue([]);
        swap.Picker.OpenSelections.Enqueue([files.CreateFile("unused.txt")]);
        using var dialog = new OpenFileDialog();

        var result = dialog.ShowDialog();

        Assert.Equal(DialogResult.Cancel, result);
        Assert.Single(swap.Picker.OpenRequests);
        Assert.Equal(string.Empty, dialog.FileName);
    }

    [Fact]
    public void CheckWriteAccess_rejects_a_read_only_file_without_truncating_it()
    {
        using var swap = PickerSwap.Create();
        using var files = new TemporaryFiles();
        var readOnlyFile = files.CreateFile("readonly.txt");
        var contents = "keep this data";
        File.WriteAllText(readOnlyFile, contents);
        var originalAttributes = File.GetAttributes(readOnlyFile);
        File.SetAttributes(readOnlyFile, originalAttributes | FileAttributes.ReadOnly);

        try
        {
            if (CanOpenForWriting(readOnlyFile))
            {
                Assert.Skip("This environment allows writes to a file marked read-only.");
            }

            swap.Picker.SaveSelections.Enqueue(readOnlyFile);
            swap.Picker.SaveSelections.Enqueue(null);
            using var dialog = new SaveFileDialog { CheckWriteAccess = true };

            var result = dialog.ShowDialog();

            Assert.Equal(DialogResult.Cancel, result);
            Assert.Equal(2, swap.Picker.SaveRequests.Count);
            Assert.Equal(readOnlyFile, swap.Picker.SaveRequests[1].SuggestedFileName);
            Assert.Equal(contents, File.ReadAllText(readOnlyFile));
            Assert.Equal(
                [new ValidationRecord(readOnlyFile, FileDialogValidationError.WriteAccessDenied)],
                swap.Picker.ValidationErrors);
        }
        finally
        {
            File.SetAttributes(readOnlyFile, originalAttributes);
            File.Delete(readOnlyFile);
        }
    }

    [Fact]
    public void CheckWriteAccess_probe_removes_a_new_file_before_returning_ok()
    {
        using var swap = PickerSwap.Create();
        using var files = new TemporaryFiles();
        var newFile = files.PathFor("new-file.txt");
        swap.Picker.SaveSelections.Enqueue(newFile);
        using var dialog = new SaveFileDialog { CheckWriteAccess = true };

        var result = dialog.ShowDialog();

        Assert.Equal(DialogResult.OK, result);
        Assert.False(File.Exists(newFile));
        Assert.Equal(newFile, dialog.FileName);
        Assert.Empty(swap.Picker.CreateConfirmationPaths);
        using (dialog.OpenFile())
        {
        }

        File.Delete(newFile);
    }

    [Fact]
    public void CreatePrompt_reopens_after_no_and_accepts_after_yes()
    {
        using var swap = PickerSwap.Create();
        using var files = new TemporaryFiles();
        var newFile = files.PathFor("new-file.txt");
        swap.Picker.SaveSelections.Enqueue(newFile);
        swap.Picker.SaveSelections.Enqueue(newFile);
        swap.Picker.CreateConfirmations.Enqueue(false);
        swap.Picker.CreateConfirmations.Enqueue(true);
        using var dialog = new SaveFileDialog { CreatePrompt = true };

        var result = dialog.ShowDialog();

        Assert.Equal(DialogResult.OK, result);
        Assert.Equal(2, swap.Picker.SaveRequests.Count);
        Assert.Equal(newFile, swap.Picker.SaveRequests[1].SuggestedFileName);
        Assert.Equal([newFile, newFile], swap.Picker.CreateConfirmationPaths);
        Assert.Equal(newFile, dialog.FileName);
    }

    private sealed class TemporaryFiles : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), $"basalt-file-dialog-{Guid.NewGuid():N}");

        public string PathFor(string fileName)
        {
            Directory.CreateDirectory(_directory);

            return Path.Combine(_directory, fileName);
        }

        public string CreateFile(string fileName)
        {
            var path = PathFor(fileName);
            File.WriteAllText(path, "test");

            return path;
        }

        public void Dispose()
        {
            if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
        }
    }

    private static bool CanOpenForWriting(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private sealed class PickerSwap : IDisposable
    {
        private readonly IFilePickerService _previous = FilePickers.Current;

        private PickerSwap()
        {
            Picker = new FakeFilePickerService();
            FilePickers.Current = Picker;
        }

        public FakeFilePickerService Picker { get; }

        public static PickerSwap Create() => new();

        public void Dispose() => FilePickers.Current = _previous;
    }

    private sealed class FakeFilePickerService : IFilePickerService
    {
        public Queue<string[]?> OpenSelections { get; } = new();

        public Queue<string?> SaveSelections { get; } = new();

        public List<FilePickerRequest> OpenRequests { get; } = [];

        public List<FilePickerRequest> SaveRequests { get; } = [];

        public Queue<bool> CreateConfirmations { get; } = new();

        public List<string> CreateConfirmationPaths { get; } = [];

        public List<ValidationRecord> ValidationErrors { get; } = [];

        public string[] PickOpenFiles(HostWindow? owner, FilePickerRequest request)
        {
            OpenRequests.Add(request);

            return OpenSelections.TryDequeue(out var paths) ? paths ?? [] : [];
        }

        public string? PickSaveFile(HostWindow? owner, FilePickerRequest request)
        {
            SaveRequests.Add(request);

            return SaveSelections.TryDequeue(out var path) ? path : null;
        }

        public string[] PickFolders(HostWindow? owner, FolderPickerRequest request) => [];

        public void ShowValidationError(HostWindow? owner, string path, FileDialogValidationError error) =>
            ValidationErrors.Add(new ValidationRecord(path, error));

        public bool ConfirmCreateFile(HostWindow? owner, string path)
        {
            CreateConfirmationPaths.Add(path);

            return CreateConfirmations.TryDequeue(out var result) ? result : true;
        }
    }

    private sealed record ValidationRecord(string Path, FileDialogValidationError Error);
}
