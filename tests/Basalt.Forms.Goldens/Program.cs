using System.Drawing;
using System.Drawing.Imaging;
using System.Text.Json;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using System.Windows.Forms.VisualStyles;
using Basalt.Forms.Goldens;

internal static class Program
{
    [STAThread]
    private static int Main()
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.WriteLine("The reference behaviour comes from Windows' own System.Windows.Forms: run this on Windows.");
            return 1;
        }

        // The classic (Windows 2000) theme, not a visual-styles one: Basalt.Forms repaints the classic
        // look, so the two sides can only agree pixel for pixel while Windows itself paints that way.
        // EnableVisualStyles is never called.
        Application.SetHighDpiMode(HighDpiMode.DpiUnaware);
        Application.VisualStyleState = VisualStyleState.NoneEnabled;

        var output = Path.Combine(AppContext.BaseDirectory, "goldens");
        Directory.CreateDirectory(output);

        WriteEnvironmentMetadata(output);
        RecordVisualScenarios(output);
        RecordBehaviourScenarios(output);

        Console.WriteLine($"Written to {output}");
        return 0;
    }

    private static void WriteEnvironmentMetadata(string output)
    {
        using var metadataControl = new Control();
        metadataControl.CreateControl();

        var metadata = new
        {
            Runtime = RuntimeInformation.FrameworkDescription,
            OperatingSystem = RuntimeInformation.OSDescription,
            Architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            WindowsFormsAssembly = typeof(Control).Assembly.FullName,
            WindowsFormsVersion = typeof(Control).Assembly.GetName().Version?.ToString(),
            DrawingAssembly = typeof(Bitmap).Assembly.FullName,
            Culture = System.Globalization.CultureInfo.CurrentCulture.Name,
            UserInteractive = SystemInformation.UserInteractive,
            ApartmentState = Thread.CurrentThread.GetApartmentState().ToString(),
            DeviceDpi = metadataControl.DeviceDpi,
            Theme = "Classic",
            Palette = new
            {
                Control = SystemColors.Control.ToArgb(),
                ControlDark = SystemColors.ControlDark.ToArgb(),
                ControlLight = SystemColors.ControlLight.ToArgb(),
                Window = SystemColors.Window.ToArgb(),
                WindowText = SystemColors.WindowText.ToArgb(),
            },
        };
        File.WriteAllText(
            Path.Combine(output, "environment.json"),
            JsonSerializer.Serialize(metadata, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static void RecordBehaviourScenarios(string output)
    {
        var behaviour = new Dictionary<string, IReadOnlyList<string>>();

        foreach (var scenario in Scenarios.All)
        {
            try
            {
                behaviour[scenario.Name] = scenario.Run();
            }
            catch (Exception exception)
            {
                // A scenario that throws on real Windows is still a result: the test compares the
                // exception's type the same way it compares any other recorded line.
                behaviour[scenario.Name] = [$"throws {exception.GetType().Name}"];
            }

            Console.WriteLine(scenario.Name);
        }

        File.WriteAllText(
            Path.Combine(output, "behaviour.json"),
            JsonSerializer.Serialize(behaviour, new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>
    /// Renders every VisualScenarios entry with classic-theme System.Windows.Forms and writes, under
    /// <paramref name="outputRoot"/>/visual, one PNG per scenario plus a manifest.json the tests read
    /// to know each PNG's size and which of its rectangles hold rasterised text.
    /// </summary>
    private static void RecordVisualScenarios(string outputRoot)
    {
        var visualOutput = Path.Combine(outputRoot, "visual");
        Directory.CreateDirectory(visualOutput);

        var manifest = new List<VisualManifestEntry>();

        foreach (var scenario in VisualScenarios.All)
        {
            using var bitmap = VisualScenarios.RenderHosted(scenario);
            bitmap.Save(Path.Combine(visualOutput, $"{scenario.Name}.png"), ImageFormat.Png);

            var textRectangles = scenario.TextRectangles
                .Select(rectangle => new VisualManifestRectangle(rectangle.X, rectangle.Y, rectangle.Width, rectangle.Height))
                .ToArray();
            manifest.Add(new VisualManifestEntry(scenario.Name, scenario.Size.Width, scenario.Size.Height, textRectangles));

            Console.WriteLine($"visual/{scenario.Name}");
        }

        File.WriteAllText(
            Path.Combine(visualOutput, "manifest.json"),
            JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
    }
}

/// <summary>One VisualScenarios entry, as manifest.json records it: no Func, no Control, just data.</summary>
internal sealed record VisualManifestEntry(string Name, int Width, int Height, VisualManifestRectangle[] TextRectangles);

/// <summary>A text rectangle in control coordinates, plain enough to round trip through JSON.</summary>
internal sealed record VisualManifestRectangle(int X, int Y, int Width, int Height);
