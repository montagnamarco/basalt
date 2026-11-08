using System.Runtime.CompilerServices;
using Basalt.Core.Model;
using Basalt.Workspace;
using Microsoft.CodeAnalysis;

namespace Basalt.Tests;

public sealed class FormattingLifetimeTests
{
    private const string Source = "Module Program\nSub Main()\nDim count As Integer=1\nEnd Sub\nEnd Module\n";

    [Fact]
    public async Task CompletedRequestsDoNotAccumulateProjectsInTheWorkspace()
    {
        using var service = new RoslynFormattingService();
        await service.FormatAsync(Source, SourceLanguage.VisualBasic);
        await service.FormatLineAsync(Source, SourceLanguage.VisualBasic, Source.IndexOf("Dim", StringComparison.Ordinal));
        await service.GetIndentationAsync(Source, SourceLanguage.VisualBasic, Source.Length);
        await FormatRequestAsync(service, completeLine: true);

        Assert.Empty(Workspace(service).CurrentSolution.ProjectIds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnInFlightDocumentCanFinishAfterDisposalOnAnotherThread(bool completeLine)
    {
        using var service = new RoslynFormattingService();
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var formattingThread = 0;
        service.ScratchProjectCreatedForTests = () =>
        {
            formattingThread = Environment.CurrentManagedThreadId;
            entered.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(30)))
                throw new TimeoutException("The test did not release document creation.");
        };
        var formatting = FormatRequestAsync(service, completeLine);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.NotEqual(formattingThread, Environment.CurrentManagedThreadId);
            service.Dispose();
            release.Set();

            var result = await formatting.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(result.Changed);
            Assert.Contains("        Dim count As Integer = 1", result.Text, StringComparison.Ordinal);
        }
        finally
        {
            release.Set();
            if (!formatting.IsCompleted)
                await formatting.WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    private static async Task<(string Text, bool Changed)> FormatRequestAsync(
        RoslynFormattingService service, bool completeLine)
    {
        if (completeLine)
        {
            var caret = Source.IndexOf("\n", Source.IndexOf("Dim", StringComparison.Ordinal), StringComparison.Ordinal);
            var completed = await service.CompleteLineAsync(Source, SourceLanguage.VisualBasic, caret);
            return (completed.Text, completed.Changed);
        }

        var formatted = await service.FormatAsync(Source, SourceLanguage.VisualBasic);
        return (formatted.Text, formatted.Changed);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_workspace")]
    private static extern ref AdhocWorkspace Workspace(RoslynFormattingService service);
}
