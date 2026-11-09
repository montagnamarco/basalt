using System.Text.Json.Nodes;
using Basalt.Core.Localization;

namespace Basalt.Workspace.Debugging;

public sealed partial class NetCoreDebugService
{
    internal Func<Task>? BeforeWatchDispatchForTests { get; set; }
    internal TimeSpan NumericWatchTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// What to send the evaluator for an expression typed in a frame: the C# readings of Visual Basic, likeliest
    /// first, or the text as it is for any other language.
    /// </summary>
    private static async Task<IReadOnlyList<string>> EvaluatorFormsAsync(
        string expression, string sourcePath, IDapConnection client, int? frameId, CancellationToken ct,
        VbExpressionTranslator.PreparedExpression? prepared = null)
    {
        if (!IsBasicSource(sourcePath)) return [expression];

        prepared ??= await Task.Run(() => VbExpressionTranslator.Prepare(expression), ct).ConfigureAwait(false);
        if (prepared.Refused) return [];
        var kinds = new Dictionary<string, VbExpressionTranslator.NumericLocalBinding>(StringComparer.OrdinalIgnoreCase);
        if (prepared.RequiredLocals.Count > 0)
        {
            if (frameId is not { } localFrame) return [];

            var locals = await ReadLocalsAsync(client, localFrame, ct, includeHoisted: false).ConfigureAwait(false);
            foreach (var name in prepared.RequiredLocals)
            {
                var matches = locals
                    .Where(local => VbDisplay.Name(local.Name).Equals(name, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                if (matches.Length != 1 || NumericKind(matches[0].Type) is not { } kind
                    || !IsAddressableNumericLocal(matches[0].Name)) return [];

                kinds.Add(name, new VbExpressionTranslator.NumericLocalBinding(matches[0].Name, kind));
            }
        }

        return await Task.Run(() =>
        {
            var candidates = VbExpressionTranslator.Candidates(prepared, kinds);
            return candidates.Count == 1 && candidates[0] == expression.Trim()
                ? [VbConditionTranslator.ToEvaluatorSyntax(expression.Trim())]
                : candidates;
        }, ct).ConfigureAwait(false);
    }

    private static bool IsAddressableNumericLocal(string name) =>
        name.Length > 0 && (char.IsLetter(name[0]) || name[0] == '_')
        && name.All(character => char.IsLetterOrDigit(character) || character == '_');

    private static VbExpressionTranslator.NumericLocalKind? NumericKind(string type) => type switch
    {
        "bool" or "System.Boolean" => VbExpressionTranslator.NumericLocalKind.Boolean,
        "sbyte" or "byte" or "short" or "ushort" or "int" or "uint" or "long" or "ulong"
            or "float" or "double" or "decimal" or "System.SByte" or "System.Byte" or "System.Int16"
            or "System.UInt16" or "System.Int32" or "System.UInt32" or "System.Int64" or "System.UInt64"
            or "System.Single" or "System.Double" or "System.Decimal" => VbExpressionTranslator.NumericLocalKind.Numeric,
        _ => null,
    };

    private bool IsCurrentEvaluationStop(ExecutionStop stop)
    {
        lock (_stopStateGate)
            return IsCurrentExecutionStop(stop) && _currentThread == stop.ThreadId;
    }

    private async Task StopTimedOutNumericWatchAsync(ExecutionStop stop, Guid sessionId)
    {
        IDapConnection? client;
        Task<JsonObject>? answer;
        lock (_stopStateGate)
        {
            if (!ReferenceEquals(_client, stop.Client) || _sessionId != sessionId) return;

            answer = BeginStop(out client, stop.Client);
            Faulted?.Invoke(this, new TimeoutException(Localizer.Get(StringKeys.ImmediateEvaluationUncertain)));
        }

        if (client is not null)
            await CompleteStopAsync(client, answer, CancellationToken.None).ConfigureAwait(false);
    }
}
