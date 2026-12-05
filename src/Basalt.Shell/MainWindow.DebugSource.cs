using Basalt.Core.Localization;
using Basalt.Core.Services;
using Basalt.Workspace.Debugging;

namespace Basalt.Shell;

public partial class MainWindow
{
    internal HttpClient? SourceLinkClientForTests { get; set; }

    private async Task<string?> ReadDebugSourceAsync(StackFrame frame, Func<bool>? stillWanted)
    {
        var source = await _debug.ReadEmbeddedSourceAsync(frame);
        if (source is not null || stillWanted?.Invoke() == false) return source;

        var link = await _debug.ReadSourceLinkAsync(frame);
        if (link is null || stillWanted?.Invoke() == false) return null;

        var confirmed = await ConfirmAsync(Localizer.Get(StringKeys.DebugSourceLinkTitle),
            Localizer.Get(StringKeys.DebugSourceLinkPrompt, link.Url.Authority),
            Localizer.Get(StringKeys.DebugSourceLinkDownload));
        if (!confirmed || stillWanted?.Invoke() == false) return null;

        return await SourceLinkDownload.FetchAsync(link, CancellationToken.None, SourceLinkClientForTests);
    }
}
