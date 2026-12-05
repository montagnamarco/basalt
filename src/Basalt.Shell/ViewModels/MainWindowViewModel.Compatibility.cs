using Basalt.Core.Localization;
using Basalt.Core.Platform;
using Basalt.Workspace;

namespace Basalt.Shell.ViewModels;

/// <summary>
/// The Visual Studio Windows desktop retargeting as the window sees it: one
/// session shared by every service that touches the projects.
/// </summary>
public sealed partial class MainWindowViewModel
{
    /// <summary>
    /// What Windows desktop projects of the opened solution are retargeted
    /// with. One session for Roslyn, restore, build, clean, run and tests, so
    /// they cannot disagree about where the output is or which framework it is.
    /// </summary>
    internal WindowsDesktopCompatibilitySession Compatibility { get; } = new();

    private void ShareCompatibilitySession()
    {
        _languageService.Compatibility = Compatibility;
        _buildService.Compatibility = Compatibility;
        _runService.Compatibility = Compatibility;
    }

    /// <summary>The sessions the VM's own services use. For tests.</summary>
    internal IReadOnlyList<WindowsDesktopCompatibilitySession> ServiceSessionsForTests =>
        [_languageService.Compatibility, _buildService.Compatibility, _runService.Compatibility];

    /// <summary>
    /// Explains in the Output panel when the Windows Forms compatibility layer is unavailable.
    /// </summary>
    private async Task ReportWindowsDesktopAvailabilityAsync(string path)
    {
        var retargeting = await Compatibility.GetAsync(path).ConfigureAwait(true);
        ReportWindowsDesktopAvailability(retargeting);
    }

    private void ReportWindowsDesktopAvailability(WindowsDesktopRetargeting retargeting)
    {
        foreach (var project in retargeting.ProjectsDeclaringComReferences)
            AppendOutput(Localizer.Get(StringKeys.BuildWindowsComReferenceDeclared, project));

        foreach (var project in retargeting.ProjectsDeclaringWpf)
            AppendOutput(Localizer.Get(StringKeys.BuildWindowsWpfDeclared, project));

        if (retargeting.MissingCompatibilityFile is { } path)
            AppendOutput(Localizer.Get(StringKeys.BuildWindowsDesktopCompatibilityFileMissing, path));
        else if (retargeting.MissingPackageArchive is { } archive)
            AppendOutput(Localizer.Get(StringKeys.BuildWindowsDesktopPackageMissing, archive));
        else if (retargeting.SourcesMissing)
            AppendOutput(MissingWindowsDesktopSourcesMessage);
    }

    private async Task ReportLegacyWindowsFormsProjectsAsync(string path)
    {
        var retargeting = await Compatibility.ResolveAsync(path).ConfigureAwait(true);
        ReportLegacyWindowsFormsProjects(retargeting);
    }

    private void ReportLegacyWindowsFormsProjects(WindowsDesktopRetargeting retargeting)
    {
        foreach (var project in retargeting.LegacyWindowsFormsProjects)
        {
            AppendOutput(Localizer.Get(StringKeys.BuildLegacyWindowsFormsProject, project));
        }
    }

    private static string MissingWindowsDesktopSourcesMessage =>
        Localizer.Get(StringKeys.BuildWindowsDesktopSourcesMissing,
            BasaltSourceRoot.EnvironmentVariable, BasaltWinFormsPackages.SourceVariable);
}
