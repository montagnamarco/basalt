using System.Text.Json.Nodes;
using Basalt.Workspace.Debugging;

namespace Basalt.Tests;

public sealed class VbNumericEvaluationTests
{
    private static async Task<(FakeDapConnection Dap, NetCoreDebugService Service)> StoppedAsync()
    {
        var dap = new FakeDapConnection
        {
            Frames = [("Program.Main()", "/app/Program.vb", 8)],
            LocalsById = new() { [100] = [] },
            ChildrenByReference = new()
            {
                [1100] =
                [
                    ("flag", "true", "bool", 0),
                    ("boxed", "{bool}", "bool", 0),
                    ("number", "2.5", "double", 0),
                    ("unknown", "true", "object", 0),
                    ("nullable", "true", "bool?", 0)
                ]
            }
        };
        var service = new NetCoreDebugService(() => dap);
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.Paused += (_, _) => paused.TrySetResult();
        await service.LaunchAsync("/app/App.dll");
        dap.Raise("stopped", new JsonObject { ["threadId"] = 1, ["reason"] = "breakpoint" });
        await paused.Task.WaitAsync(TimeSpan.FromSeconds(10));
        return (dap, service);
    }

    private static string[] Evaluated(FakeDapConnection dap) =>
        [.. dap.Requests.Where(request => request.Command == "evaluate")
            .Select(request => request.Arguments!["expression"]!.GetValue<string>())];

    [Fact]
    public async Task KnownBooleanAndNumericLocalsUseTheirDapTypesInWatchAndImmediate()
    {
        var (dap, service) = await StoppedAsync();
        using (service)
        {
            dap.EvaluateAnswer = _ => FakeDapConnection.Answer(true, new JsonObject { ["result"] = "-1" });
            Assert.Equal("-1", await service.EvaluateAsync("CInt(flag)", 0));
            Assert.Equal("-1", (await service.EvaluateReplAsync("CInt(boxed)", true, 0)).Text);
            Assert.Equal("-1", await service.EvaluateAsync("CInt(number)", 0));

            Assert.Equal(
                ["System.Convert.ToInt32(-(System.Convert.ToInt32(flag)))",
                 "System.Convert.ToInt32(-(System.Convert.ToInt32(boxed)))",
                 "System.Convert.ToInt32(number)"], Evaluated(dap));
        }
    }

    [Theory]
    [InlineData("CInt(holder.Flag)")]
    [InlineData("CInt(Compute())")]
    [InlineData("CInt(unknown)")]
    [InlineData("CInt(nullable)")]
    [InlineData("CInt(missing)")]
    public async Task AnUnboundNumericOperandIsNeverSentToTheEvaluator(string expression)
    {
        var (dap, service) = await StoppedAsync();
        using (service)
        {
            Assert.Null(await service.EvaluateAsync(expression, 0));
            Assert.False((await service.EvaluateReplAsync(expression, true, 0)).Succeeded);
            Assert.Empty(Evaluated(dap));
        }
    }

    [Fact]
    public async Task HoistedLocalsAreNotSentAsDirectlyAddressableNumericOperands()
    {
        var (dap, service) = await StoppedAsync();
        using (service)
        {
            dap.Frames = [("Program.VB$StateMachine_1_RunAsync.MoveNext()", "/app/Program.vb", 8)];
            dap.ChildrenByReference[1100] = [("this", "{}", "Program.VB$StateMachine_1_RunAsync", 2)];
            dap.ChildrenByReference[2] = [("$VB$Local_flag", "true", "bool", 0)];

            Assert.Null(await service.EvaluateAsync("CInt(flag)", 0));
            Assert.False((await service.EvaluateReplAsync("CInt(flag)", true, 0)).Succeeded);
            Assert.Empty(Evaluated(dap));
        }
    }

    [Fact]
    public async Task ResumeDuringNumericTypeLookupPreventsEvaluation()
    {
        var (dap, service) = await StoppedAsync();
        using (service)
        {
            dap.OnRequest = command =>
            {
                if (command != "variables") return;

                dap.OnRequest = null;
                dap.Raise("continued", new JsonObject { ["threadId"] = 1 });
            };

            Assert.Null(await service.EvaluateAsync("CInt(flag)", 0));
            Assert.Empty(Evaluated(dap));
        }
    }

    [Theory]
    [InlineData("CInt(flag)")]
    [InlineData("CInt(Compute())")]
    public async Task ANonBasicFrameReceivesTheOriginalExpression(string expression)
    {
        var (dap, service) = await StoppedAsync();
        using (service)
        {
            dap.Frames = [("Program.Main()", "/app/Program.vb", 8), ("Other.Main()", "/app/Other.cs", 5)];

            Assert.Equal("7", await service.EvaluateAsync(expression, 1));
            Assert.Equal([expression], Evaluated(dap));
        }
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(99)]
    public async Task AnInvalidFrameNeverEvaluatesAnUnboundNumericCast(int frameIndex)
    {
        var (dap, service) = await StoppedAsync();
        using (service)
        {
            Assert.Null(await service.EvaluateAsync("CInt(Compute())", frameIndex));
            Assert.Empty(Evaluated(dap));
        }
    }

    [Fact]
    public async Task NativeEvaluationTimeoutStopsTheCapturedSessionBeforeQueuedContinue()
    {
        var (dap, service) = await StoppedAsync();
        using (service)
        {
            Task? continuation = null;
            dap.EvaluateAnswer = _ =>
            {
                continuation = service.ContinueAsync();
                return FakeDapConnection.Answer(false, new JsonObject(), "Evaluation timed out");
            };

            Assert.Null(await service.EvaluateAsync("CInt(flag)", 0));
            Assert.NotNull(continuation);
            await continuation.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(service.IsRunning);
            Assert.DoesNotContain(dap.Requests, request => request.Command == "continue");
            Assert.Single(Evaluated(dap));
        }
    }

    [Fact]
    public async Task DuplicateCaseInsensitiveLocalNamesAreNotGuessed()
    {
        var (dap, service) = await StoppedAsync();
        using (service)
        {
            dap.ChildrenByReference[1100] = [("flag", "true", "bool", 0), ("FLAG", "3", "int", 0)];

            Assert.Null(await service.EvaluateAsync("CInt(flag)", 0));
            Assert.False((await service.EvaluateReplAsync("CInt(flag)", true, 0)).Succeeded);
            Assert.Empty(Evaluated(dap));
        }
    }

    [Fact]
    public async Task ImmediateStopsWhenTheProgramResumesDuringNumericTypeLookup()
    {
        var (dap, service) = await StoppedAsync();
        using (service)
        {
            dap.OnRequest = command =>
            {
                if (command != "variables") return;

                dap.OnRequest = null;
                dap.Raise("continued", new JsonObject { ["threadId"] = 1 });
            };

            Assert.False((await service.EvaluateReplAsync("CInt(flag)", true, 0)).Succeeded);
            Assert.Empty(Evaluated(dap));
        }
    }

    [Fact]
    public async Task ExceptionStopUsesTheSameShiftedFrameForTypeAndImmediateEvaluation()
    {
        var dap = new FakeDapConnection
        {
            Frames = [("Program.Fail()", "/app/Program.vb", 15), ("Program.Main()", "/app/Program.vb", 5)],
            LocalsById = new() { [100] = ["$exception"], [101] = ["$exception", "flag"], [102] = ["$exception", "other"] },
            ChildrenByReference = new()
            {
                [1100] = [("$exception", "{}", "Exception", 0)],
                [1101] = [("flag", "true", "bool", 0)],
                [1102] = [("other", "4", "int", 0)]
            }
        };
        using var service = new NetCoreDebugService(() => dap);
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.Paused += (_, _) => paused.TrySetResult();
        await service.LaunchAsync("/app/App.dll");
        dap.Raise("stopped", new JsonObject { ["threadId"] = 1, ["reason"] = "exception" });
        await paused.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var result = await service.EvaluateReplAsync("CInt(flag)", true, 0);

        Assert.True(result.Succeeded);
        Assert.Equal(101, dap.ArgumentsOf("scopes")!["frameId"]!.GetValue<int>());
        Assert.Equal(101, dap.ArgumentsOf("evaluate")!["frameId"]!.GetValue<int>());
    }

    [Fact]
    public async Task ImmediateDoesNotRetryARefusedNumericConversion()
    {
        var (dap, service) = await StoppedAsync();
        using (service)
        {
            dap.EvaluateAnswer = _ => FakeDapConnection.Answer(false, new JsonObject(), "refused");
            var result = await service.EvaluateReplAsync("CInt(flag)", true, 0);

            Assert.False(result.Succeeded);
            Assert.Single(Evaluated(dap));
        }
    }
}
