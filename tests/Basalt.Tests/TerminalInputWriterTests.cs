using System.Text;
using Basalt.Workspace.Terminal;

namespace Basalt.Tests;

/// <summary>Input for a program that may not be reading: the caller never waits and the order is kept.</summary>
public sealed class TerminalInputWriterTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task AProgramThatDoesNotReadDoesNotHoldTheCaller()
    {
        using var reads = new ManualResetEventSlim();
        var written = new StringBuilder();
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var writer = new TerminalInputWriter(bytes =>
        {
            reads.Wait(Limit);
            written.Append(Encoding.UTF8.GetString(bytes));
            if (written.Length == 3) finished.SetResult();
        });

        var typing = Task.Run(() =>
        {
            foreach (var key in new[] { "a", "b", "c" }) writer.Enqueue(Encoding.UTF8.GetBytes(key));
        });
        await typing.WaitAsync(Limit);
        Assert.Equal(0, written.Length);

        reads.Set();
        await finished.Task.WaitAsync(Limit);
        Assert.Equal("abc", written.ToString());
    }

    [Fact]
    public void WhatNobodyReadsIsBounded()
    {
        using var reads = new ManualResetEventSlim();
        var writer = new TerminalInputWriter(_ => reads.Wait(Limit));

        Assert.True(writer.Enqueue(new byte[TerminalInputWriter.MaximumPendingBytes]));
        Assert.False(writer.Enqueue([1]));

        reads.Set();
        writer.Stop(Limit);
        Assert.False(writer.Enqueue([1]));
    }

    [Fact]
    public async Task AWriteThatFailsStopsTheInputAndDoesNotDisturbTheClosing()
    {
        var writer = new TerminalInputWriter(_ => throw new IOException("The program is gone."));

        writer.Enqueue([1]);
        for (var attempt = 0; attempt < 500 && writer.Enqueue([1]); attempt++) await Task.Delay(10);

        Assert.False(writer.Enqueue([1]));
        writer.Stop(Limit);
    }
}
