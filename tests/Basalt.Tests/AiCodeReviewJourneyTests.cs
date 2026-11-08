using Avalonia.Headless.XUnit;
using AvaloniaEdit;
using Basalt.Core.Services;
using Basalt.Core.Settings;
using Basalt.Shell.Controls;
using Basalt.Shell.ViewModels;
using Basalt.Workspace.Ai;

namespace Basalt.Tests;

/// <summary>The review action carries selected VB code through the existing assistant flow.</summary>
public sealed class AiCodeReviewJourneyTests
{
    [AvaloniaFact]
    public async Task ReviewsSelectedVisualBasicCodeWithTheScriptedProvider()
    {
        using var viewModel = new MainWindowViewModel();
        var panel = new AiChatPanel();
        const string selectedCode = "Public Async Function LoadAsync() As Task";
        var source = "Option Strict On\nImports System.Threading.Tasks\n\n"
            + selectedCode + "\n    Await Task.Yield()\nEnd Function";
        var filePath = Path.Combine(Path.GetTempPath(), "Review.vb");
        var document = new EditorDocumentViewModel(filePath, source);
        viewModel.OpenDocuments.Add(document);
        viewModel.ActiveDocument = document;

        var editor = new TextEditor { Text = source };
        var selectionStart = source.IndexOf(selectedCode, StringComparison.Ordinal);
        editor.Select(selectionStart, selectedCode.Length);

        var backend = new ScriptedBackend(ScriptedBackend.Say("No actionable findings."));
        var settings = new AiSettings { Vendor = AiVendor.ChatGpt.ToString() };
        AiRequest? request = null;
        panel.Asked += (_, asked) => request = asked;
        panel.ActionPicker.SelectedIndex = (int)AiAction.Review;
        panel.RequestSend();

        Assert.Equal(AiAction.Review, request!.Action);

        var controller = new AiAssistantController(
            panel,
            viewModel,
            () => settings,
            new ScriptedKeyStore(),
            () => editor,
            _ => { },
            _ => Task.FromResult(false),
            (_, _, _) => backend);

        await controller.AskAsync(request);

        var turn = Assert.Single(backend.Requests);
        var prompt = Assert.Single(turn.Messages).Text;
        Assert.Contains("Review this Visual Basic .NET code", prompt);
        Assert.Contains("without translating or rewriting it in C#", prompt);
        Assert.Contains(selectedCode, prompt);
        Assert.Contains(panel.Entries, entry => entry.Text.Contains("No actionable findings."));
    }

    private sealed class ScriptedKeyStore : IApiKeyStore
    {
        public bool UsesPlatformKeychain => false;

        public string? Get(AiVendor vendor) => "scripted-test-key";

        public bool Set(AiVendor vendor, string apiKey) => true;

        public bool Remove(AiVendor vendor) => true;

        public bool Has(AiVendor vendor) => true;
    }
}
