namespace XE_Local_AI_Engine.Client.Services.Training.Evaluation;

using System.Text.Json;
using Microsoft.Extensions.AI;
using XE_Local_AI_Engine.AI.Agent.Tools.Implementation;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Training.Datasets;

/// <summary>
///     The deterministic scorer: one hold-out sample's expectation against what the model actually called. No model
///     is consulted, so every verdict is reproducible from the persisted sample and the persisted response.
/// </summary>
/// <remarks>
///     A comparison report is therefore recomputed from storage rather than trusted. The <c>ScoredBy</c> provenance follows
///     <c>DefaultPlaybookEvalJudge</c>: v1 writes only <see cref="Deterministic" />, and <c>judge</c> is reserved for a later LLM
///     scorer so an existing results blob can say which verdicts a model produced and which a rule did. Whether a sample is a
///     no-tool sample is decided STRUCTURALLY — the frozen trajectory carries no tool part — not from its kind label: the kind
///     vocabulary belongs to the dataset definition, while the trajectory cannot lie about what it demonstrates.
/// </remarks>
internal static class EvaluationScorer
{
    /// <summary>The only provenance v1 emits.</summary>
    public const string Deterministic = "deterministic";

    /// <summary>
    ///     The scoring rules every verdict is stamped with (<see cref="TrainingEvaluationResultEntry.ScorerVersion" />).
    ///     Bump it whenever a verdict for the same response could change.
    /// </summary>
    /// <remarks>
    ///     2: a no-tool sample also needs a non-empty answer, and a response cut off by its output budget says so.
    ///     3: a provider failure is an <see cref="Error" /> entry, not a failed verdict.
    /// </remarks>
    public const int Version = 3;

    public const string OutOfBudgetReason = "The model ran out of output budget before answering.";

    public const string NoAnswerReason = "The model gave no answer.";

    /// <param name="answerText">The response's answer text; reasoning carried as separate content is not part of it.</param>
    /// <param name="finishReason">Why the model stopped, when the runtime said.</param>
    public static TrainingEvaluationResultEntry Score(Guid sampleId,
        string kind,
        EvaluationExpectation expectation,
        IReadOnlyList<EvaluationToolCall> actual,
        string? answerText,
        ChatFinishReason? finishReason)
    {
        ArgumentNullException.ThrowIfNull(expectation);
        ArgumentNullException.ThrowIfNull(actual);

        var answered = HasAnswer(answerText);
        if (actual.Count == 0 && !answered && finishReason == ChatFinishReason.Length)
        {
            return Fail(sampleId, kind, OutOfBudgetReason);
        }

        if (string.IsNullOrWhiteSpace(expectation.ToolName))
        {
            // Not calling a tool is only half of a no-tool answer: an empty or reasoning-only reply answered nothing.
            if (actual.Count > 0)
            {
                return Fail(sampleId, kind, $"The sample demonstrates a no-tool answer but the model called '{actual[0].ToolName}'.");
            }

            return answered ? Pass(sampleId, kind) : Fail(sampleId, kind, NoAnswerReason);
        }

        if (actual.Count == 0)
        {
            return Fail(sampleId, kind, $"The model made no tool call; '{expectation.ToolName}' was expected.");
        }

        if (actual.Count > 1)
        {
            return Fail(sampleId, kind, $"The model made {actual.Count} tool calls; exactly one was expected.");
        }

        var call = actual[0];
        if (!string.Equals(call.ToolName, expectation.ToolName, StringComparison.Ordinal))
        {
            return Fail(sampleId, kind, $"The model called '{call.ToolName}'; '{expectation.ToolName}' was expected.");
        }

        if (!ArgumentsSatisfySchema(call.ArgumentsJson, expectation.ParameterSchema, out var schemaReason))
        {
            return Fail(sampleId, kind, schemaReason);
        }

        return ArgumentsMatch(expectation.ArgumentsJson, call.ArgumentsJson)
            ? Pass(sampleId, kind)
            : Fail(sampleId, kind, "The tool arguments do not match the expected call.");
    }

    /// <summary>
    ///     The deterministic refusal for a sample no scorer can grade, or <see langword="null" /> when the sample is
    ///     single-call.
    /// </summary>
    /// <remarks>
    ///     An expectation is ONE call, so a multi-call trajectory has no gradeable answer: scoring it by its first
    ///     tool part with the rest silently dropped would be a failure that reads as a verdict.
    /// </remarks>
    public static TrainingEvaluationResultEntry? RejectMultiCall(Guid sampleId, string kind, TrainingSampleContentV1 content)
    {
        ArgumentNullException.ThrowIfNull(content);
        return TrainingSampleParts.IsMultiCall(content.Parts)
            ? Fail(sampleId, kind, TrainingSampleParts.MultiCallUnsupportedReason)
            : null;
    }

    /// <summary>Reads what a frozen sample expects.</summary>
    /// <remarks>
    ///     The trajectory mirrors the chat <c>parts[]</c> shape, so the expectation is its single tool part, and a
    ///     sample without one expects no call at all. A multi-call trajectory never reaches here —
    ///     <see cref="RejectMultiCall" /> is the gate ahead of it.
    /// </remarks>
    public static EvaluationExpectation ReadExpectation(TrainingSampleContentV1 content, IReadOnlyList<DatasetToolSnapshotV1> tools)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(tools);
        var toolParts = TrainingSampleParts.ToolCalls(content.Parts);
        if (toolParts is not [{ ToolName: { Length: > 0 } toolName } toolPart, ..])
        {
            return new EvaluationExpectation
            {
                ToolName = null,
                ArgumentsJson = null,
                ParameterSchema = null
            };
        }

        var snapshot = tools.FirstOrDefault(tool => string.Equals(tool.Name, toolName, StringComparison.Ordinal));
        return new EvaluationExpectation
        {
            ToolName = toolName,
            ArgumentsJson = toolPart.Arguments,
            ParameterSchema = snapshot?.ParameterSchema
        };
    }

    /// <summary>The user turn the model is asked to answer — the first user part of the frozen trajectory.</summary>
    public static string? ReadUserPrompt(TrainingSampleContentV1 content)
    {
        ArgumentNullException.ThrowIfNull(content);
        return content.Parts.FirstOrDefault(part => string.Equals(part.Kind, "user", StringComparison.Ordinal))?.Content;
    }

    private static bool ArgumentsSatisfySchema(string argumentsJson, string? parameterSchema, out string reason)
    {
        reason = string.Empty;
        if (!TrainingJson.TryParse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson, out var arguments, out var problem))
        {
            reason = $"The model's tool arguments could not be validated: {problem}";
            return false;
        }

        using (arguments)
        {
            if (arguments.RootElement.ValueKind != JsonValueKind.Object)
            {
                reason = "The model's tool arguments are not a JSON object.";
                return false;
            }

            // The same validator the generation pipeline's argument layer uses, so "valid arguments" means one thing
            // across the module rather than two subtly different things.
            var bag = arguments.RootElement.EnumerateObject()
                               .ToDictionary(property => property.Name, property => (object?)property.Value, StringComparer.Ordinal);
            var validation = ToolArgumentValidator.CoerceAndValidate(ToolSchemaWireCheck.WireSchema(parameterSchema), bag);
            if (validation.IsValid)
            {
                return true;
            }

            reason = validation.Reason ?? "The model's tool arguments do not satisfy the tool's parameter schema.";
            return false;
        }
    }

    /// <summary>
    ///     Value equality over two argument objects, order-insensitive. Property ORDER and whitespace are formatting,
    ///     not meaning, so a model that emits the same call with its keys in another order has to pass.
    /// </summary>
    internal static bool ArgumentsMatch(string? expectedJson, string? actualJson)
    {
        // An unreadable expectation cannot be matched against anything; that is a failed sample, not a crash.
        if (!TrainingJson.TryParse(string.IsNullOrWhiteSpace(expectedJson) ? "{}" : expectedJson, out var expected, out _))
        {
            return false;
        }

        using (expected)
        {
            if (!TrainingJson.TryParse(string.IsNullOrWhiteSpace(actualJson) ? "{}" : actualJson, out var actual, out _))
            {
                return false;
            }

            using (actual)
            {
                return Equivalent(expected.RootElement, actual.RootElement);
            }
        }
    }

    private static bool Equivalent(JsonElement left, JsonElement right)
    {
        if (left.ValueKind != right.ValueKind)
        {
            return false;
        }

        switch (left.ValueKind)
        {
            case JsonValueKind.Object:
                var leftProperties = left.EnumerateObject().ToDictionary(property => property.Name, property => property.Value, StringComparer.Ordinal);
                var rightProperties = right.EnumerateObject().ToDictionary(property => property.Name, property => property.Value, StringComparer.Ordinal);
                return leftProperties.Count == rightProperties.Count
                       && leftProperties.All(entry => rightProperties.TryGetValue(entry.Key, out var other) && Equivalent(entry.Value, other));
            case JsonValueKind.Array:
                // Array ORDER is meaning, unlike property order: a call with reversed arguments is a different call.
                var leftItems = left.EnumerateArray().ToArray();
                var rightItems = right.EnumerateArray().ToArray();
                return leftItems.Length == rightItems.Length
                       && leftItems.Zip(rightItems).All(pair => Equivalent(pair.First, pair.Second));
            case JsonValueKind.Number:
                // Compared as decimals rather than as text: 1 and 1.0 are the same argument value, and decimal
                // equality is exact where a binary float's would not be.
                return left.TryGetDecimal(out var leftNumber)
                       && right.TryGetDecimal(out var rightNumber)
                       && leftNumber == rightNumber;
            case JsonValueKind.String:
                return string.Equals(left.GetString(), right.GetString(), StringComparison.Ordinal);
            case JsonValueKind.Undefined:
            case JsonValueKind.True:
            case JsonValueKind.False:
            case JsonValueKind.Null:
            default:
                return true;
        }
    }

    /// <summary>Whether two evaluations' verdicts were all reached under one scorer version (an empty side constrains nothing).</summary>
    public static bool SameScorerVersion(TrainingEvaluationRecord left, TrainingEvaluationRecord right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        return TrainingEvaluationResults.Read(left.ResultsJson)
                                        .Concat(TrainingEvaluationResults.Read(right.ResultsJson))
                                        .Select(static entry => entry.ScorerVersion)
                                        .Distinct()
                                        .Count() <= 1;
    }

    /// <summary>Non-whitespace text left once the leading reasoning is removed.</summary>
    internal static bool HasAnswer(string? text) =>
        !string.IsNullOrWhiteSpace(AfterReasoning(text));

    /// <summary>The text after the leading reasoning, start-trimmed; null when a reasoning block never closed.</summary>
    /// <remarks>
    ///     Reasoning is every leading <c>&lt;think&gt;…&lt;/think&gt;</c> block, plus the text before a <c>&lt;/think&gt;</c>
    ///     with no opener ahead of it: a template that opens the block in the prompt leaves only the close in the reply.
    ///     An unclosed opener is reasoning that never reached an answer. The generation pipeline reads teacher turns by it too.
    /// </remarks>
    internal static string? AfterReasoning(string? text)
    {
        const string thinkOpen = "<think>";
        const string thinkClose = "</think>";
        var rest = (text ?? string.Empty).AsSpan();
        var firstOpen = rest.IndexOf(thinkOpen, StringComparison.OrdinalIgnoreCase);
        var firstClose = rest.IndexOf(thinkClose, StringComparison.OrdinalIgnoreCase);
        if (firstClose >= 0 && (firstOpen < 0 || firstClose < firstOpen))
        {
            rest = rest[(firstClose + thinkClose.Length)..];
        }

        rest = rest.TrimStart();
        while (rest.StartsWith(thinkOpen, StringComparison.OrdinalIgnoreCase))
        {
            var end = rest[thinkOpen.Length..].IndexOf(thinkClose, StringComparison.OrdinalIgnoreCase);
            if (end < 0)
            {
                return null;
            }

            rest = rest[(thinkOpen.Length + end + thinkClose.Length)..].TrimStart();
        }

        return rest.ToString();
    }

    private static TrainingEvaluationResultEntry Pass(Guid sampleId, string kind) =>
        new()
        {
            SampleId = sampleId,
            Kind = kind,
            Passed = true,
            ScoredBy = Deterministic,
            ScorerVersion = Version
        };

    /// <summary>A failed verdict under the current <see cref="Version" />; every verdict the executor writes comes from here or <see cref="Score" />.</summary>
    internal static TrainingEvaluationResultEntry Fail(Guid sampleId, string kind, string reason) =>
        new()
        {
            SampleId = sampleId,
            Kind = kind,
            Passed = false,
            ScoredBy = Deterministic,
            Reason = reason,
            ScorerVersion = Version
        };

    /// <summary>The provider failed before the model answered: attempted and not passed, but no verdict on the model.</summary>
    internal static TrainingEvaluationResultEntry Error(Guid sampleId, string kind, string reason) =>
        new()
        {
            SampleId = sampleId,
            Kind = kind,
            Passed = false,
            Errored = true,
            ScoredBy = Deterministic,
            Reason = reason,
            ScorerVersion = Version
        };
}
