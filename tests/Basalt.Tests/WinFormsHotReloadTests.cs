using System.Text;
using Avalonia.Headless.XUnit;
using Basalt.Core.Platform;
using Basalt.Shell.ViewModels;
using Basalt.Workspace;

namespace Basalt.Tests;

[Collection(WindowsDesktopCollection.Name)]
public sealed class WinFormsHotReloadTests
{
    [AvaloniaFact(Timeout = 240_000)]
    public async Task PackagedVisualStudioFormTakesASavedEditInTheSameNet11Process()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows()
            || Environment.GetEnvironmentVariable("BASALT_TEST_INTERACTIVE_WINFORMS") != "1",
            "The portable WinForms child needs an interactive display.");
        Assert.SkipWhen(Environment.Version.Major < 11, "This test uses the .NET 11 desktop profile.");

        var packages = BasaltWinFormsPackages.TryFind();
        if (Environment.GetEnvironmentVariable("BASALT_VERIFY_NATIVE_ASSETS") == "1")
            Assert.NotNull(packages);
        else
            Assert.SkipWhen(packages is null, "The shipped WinForms packages are required.");

        const string sample = "formatting-utility";
        using var copy = WindowsDesktopSamples.CopyFixture(sample);
        var project = Path.Combine(copy.Root, WindowsDesktopSamples.Projects[sample]);
        var solution = Path.ChangeExtension(project, ".sln");
        var directory = Path.GetDirectoryName(project)!;
        var source = Path.Combine(directory, "Form1.vb");
        var marker = Path.Combine(directory, "bin", "basalt", "Debug", "net11.0", "hot-reload-marker.txt");
        await File.WriteAllTextAsync(project, (await File.ReadAllTextAsync(project))
            .Replace("net6.0-windows", "net11.0-windows", StringComparison.Ordinal));
        await AddTimerProbeAsync(source);
        var untouched = new[] { solution, project, Path.Combine(directory, "Form1.Designer.vb"),
            Path.Combine(directory, "Resources.resx") }.ToDictionary(path => path, File.ReadAllBytes);

        var previousSources = Environment.GetEnvironmentVariable(BasaltSourceRoot.EnvironmentVariable);
        Environment.SetEnvironmentVariable(BasaltSourceRoot.EnvironmentVariable, copy.Root);
        try
        {
            using var host = new TestWindow();
            var model = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
            model.FormatOnSave = false;
            await model.OpenSolutionAsync(solution);
            Assert.Contains(model.Diagnostics, diagnostic => diagnostic.Id == RoslynLanguageService.MissingReferencesDiagnosticId);
            await model.OpenFileAsync(source);
            try
            {
                await model.RunCommand.ExecuteAsync(null);
                await WaitForAsync(model, () => ReadMarker(marker).EndsWith("|before", StringComparison.Ordinal)
                    && model.HotReloadIsConnectedForTests == true);
                var originalProcess = ReadMarker(marker).Split('|')[0];

                var document = Assert.IsType<EditorDocumentViewModel>(model.ActiveDocument);
                document.Text = document.Text.Replace("Return \"before\"", "Return \"after\"", StringComparison.Ordinal);
                Assert.True(document.IsModified);
                await model.SaveCommand.ExecuteAsync(null);

                await WaitForAsync(model, () => ReadMarker(marker) == $"{originalProcess}|after");
                Assert.All(untouched, file => Assert.Equal(file.Value, File.ReadAllBytes(file.Key)));
            }
            finally
            {
                if (model.StopRunCommand.CanExecute(null)) model.StopRunCommand.Execute(null);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(BasaltSourceRoot.EnvironmentVariable, previousSources);
        }
    }

    private static async Task AddTimerProbeAsync(string source)
    {
        var text = await File.ReadAllTextAsync(source);
        const string loadHandler = "    Private Sub Form1_Load(sender As Object, e As EventArgs) Handles MyBase.Load";
        Assert.Contains(loadHandler, text, StringComparison.Ordinal);
        const string timer = """
                Private ReadOnly _probeTimer As New System.Windows.Forms.Timer With {.Interval = 150}

                Private Sub RecordHotReloadProbe(sender As Object, e As EventArgs)
                    Dim path = System.IO.Path.Combine(AppContext.BaseDirectory, "hot-reload-marker.txt")
                    System.IO.File.WriteAllText(path, Environment.ProcessId.ToString() & "|" & ProbeValue())
                End Sub

                Private Function ProbeValue() As String
                    Return "before"
                End Function

            """;
        var instrumented = text.Replace(loadHandler, timer + loadHandler
            + "\n        AddHandler _probeTimer.Tick, AddressOf RecordHotReloadProbe\n        _probeTimer.Start()",
            StringComparison.Ordinal);
        await File.WriteAllTextAsync(source, instrumented, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
    }

    private static string ReadMarker(string path)
    {
        try { return File.ReadAllText(path); }
        catch (IOException) { return ""; }
    }

    private static async Task WaitForAsync(MainWindowViewModel model, Func<bool> ready)
    {
        var deadline = DateTime.UtcNow.AddSeconds(35);
        while (!ready() && DateTime.UtcNow < deadline)
            await Task.Delay(50);

        Assert.True(ready(), string.Join(Environment.NewLine, model.BuildOutput));
    }
}
