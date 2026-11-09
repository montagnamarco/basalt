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
    }
}
