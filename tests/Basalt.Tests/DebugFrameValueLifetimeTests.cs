using System.Reflection;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Basalt.Core.Services;
using Basalt.Shell;
using Basalt.Shell.Controls;
using Basalt.Shell.ViewModels;

namespace Basalt.Tests;

public sealed class DebugFrameValueLifetimeTests
{
    [AvaloniaFact]
    public async Task ConfirmedImmediateAssignmentRefreshesVariablesAndWatch()
    {
        using var host = new TestWindow();
        await host.SettleAsync(2);

        var debug = PrivateField<DebugSession>(host.Window, "_debug");
        var variables = PrivateField<VariablesPanel>(host.Window, "_variables");
        var watch = PrivateField<WatchPanel>(host.Window, "_watch");
        var fake = new FrameValueDebugService();
        var total = "6";
        fake.Locals = _ => Task.FromResult<IReadOnlyList<VariableValue>>(
            [new VariableValue("total", total, "Integer", false)]);
        fake.Evaluate = (_, _) => Task.FromResult<string?>(total);
        fake.Repl = (text, isExpression, frameIndex) =>
        {
            Assert.Equal("total = 17", text);
            Assert.False(isExpression);
            Assert.Equal(0, frameIndex);
            total = "17";
            return Task.FromResult(new ReplEvaluation(true, total));
        };

        watch.Add("total");
        await debug.StartWithAsync(fake, "fake.dll", null);
        fake.RaisePaused(new StackFrame("Top", null, 0));
        await WaitUntilAsync(host, () => watch.Entries.Single().Value == "6");
        Assert.Equal("6", Assert.Single(variables.Nodes).Value.Value);

        var answer = await debug.EvaluateReplAsync("total = 17", isExpression: false);
        await WaitUntilAsync(host, () => watch.Entries.Single().Value == "17");

        Assert.True(answer.Succeeded);
        Assert.Equal("17", Assert.Single(variables.Nodes).Value.Value);
        Assert.Equal(2, fake.Evaluations.Count);
    }

    [AvaloniaFact]
    public async Task WatchStopsABatchWhenItsFrameIsNoLongerWanted()
    {
        var panel = new WatchPanel();
        panel.Add("slow");
        panel.Add("later");

        var oldEvaluation = NewCompletion<string?>();
        var evaluationStarted = NewCompletion();
        var stillWanted = true;
        var evaluations = new List<string>();
        var refresh = panel.RefreshForFrameAsync(expression =>
        {
            evaluations.Add(expression);
            if (expression == "slow")
            {
                evaluationStarted.TrySetResult();
                return oldEvaluation.Task;
            }

            return Task.FromResult<string?>("new-frame-value");
        }, () => stillWanted);

        await evaluationStarted.Task;
        stillWanted = false;
        oldEvaluation.SetResult("old-frame-value");
        await refresh;

        Assert.Equal(new[] { "slow" }, evaluations);
        Assert.All(panel.Entries, entry => Assert.Null(entry.Value));
    }

    [AvaloniaFact]
    public async Task SelectingAFrameClearsValuesAndStopsAStaleWatchBatch()
    {
        using var host = new TestWindow();
        await host.SettleAsync(2);

        var debug = PrivateField<DebugSession>(host.Window, "_debug");
        var callStack = PrivateField<CallStackPanel>(host.Window, "_callStack");
        var variables = PrivateField<VariablesPanel>(host.Window, "_variables");
        var watch = PrivateField<WatchPanel>(host.Window, "_watch");
        var fake = new FrameValueDebugService();
        var oldEvaluation = NewCompletion<string?>();
        fake.Evaluate = (expression, frameIndex) =>
        {
            if (expression == "slow" && frameIndex == 0)
            {
                fake.OldEvaluationStarted.TrySetResult();
                return oldEvaluation.Task;
            }

            return Task.FromResult<string?>($"{expression}@{frameIndex}");
        };
        fake.Locals = frameIndex => Task.FromResult<IReadOnlyList<VariableValue>>(
            [new VariableValue($"frame{frameIndex}", frameIndex.ToString(), "Integer", false)]);

        watch.Add("slow");
        watch.Add("later");
        await debug.StartWithAsync(fake, "fake.dll", null);
        fake.RaisePaused(new StackFrame("Top", null, 0));
        await WaitUntilAsync(host, () => fake.OldEvaluationStarted.Task.IsCompleted);

        Assert.Equal("frame0", Assert.Single(variables.Nodes).Value.Name);
        Assert.All(watch.Entries, entry => Assert.Null(entry.Value));

        callStack.SelectForTests(1);
        Assert.Equal(1, debug.SelectedFrame);
        Assert.Empty(variables.Nodes);
        Assert.All(watch.Entries, entry => Assert.Null(entry.Value));
        await fake.SelectedFrameStackRequested.Task;

        oldEvaluation.SetResult("stale-frame-value");
        await host.SettleAsync(2);

        Assert.Equal(
            new (string Expression, int FrameIndex)[] { ("slow", 0) },
            fake.Evaluations);
        Assert.All(watch.Entries, entry => Assert.Null(entry.Value));

        fake.SelectedFrameStack.SetResult(fake.Frames);
        await WaitUntilAsync(host, () => watch.Entries.All(entry => entry.Value is not null));

        Assert.Equal(
            new (string Expression, int FrameIndex)[] { ("slow", 0), ("slow", 1), ("later", 1) },
            fake.Evaluations);
        Assert.Equal("frame1", Assert.Single(variables.Nodes).Value.Name);
        Assert.Equal(new string?[] { "slow@1", "later@1" }, watch.Entries.Select(entry => entry.Value));
    }

    [AvaloniaFact]
    public async Task LocalsArrivingAfterResumeCannotRepublishTheStoppedFrame()
    {
        using var host = new TestWindow();
        await host.SettleAsync(2);

        var debug = PrivateField<DebugSession>(host.Window, "_debug");
        var callStack = PrivateField<CallStackPanel>(host.Window, "_callStack");
        var variables = PrivateField<VariablesPanel>(host.Window, "_variables");
        var watch = PrivateField<WatchPanel>(host.Window, "_watch");
        var fake = new FrameValueDebugService();
        var pendingLocals = NewCompletion<IReadOnlyList<VariableValue>>();
        fake.Locals = _ =>
        {
            fake.LocalsRequested.TrySetResult();
            return pendingLocals.Task;
        };

        watch.Add("value");
        await debug.StartWithAsync(fake, "fake.dll", null);
        fake.RaisePaused(new StackFrame("Top", null, 0));
        await fake.LocalsRequested.Task;

        fake.RaiseResumed();
        Assert.Empty(callStack.Frames);
        Assert.Empty(variables.Nodes);
        Assert.All(watch.Entries, entry => Assert.Null(entry.Value));

        pendingLocals.SetResult([new VariableValue("stale", "9", "Integer", false)]);
        await host.SettleAsync(2);

        Assert.Empty(variables.Nodes);
        Assert.All(watch.Entries, entry => Assert.Null(entry.Value));
        Assert.Empty(fake.Evaluations);
    }

    [AvaloniaFact]
    public async Task LocalsFromThePreviousFrameAreIgnoredWhileTheNewStackIsLoading()
    {
        using var host = new TestWindow();
        await host.SettleAsync(2);

        var debug = PrivateField<DebugSession>(host.Window, "_debug");
        var callStack = PrivateField<CallStackPanel>(host.Window, "_callStack");
        var variables = PrivateField<VariablesPanel>(host.Window, "_variables");
        var fake = new FrameValueDebugService();
        var oldLocals = NewCompletion<IReadOnlyList<VariableValue>>();
        fake.Locals = frameIndex =>
        {
            if (frameIndex == 0)
            {
                fake.LocalsRequested.TrySetResult();
                return oldLocals.Task;
            }

            return Task.FromResult<IReadOnlyList<VariableValue>>(
                [new VariableValue("caller", "2", "Integer", false)]);
        };

        await debug.StartWithAsync(fake, "fake.dll", null);
        fake.RaisePaused(new StackFrame("Top", null, 0));
        await fake.LocalsRequested.Task;

        callStack.SelectForTests(1);
        Assert.Empty(variables.Nodes);
        await fake.SelectedFrameStackRequested.Task;

        oldLocals.SetResult([new VariableValue("stale", "1", "Integer", false)]);
        await host.SettleAsync(2);
        Assert.Empty(variables.Nodes);

        fake.SelectedFrameStack.SetResult(fake.Frames);
        await WaitUntilAsync(host, () => variables.Nodes.Count == 1);

        Assert.Equal("caller", Assert.Single(variables.Nodes).Value.Name);
    }

    [AvaloniaFact]
    public async Task ExpandedValuesArrivingAfterResumeAreDiscarded()
    {
        using var host = new TestWindow();
        await host.SettleAsync(2);

        var debug = PrivateField<DebugSession>(host.Window, "_debug");
        var variables = PrivateField<VariablesPanel>(host.Window, "_variables");
        var fake = new FrameValueDebugService();
        var pendingChildren = NewCompletion<IReadOnlyList<VariableValue>>();
        fake.Locals = _ => Task.FromResult<IReadOnlyList<VariableValue>>(
            [new VariableValue("root", "{}", "Thing", true) { Reference = 101 }]);
        fake.Expand = reference =>
        {
            Assert.Equal(101, reference);
            fake.ExpansionRequested.TrySetResult();
            return pendingChildren.Task;
        };

        await debug.StartWithAsync(fake, "fake.dll", null);
        fake.RaisePaused(new StackFrame("Top", null, 0));
        await WaitUntilAsync(host, () => variables.Nodes.Count == 1);

        var root = Assert.Single(variables.Nodes);
        var expansion = root.LoadChildrenAsync();
        await fake.ExpansionRequested.Task;

        fake.RaiseResumed();
        pendingChildren.SetResult([new VariableValue("secret", "old", "String", false)]);

        Assert.Empty(await expansion);
        Assert.Empty(root.Children);
        Assert.Empty(variables.Nodes);
    }

    private static T PrivateField<T>(MainWindow window, string name) where T : class =>
        (T)typeof(MainWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;

    private static TaskCompletionSource<T> NewCompletion<T>() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static TaskCompletionSource NewCompletion() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task WaitUntilAsync(TestWindow host, Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }

        Assert.True(condition(), "The debug value operation did not reach its expected point.");
    }

    private sealed class FrameValueDebugService : IDebugSessionService
    {
        private int _stackRequests;

        public IReadOnlyList<StackFrame> Frames { get; } =
        [
            new StackFrame("Top", null, 0),
            new StackFrame("Caller", null, 0)
        ];

        public TaskCompletionSource SelectedFrameStackRequested { get; } = NewCompletion();
        public TaskCompletionSource<IReadOnlyList<StackFrame>> SelectedFrameStack { get; } = NewCompletion<IReadOnlyList<StackFrame>>();
        public TaskCompletionSource OldEvaluationStarted { get; } = NewCompletion();
        public TaskCompletionSource LocalsRequested { get; } = NewCompletion();
        public TaskCompletionSource ExpansionRequested { get; } = NewCompletion();
        public List<(string Expression, int FrameIndex)> Evaluations { get; } = [];

        public Func<int, Task<IReadOnlyList<VariableValue>>> Locals { get; set; } = _ =>
            Task.FromResult<IReadOnlyList<VariableValue>>([]);

        public Func<string, int, Task<string?>> Evaluate { get; set; } = (_, _) => Task.FromResult<string?>(null);

        public Func<string, bool, int, Task<ReplEvaluation>> Repl { get; set; } = (_, _, _) =>
            Task.FromResult(new ReplEvaluation(false, ""));

        public Func<int, Task<IReadOnlyList<VariableValue>>> Expand { get; set; } = _ =>
            Task.FromResult<IReadOnlyList<VariableValue>>([]);

        public bool IsRunning { get; private set; } = true;
        public bool IsPaused { get; private set; }

        public event EventHandler<StackFrame>? Paused;
        public event EventHandler? Resumed;
        public event EventHandler<int>? Exited;
        public event EventHandler<string>? OutputReceived { add { } remove { } }
        public event EventHandler? Started;
        public event EventHandler<Exception>? Faulted { add { } remove { } }

        public void RaisePaused(StackFrame frame)
        {
            IsPaused = true;
            Paused?.Invoke(this, frame);
        }

        public void RaiseResumed()
        {
            IsPaused = false;
            Resumed?.Invoke(this, EventArgs.Empty);
        }

        public Task LaunchAsync(string assemblyPath, string? workingDirectory = null, CancellationToken ct = default)
        {
            Started?.Invoke(this, EventArgs.Empty);
            return Task.CompletedTask;
        }

        public Task AttachAsync(int processId, CancellationToken ct = default) => Task.CompletedTask;
        public Task SetBreakpointsAsync(string filePath, IReadOnlyList<Breakpoint> breakpoints, CancellationToken ct = default) => Task.CompletedTask;
        public Task ContinueAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task PauseAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task StepOverAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task StepIntoAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task StepOutAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task<IReadOnlyList<StackFrame>> GetCallStackAsync(CancellationToken ct = default)
        {
            if (Interlocked.Increment(ref _stackRequests) == 1)
                return Task.FromResult(Frames);

            SelectedFrameStackRequested.TrySetResult();
            return SelectedFrameStack.Task;
        }

        public Task<IReadOnlyList<VariableValue>> GetLocalsAsync(int frameIndex, CancellationToken ct = default) =>
            Locals(frameIndex);

        public Task<string?> EvaluateAsync(string expression, int frameIndex, CancellationToken ct = default)
        {
            Evaluations.Add((expression, frameIndex));
            return Evaluate(expression, frameIndex);
        }

        public Task<IReadOnlyList<VariableValue>> ExpandAsync(int reference, CancellationToken ct = default) =>
            Expand(reference);

        public Task<ReplEvaluation> EvaluateReplAsync(
            string text, bool isExpression, int frameIndex, CancellationToken ct = default) =>
            Repl(text, isExpression, frameIndex);

        public Task StopAsync(CancellationToken ct = default)
        {
            IsRunning = false;
            IsPaused = false;
            Exited?.Invoke(this, 0);
            return Task.CompletedTask;
        }

        public void Dispose() { }
    }
}
