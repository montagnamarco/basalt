using System.Drawing;
using Avalonia.Headless.XUnit;
using Basalt.Forms.Goldens;

namespace Basalt.Forms.Tests;

public class ConformanceSmokeTests
{
    public static TheoryData<string> BehaviourNames() => [.. Scenarios.All.Select(scenario => scenario.Name)];

    public static TheoryData<string> VisualNames() => [.. VisualScenarios.All.Select(scenario => scenario.Name)];

    [AvaloniaTheory]
    [MemberData(nameof(BehaviourNames))]
    public void A_behaviour_scenario_runs_without_an_unexpected_exception(string name)
    {
        var scenario = Scenarios.All.Single(candidate => candidate.Name == name);
        var result = scenario.Run();

        Assert.NotNull(result);
        Assert.NotEmpty(result);
    }

    [AvaloniaTheory]
    [MemberData(nameof(VisualNames))]
    public void A_visual_scenario_renders_pixels_without_an_unexpected_exception(string name)
    {
        var scenario = VisualScenarios.All.Single(candidate => candidate.Name == name);

        using var raster = VisualScenarios.RenderHosted(scenario);

        var paintedPixelCount = CountPaintedPixels(raster);
        Assert.True(paintedPixelCount > 0, $"Visual scenario '{name}' painted no pixels.");
    }

    private static int CountPaintedPixels(Bitmap raster)
    {
        var paintedPixelCount = 0;

        for (var row = 0; row < raster.Height; row++)
        {
            for (var column = 0; column < raster.Width; column++)
            {
                if (raster.GetPixel(column, row).A > 0) paintedPixelCount++;
            }
        }

        return paintedPixelCount;
    }
}

internal static class ConformanceOracleRequirement
{
    internal static string GoldenDirectory =>
        Environment.GetEnvironmentVariable("BASALT_FORMS_GOLDENS_DIRECTORY")
        ?? Path.Combine(AppContext.BaseDirectory, "Goldens");

    private const string RequiredOracleEnvironmentVariable = "BASALT_REQUIRE_FORMS_GOLDENS";

    internal static void SkipIfMissing(string oraclePath, string oracleDescription)
    {
        if (File.Exists(oraclePath)) return;

        var message = $"No recorded {oracleDescription} from Windows yet: see tests/Basalt.Forms.Goldens/README.md.";
        if (string.Equals(Environment.GetEnvironmentVariable(RequiredOracleEnvironmentVariable), "1", StringComparison.Ordinal))
        {
            Assert.Fail($"Required {oracleDescription} oracle is missing at '{oraclePath}'. {message}");
        }

        Assert.Skip(message);
    }
}
