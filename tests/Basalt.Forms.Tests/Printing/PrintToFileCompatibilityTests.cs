using System.Drawing.Printing;
using System.Windows.Forms;
using System.Windows.Forms.Internal.Hosting;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;

namespace Basalt.Forms.Tests.Printing;

[Collection(SharedStateCollection.Name)]
public class PrintToFileCompatibilityTests
{
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void Print_prompts_for_a_filename_after_the_print_dialog_and_honors_cancel(bool cancel)
    {
        var previousPickers = FilePickers.Current;
        var path = Path.Combine(Path.GetTempPath(), $"basalt-print-compatibility-{Guid.NewGuid():N}.pdf");
        var picker = new RecordingPicker(cancel ? null : path);
        FilePickers.Current = picker;
        try
        {
            using var document = new PrintDocument();
            using var dialog = new PrintDialog { Document = document, PrintToFile = true };
            Dispatcher.UIThread.Post(() =>
            {
                var form = Application.OpenForms.Cast<Form>().Last();
                ((Button)form.AcceptButton!).PerformClick();
            });

            Assert.Equal(DialogResult.OK, dialog.ShowDialog());
            Assert.Equal(0, picker.SaveCalls);
            var pages = 0;
            document.PrintPage += (_, _) => pages++;

            document.Print();

            Assert.Equal(1, picker.SaveCalls);
            Assert.Equal(cancel ? 0 : 1, pages);
            Assert.Equal(!cancel, File.Exists(path));
            if (!cancel) Assert.Equal("%PDF", File.ReadAllText(path)[..4]);
        }
        finally
        {
            FilePickers.Current = previousPickers;
            File.Delete(path);
        }
    }

    private sealed class RecordingPicker(string? path) : IFilePickerService
    {
        internal int SaveCalls { get; private set; }

        public string[] PickOpenFiles(HostWindow? owner, FilePickerRequest request) => [];

        public string[] PickFolders(HostWindow? owner, FolderPickerRequest request) => [];

        public string? PickSaveFile(HostWindow? owner, FilePickerRequest request)
        {
            SaveCalls++;
            return path;
        }
    }
}
