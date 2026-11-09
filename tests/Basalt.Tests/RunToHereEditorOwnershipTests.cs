using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using Basalt.Core.Services;
using Basalt.Shell;
using Basalt.Shell.Controls;
using Basalt.Shell.ViewModels;
using StackFrame = Basalt.Core.Services.StackFrame;

namespace Basalt.Tests;

public sealed class RunToHereEditorOwnershipTests
{
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContextMenuUsesItsOwnEditorPathAndRejectsClosedEditor(bool closed)
    {
        var directory = Directory.CreateTempSubdirectory("basalt-run-to-here-").FullName;
        var firstPath = Path.Combine(directory, "First.vb");
        var secondPath = Path.Combine(directory, "Second.vb");
        await File.WriteAllTextAsync(firstPath, "Module First\nSub Main()\nDim x = 1\nEnd Sub\nEnd Module\n");
        await File.WriteAllTextAsync(secondPath, "Module Second\nEnd Module\n");
        try
        {
            using var host = new TestWindow();
            var viewModel = (MainWindowViewModel)host.Window.DataContext!;
            await viewModel.OpenFileAsync(firstPath);
            await host.SettleAsync();
            var firstEditor = Assert.Single(host.Window.GetVisualDescendants().OfType<CodeEditor>());
            var text = Assert.Single(firstEditor.GetVisualDescendants().OfType<TextEditor>());
            text.CaretOffset = text.Document.GetOffset(3, 1);
            await viewModel.OpenFileAsync(secondPath);
            await host.SettleAsync();
            Assert.Equal(secondPath, viewModel.ActiveDocument!.FilePath);

            var debug = (DebugSession)typeof(MainWindow)
                .GetField("_debug", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(host.Window)!;
            var service = new PausedDebugService();
            await debug.StartWithAsync(service, "synthetic.dll", null);
            try
            {
                if (closed) viewModel.CloseDocument(firstEditor.Document);
                firstEditor.EditorMenu.Items[EditorCommand.RunToHere]
                    .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                if (closed)
                {
                    await host.SettleAsync(2);
                    Assert.Empty(debug.BreakpointsIn(firstPath));
                    Assert.Empty(debug.BreakpointsIn(secondPath));
                    Assert.Equal(0, service.Continues);
                    return;
                }
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (service.Continues == 0)
                {
                    Dispatcher.UIThread.RunJobs();
                    await Task.Delay(10, timeout.Token);
                }
                Assert.Contains(debug.BreakpointsIn(firstPath), breakpoint => breakpoint.Line == 3);
                Assert.Empty(debug.BreakpointsIn(secondPath));
                Assert.Equal(1, service.Continues);
            }
            finally { await debug.StopAsync(); }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private sealed class PausedDebugService : IDebugSessionService
    {
        public int Continues { get; private set; }
        public bool IsRunning => true;
        public bool IsPaused => true;
        public event EventHandler<StackFrame>? Paused { add { } remove { } }
        public event EventHandler? Resumed { add { } remove { } }
        public event EventHandler<int>? Exited { add { } remove { } }
        public event EventHandler<string>? OutputReceived { add { } remove { } }
        public event EventHandler? Started { add { } remove { } }
        public event EventHandler<Exception>? Faulted { add { } remove { } }
        public Task LaunchAsync(string assemblyPath, string? workingDirectory = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task AttachAsync(int processId, CancellationToken ct = default) => Task.CompletedTask;
        public Task SetBreakpointsAsync(string filePath, IReadOnlyList<Breakpoint> breakpoints, CancellationToken ct = default) => Task.CompletedTask;
        public Task ContinueAsync(CancellationToken ct = default)
        {
            Continues++;
            return Task.CompletedTask;
        }
        public Task PauseAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task StepOverAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task StepIntoAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task StepOutAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<StackFrame>> GetCallStackAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<StackFrame>>([]);
        public Task<IReadOnlyList<VariableValue>> GetLocalsAsync(int frameIndex, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<VariableValue>>([]);
        public Task<string?> EvaluateAsync(string expression, int frameIndex, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<VariableValue>> ExpandAsync(int reference, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<VariableValue>>([]);
        public Task<ReplEvaluation> EvaluateReplAsync(string text, bool isExpression, int frameIndex, CancellationToken ct = default) => Task.FromResult(new ReplEvaluation(false, ""));
        public Task StopAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }
}
