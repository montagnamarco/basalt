using Basalt.Core.Localization;
using Forms = System.Windows.Forms;

namespace Basalt.Shell.Controls;

internal sealed partial class WinFormsDesignerView
{
    private void AddTabTasks(List<WinFormsSmartTagItem> items, WinFormsDesignerSession session, Forms.TabControl tabs)
    {
        var page = tabs.SelectedTab;
        items.Add(new WinFormsSmartTagCommand(Localizer.Get(StringKeys.WinFormsSmartTagAddTab),
            () => RunEditAsync(() => AddTabPageAsync(session, tabs))));
        items.Add(new WinFormsSmartTagCommand(Localizer.Get(StringKeys.WinFormsSmartTagRemoveTab),
            () => RunEditAsync(() => RemoveTabPageAsync(session, tabs, page)), Enabled: page is not null));
    }

    private async Task AddTabPageAsync(WinFormsDesignerSession session, Forms.TabControl tabs)
    {
        if (!IsCurrentTabTaskTarget(session, tabs)) return;

        var name = session.NameOf(tabs);
        await session.AddControlAsync(typeof(Forms.TabPage), name);

        if (session.FindControl(name) is not Forms.TabControl rebuiltTabs || rebuiltTabs.TabPages.Count == 0) return;
        _surface.Select(rebuiltTabs.TabPages[rebuiltTabs.TabPages.Count - 1]);
    }

    private Task RemoveTabPageAsync(WinFormsDesignerSession session, Forms.TabControl tabs, Forms.TabPage? page)
    {
        if (!IsCurrentTabTaskTarget(session, tabs) || page is null || !ReferenceEquals(tabs.SelectedTab, page))
            return Task.CompletedTask;

        // The standard delete path also updates companion event handlers and linked Undo.
        return DeleteSelectedControlsAsync([page]);
    }

    private bool IsCurrentTabTaskTarget(WinFormsDesignerSession session, Forms.TabControl tabs) =>
        _attached && ReferenceEquals(_session, session) && ReferenceEquals(_surface.SelectedControl, tabs)
        && ReferenceEquals(session.FindControl(session.NameOf(tabs)), tabs);
}
