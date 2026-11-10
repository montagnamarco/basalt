using Avalonia;
using Forms = System.Windows.Forms;

namespace Basalt.Shell.Controls;

public sealed partial class WinFormsDesignSurface
{
    private bool TryNavigateTabHeader(Forms.Control? hit, Point at)
    {
        if (hit is not Forms.TabControl tabs) return false;

        var bounds = BoundsOnHost(tabs);
        var local = new System.Drawing.Point(
            (int)Math.Floor(at.X - bounds.X - tabs.NonClient.Left),
            (int)Math.Floor(at.Y - bounds.Y - tabs.NonClient.Top));

        for (var index = 0; index < tabs.TabPages.Count; index++)
        {
            if (!tabs.GetTabRect(index).Contains(local)) continue;

            // Navigate through the designer rather than forwarding input to live controls.
            Select(tabs.TabPages[index]);
            RefreshForm();
            return true;
        }

        return false;
    }

    private static bool RevealContainingTabPages(Forms.Control? control)
    {
        if (control is null) return false;

        var changed = RevealContainingTabPages(control.Parent);
        if (control is not Forms.TabPage page || page.Parent is not Forms.TabControl tabs
            || ReferenceEquals(tabs.SelectedTab, page)) return changed;

        // Preview controls are rebuilt after edits; selection restores navigation without changing startup code.
        tabs.SelectedTab = page;
        return true;
    }
}
