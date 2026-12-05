using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Basalt.Core.Localization;

namespace Basalt.Shell.Controls;

internal static class DesignerSurfaceAccessibility
{
    internal static void Initialize(Control surface, string nameKey)
    {
        AutomationProperties.SetName(surface, Localizer.Get(nameKey));
        AutomationProperties.SetHelpText(surface, Localizer.Get(StringKeys.DesignerSurfaceKeyboardHelp));
        UpdateSelection(surface, 0, null);
    }

    internal static void UpdateSelection(Control surface, int count, string? name)
    {
        var status = count switch
        {
            0 => Localizer.Get(StringKeys.DesignerSurfaceNoSelection),
            1 => Localizer.Get(StringKeys.DesignerSurfaceSelection, name),
            _ => Localizer.Get(StringKeys.DesignerSurfaceMultipleSelection, count),
        };
        var previous = AutomationProperties.GetItemStatus(surface);
        if (string.Equals(previous, status, StringComparison.Ordinal)) return;

        AutomationProperties.SetItemStatus(surface, status);
    }

    internal static void RequestPropertiesIfTabCannotLeave(Control surface, KeyEventArgs key, Action? showProperties)
    {
        if (showProperties is null || key.Key != Key.Tab || !surface.IsKeyboardFocusWithin
            || key.KeyModifiers is not (KeyModifiers.Control or (KeyModifiers.Control | KeyModifiers.Shift)))
            return;

        // The dock can wrap Tab back to the design surface. Let Avalonia try its normal navigation first.
        Dispatcher.UIThread.Post(() =>
        {
            if (surface.IsKeyboardFocusWithin)
                showProperties();
        }, DispatcherPriority.Input);
    }
}
