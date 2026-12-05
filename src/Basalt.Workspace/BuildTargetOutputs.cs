using System.Collections;
using Basalt.Core.Services;
using Basalt.Workspace.Projects;
using Microsoft.Build.Framework;

namespace Basalt.Workspace;

internal static class BuildTargetOutputs
{
    private readonly record struct BuildSelection(string? Framework, string? Runtime);

    internal static IReadOnlyList<ProjectBuildOutput> Read(string logPath, CancellationToken cancellationToken, Action onDroppedRecord)
    {
        var outputs = new List<ProjectBuildOutput>();
        var evaluations = new Dictionary<(int Node, int Evaluation), BuildSelection>();
        var contexts = new Dictionary<(int Node, int Project), BuildSelection>();
        var replay = ForwardCompatibleBuildLog.CreateReplay(onDroppedRecord);
        replay.AnyEventRaised += (_, buildEvent) =>
        {
            if (buildEvent is not ProjectEvaluationFinishedEventArgs evaluation
                || evaluation.BuildEventContext is not { } context)
                return;

            evaluations[(context.NodeId, context.EvaluationId)] = ReadEvaluatedSelection(evaluation.Properties);
        };
        replay.ProjectStarted += (_, started) =>
        {
            if (started.BuildEventContext is not { } context) return;

            var evaluated = evaluations.GetValueOrDefault((context.NodeId, context.EvaluationId));
            var globals = started.GlobalProperties;
            var framework = globals?.TryGetValue("TargetFramework", out var globalFramework) == true
                ? globalFramework : null;
            var runtime = globals?.TryGetValue("RuntimeIdentifier", out var globalRuntime) == true
                ? globalRuntime : null;
            contexts[(context.NodeId, context.ProjectContextId)] = new BuildSelection(
                evaluated.Framework ?? framework, evaluated.Runtime ?? runtime);
        };
        replay.TargetFinished += (_, target) =>
        {
            if (!target.Succeeded || target.TargetName != "Build"
                || target.ProjectFile is not { } projectPath || !SolutionFile.IsProjectFile(projectPath)
                || target.TargetOutputs is not { } items)
                return;

            var selection = target.BuildEventContext is { } context
                ? contexts.GetValueOrDefault((context.NodeId, context.ProjectContextId))
                : default;
            foreach (var item in items)
            {
                if (item is not ITaskItem output || !Path.IsPathFullyQualified(output.ItemSpec)
                    || !output.ItemSpec.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                    continue;

                outputs.Add(new ProjectBuildOutput(projectPath, output.ItemSpec)
                {
                    TargetFramework = selection.Framework,
                    RuntimeIdentifier = selection.Runtime
                });
            }
        };

        replay.Replay(logPath, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return outputs.Distinct().ToArray();
    }

    private static BuildSelection ReadEvaluatedSelection(IEnumerable? properties)
    {
        string? framework = null;
        string? runtime = null;
        if (properties is null) return default;

        foreach (var property in properties)
        {
            if (property is not DictionaryEntry { Key: string name, Value: string value }) continue;
            if (name.Equals("TargetFramework", StringComparison.OrdinalIgnoreCase))
                framework = value;
            if (name.Equals("RuntimeIdentifier", StringComparison.OrdinalIgnoreCase))
                runtime = value;
        }

        return new BuildSelection(framework, runtime);
    }
}
