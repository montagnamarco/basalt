using Basalt.Core.Localization;
using Basalt.Shell.Controls;

namespace Basalt.Shell;

public partial class MainWindow
{
    private void RestoreBuildConfiguration(string configuration) =>
        Guarded.Run(() => ViewModel.ChangeConfigurationAsync(configuration), ViewModel.WriteOutput, "project");

    private void SelectBuildConfiguration(string configuration)
    {
        var settings = _settingsStore.Load();
        settings.Build.Configuration = configuration;
        _settingsStore.Save(settings);

        RestoreBuildConfiguration(configuration);
        BuildToolbar();
    }

    private void AddBuildPlatformChooser(IdeToolbar toolbar)
    {
        var platforms = ViewModel.BuildPlatforms;
        if (platforms.Count < 2 || ViewModel.BuildPlatform is not { } current) return;

        toolbar.Add(new ToolbarChooser(Localizer.Get(StringKeys.ToolbarBuildPlatform),
            platforms, current, platform => Guarded.Run(
                () => ViewModel.SelectBuildPlatformAsync(platform), ViewModel.WriteOutput, "project")));
    }
}
