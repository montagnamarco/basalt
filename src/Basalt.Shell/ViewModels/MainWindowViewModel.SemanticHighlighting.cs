namespace Basalt.Shell.ViewModels;

public sealed partial class MainWindowViewModel
{
    // Workspace notifications can originate on a worker; editor subscribers marshal to the dispatcher.
    internal event EventHandler? SemanticContextChanged
    {
        add
        {
            _languageService.SolutionChanged += value;
            _languageService.DocumentTextChanged += value;
        }
        remove
        {
            _languageService.SolutionChanged -= value;
            _languageService.DocumentTextChanged -= value;
        }
    }

    internal Task<IReadOnlyList<(int Start, int Length, string Kind)>> GetEditorNameClassificationsAsync(
        string filePath, string source, CancellationToken token) =>
        _languageService.GetNameClassificationsAsync(filePath, source, token);
}
