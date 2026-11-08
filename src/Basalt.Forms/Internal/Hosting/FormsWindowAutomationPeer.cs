using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;

namespace System.Windows.Forms.Internal.Hosting;

internal sealed class FormsWindowAutomationPeer : WindowAutomationPeer, IRootProvider
{
    internal FormsWindowAutomationPeer(HostWindow owner) : base(owner)
    {
    }

    AutomationPeer? IRootProvider.GetFocus()
    {
        var focused = base.GetFocus();
        if (focused?.GetProvider<IEmbeddedRootProvider>() is not { } embedded) return focused;

        return embedded.GetFocus() ?? focused;
    }
}
