using Basalt.Core.Settings;

namespace Basalt.Shell.Controls;

public sealed partial class CodeEditor
{
    private AppTheme _theme = AppTheme.Light;
    private AppTheme _requestedSyntaxTheme = AppTheme.Light;

    private void InstallThemeTracking()
    {
        ActualThemeVariantChanged += (_, _) =>
        {
            if (_requestedSyntaxTheme == AppTheme.System) ApplySyntaxTheme(AppTheme.System);
        };
    }

    private void ApplySyntaxTheme(AppTheme requested)
    {
        _requestedSyntaxTheme = requested;
        var resolved = requested == AppTheme.System ? SystemTheme() : requested;
        if (resolved == _theme) return;

        _theme = resolved;
        if (_textMate is not null) _textMate.SetTheme(resolved);
        else ApplySyntaxHighlighting();

        _semanticHighlighting?.RefreshTheme();
    }
}
