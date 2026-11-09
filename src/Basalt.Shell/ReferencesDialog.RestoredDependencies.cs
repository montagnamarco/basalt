using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Basalt.Core.Localization;

namespace Basalt.Shell;

public sealed partial class ReferencesDialog
{
    private Button BuildRestoredDependenciesButton()
    {
        var button = new Button
        {
            Content = Localizer.Get(StringKeys.ReferencesRestoredDependencies),
            HorizontalAlignment = HorizontalAlignment.Left
        };
        AutomationProperties.SetAutomationId(button, "RestoredDependencies");
        AutomationProperties.SetName(button, Localizer.Get(StringKeys.ReferencesRestoredDependencies));
        button.Click += async (_, _) => await new RestoredDependenciesDialog(_projectPath).ShowDialog(this);
        return button;
    }
}
