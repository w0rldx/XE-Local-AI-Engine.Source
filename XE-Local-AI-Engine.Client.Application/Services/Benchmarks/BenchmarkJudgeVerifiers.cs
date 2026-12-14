namespace XE_Local_AI_Engine.Client.Services.Benchmarks;

using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

/// <summary>Pure checks on the complete visible answer, independent of the model judge's context window.</summary>
/// <remarks>
///     Pure and side-effect free: no I/O, no clock, no randomness, so two runs of the same criterion against the same
///     answer produce the same verdict and the same detail string — which is what makes a verified score comparable
///     at all, and what makes the stored evidence answer questions about the text the rubric was applied to. FAIL
///     CLOSED: a verifier that cannot run — a config that got past the validator, or a runtime fault — throws and the
///     judging fails with a reason. It never returns "not passed", because 0 is a real score an answer can earn.
/// </remarks>
public static class BenchmarkJudgeVerifiers
{
    /// <summary>Reject longer answers before running any verifier. Checking a prefix can reverse the verdict.</summary>
    public const int MaximumAnswerChars = 262_144;

    /// <summary>The score a verifiable criterion contributes; the rubric's own weights do the rest.</summary>
    public const int PassScore = BenchmarkJudgeOutputSchemaV2.MaximumCriterionScore;

    public const int FailScore = BenchmarkJudgeOutputSchemaV2.MinimumCriterionScore;

    private const int MaximumDetailChars = 512;

    private static readonly Regex MarkdownBullet =
        new(@"^\s{0,8}(?:[-*+]\s|\d{1,3}[.)]\s)", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

    private static readonly Regex MarkdownEmphasis =
        new(@"(?:\*\*|__|```|^#{1,6}\s)", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant | RegexOptions.Multiline,
            TimeSpan.FromMilliseconds(250));

    /// <summary>Concatenates visible output only. Pass the original parts before any judge-window truncation.</summary>
    public static string AnswerText(IReadOnlyList<BenchmarkOutputPart> gradedParts)
    {
        ArgumentNullException.ThrowIfNull(gradedParts);
        var builder = new StringBuilder();
        foreach (var part in gradedParts)
        {
            if (string.Equals(part.Kind, BenchmarkOutputParts.OutputKind, StringComparison.Ordinal) && part.Content is { Length: > 0 } content)
            {
                EnsureAnswerFits((long)builder.Length + content.Length);
                _ = builder.Append(content);
            }
        }

        return builder.ToString();
    }

    private static void EnsureAnswerFits(long length)
    {
        if (length > MaximumAnswerChars)
        {
            throw new BenchmarkExecutionException(string.Create(CultureInfo.InvariantCulture,
                $"The complete visible answer exceeds the {MaximumAnswerChars}-character verification limit."));
        }
    }

    /// <summary>
    ///     Decides one verifiable criterion. Throws <see cref="BenchmarkExecutionException" /> when the criterion is not
    ///     verifiable or its configuration cannot be honored — never a silent "failed".
    /// </summary>
    public static BenchmarkJudgeVerifierResultV1 Verify(BenchmarkJudgeRubricCriterionV1 criterion, string answer)
    {
        ArgumentNullException.ThrowIfNull(criterion);
        ArgumentNullException.ThrowIfNull(answer);
        var kind = BenchmarkJudgeCriterionKinds.Normalize(criterion.Kind);
        if (BenchmarkJudgeCriterionKinds.IsExecutionVerified(kind))
        {
            // Not decidable here by construction: this class is pure and synchronous, and pythonTests needs the compute sandbox.
            // Throwing rather than falling through to the constraint branch keeps a routing mistake a failed judging instead of a criterion silently decided by the wrong verifier.
            throw new BenchmarkExecutionException($"Rubric criterion '{criterion.Id}' is decided by execution, not by a pure verifier.");
        }

        BenchmarkVerifierSpec spec;
        try
        {
            spec = BenchmarkJudgeVerifierConfig.Parse(kind, criterion.Config)
                   ?? throw new BenchmarkExecutionException($"Rubric criterion '{criterion.Id}' is graded by the judge model, not by a verifier.");
        }
        catch (BenchmarkJudgePolicyValidationException exception)
        {
            throw new BenchmarkExecutionException($"Rubric criterion '{criterion.Id}' cannot be verified: {exception.Message}", exception)
            {
                Source = exception.Source
            };
        }

        EnsureAnswerFits(answer.Length);
        try
        {
            var (passed, detail) = kind switch
            {
                BenchmarkJudgeCriterionKinds.Exact => VerifyExact(spec, answer),
                BenchmarkJudgeCriterionKinds.Regex => VerifyRegex(spec, answer),
                BenchmarkJudgeCriterionKinds.JsonSchema => VerifyJsonSchema(spec, answer),
                BenchmarkJudgeCriterionKinds.MathAnswer => VerifyMathAnswer(spec, answer),
                BenchmarkJudgeCriterionKinds.SceneSpec => VerifySceneSpec(spec, answer),
                BenchmarkJudgeCriterionKinds.Constraint => VerifyConstraint(spec, answer),
                _ => throw new UnreachableException(kind)
            };
            return new BenchmarkJudgeVerifierResultV1(criterion.Id, kind, passed, Bound(detail));
        }
        catch (RegexMatchTimeoutException exception)
        {
            // Practically unreachable under NonBacktracking, which is linear in the input — but a timeout is a
            // verifier that did not finish, so it fails the judging rather than reporting "not matched".
            throw new BenchmarkExecutionException($"Rubric criterion '{criterion.Id}' timed out while matching.", exception)
            {
                Source = exception.Source
            };
        }
    }

    private readonly record struct VerifierOutcome(bool Passed, string Detail);

    private static VerifierOutcome Pass(string detail) =>
        new(true, detail);

    private static VerifierOutcome Fail(string detail) =>
        new(false, detail);

    private static VerifierOutcome VerifyExact(BenchmarkVerifierSpec spec, string answer)
    {
        var expected = Normalize(spec.ExpectedText ?? string.Empty, spec.Normalize);
        var actual = Normalize(answer, spec.Normalize);
        var comparison = spec.Normalize.CaseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(expected, actual, comparison)
            ? Pass("The normalized answer equals the expected text.")
            : Fail($"Expected '{Bound(expected, 120)}' but the normalized answer was '{Bound(actual, 120)}'.");
    }

    private static VerifierOutcome VerifyRegex(BenchmarkVerifierSpec spec, string answer)
    {
        var pattern = spec.Pattern ?? throw new BenchmarkExecutionException("The regex criterion has no compiled pattern.");
        var matched = pattern.IsMatch(answer);
        var detail = (spec.MustMatch, matched) switch
        {
            (true, true) => "The answer matches the required pattern.",
            (true, false) => "The answer does not match the required pattern.",
            (false, true) => "The answer matches the forbidden pattern.",
            _ => "The answer does not match the forbidden pattern."
        };
        return new VerifierOutcome(matched == spec.MustMatch, detail);
    }

    private static VerifierOutcome VerifyJsonSchema(BenchmarkVerifierSpec spec, string answer)
    {
        var candidate = ExtractJson(answer);
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(candidate);
        }
        catch (JsonException)
        {
            return Fail("The answer is not valid JSON.");
        }

        using (document)
        {
            var failure = SchemaFailure(spec.Schema, document.RootElement, "$");
            return failure is null ? Pass("The answer validates against the schema.") : Fail(failure);
        }
    }

    private static VerifierOutcome VerifyMathAnswer(BenchmarkVerifierSpec spec, string answer)
    {
        if (!BenchmarkMathAnswer.TryExtract(answer, out var value, out var source))
        {
            return Fail($"No numeric answer could be read from the output (tried {BenchmarkMathAnswer.ExtractionOrder}).");
        }

        var tolerance = Math.Max(spec.AbsoluteTolerance, spec.RelativeTolerance * Math.Abs(spec.ExpectedNumber));
        var difference = Math.Abs(value - spec.ExpectedNumber);
        var expectedText = spec.ExpectedNumber.ToString("R", CultureInfo.InvariantCulture);
        var actualText = value.ToString("R", CultureInfo.InvariantCulture);
        return difference <= tolerance
            ? Pass($"Read {actualText} from the {source} rule; expected {expectedText}.")
            : Fail($"Read {actualText} from the {source} rule; expected {expectedText}.");
    }

    private static VerifierOutcome VerifyConstraint(BenchmarkVerifierSpec spec, string answer)
    {
        var config = spec.Constraint ?? throw new BenchmarkExecutionException("The constraint criterion has no configuration.");
        var words = answer.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length;
        if (config.MinWords is { } minimum && words < minimum)
        {
            return Fail($"The answer has {words} words, fewer than the required {minimum}.");
        }

        if (config.MaxWords is { } maximum && words > maximum)
        {
            return Fail($"The answer has {words} words, more than the permitted {maximum}.");
        }

        if (config.MustContain?.FirstOrDefault(term => !answer.Contains(term, StringComparison.OrdinalIgnoreCase)) is { } missing)
        {
            return Fail($"The answer does not contain '{Bound(missing, 64)}'.");
        }

        if (config.MustNotContain?.FirstOrDefault(term => answer.Contains(term, StringComparison.OrdinalIgnoreCase)) is { } forbidden)
        {
            return Fail($"The answer contains the forbidden '{Bound(forbidden, 64)}'.");
        }

        return config.Format switch
        {
            BenchmarkConstraintConfigV1.FormatJson => IsJson(answer)
                ? Pass($"The answer is JSON and satisfies every constraint ({words} words).")
                : Fail("The answer is not valid JSON."),
            BenchmarkConstraintConfigV1.FormatMarkdownList => IsMarkdownList(answer)
                ? Pass($"The answer is a markdown list and satisfies every constraint ({words} words).")
                : Fail("The answer is not a markdown list."),
            BenchmarkConstraintConfigV1.FormatNoMarkdown => MarkdownEmphasis.IsMatch(answer) || IsMarkdownList(answer)
                ? Fail("The answer contains markdown formatting.")
                : Pass($"The answer is plain text and satisfies every constraint ({words} words)."),
            _ => Pass($"The answer satisfies every constraint ({words} words).")
        };
    }

    private static VerifierOutcome VerifySceneSpec(BenchmarkVerifierSpec spec, string answer)
    {
        var config = spec.SceneSpec ?? throw new BenchmarkExecutionException("The sceneSpec criterion has no configuration.");
        if (!BenchmarkSceneSpec.TryParse(ExtractJson(answer), out var scene, out var reason))
        {
            return Fail(reason);
        }

        var objects = scene.Objects;
        if (config.ObjectCount?.Min is { } minimum && objects.Count < minimum)
        {
            return Fail($"The scene has {objects.Count} objects, fewer than the required {minimum}.");
        }

        if (config.ObjectCount?.Max is { } maximum && objects.Count > maximum)
        {
            return Fail($"The scene has {objects.Count} objects, more than the permitted {maximum}.");
        }

        if (config.RequiresPrimitive?.FirstOrDefault(primitive => !objects.Any(item => string.Equals(item.Primitive, primitive, StringComparison.Ordinal)))
            is { } absent)
        {
            return Fail($"The scene has no {absent}.");
        }

        foreach (var relation in config.Relations ?? [])
        {
            var a = objects.FirstOrDefault(item => string.Equals(item.Id, relation.A, StringComparison.Ordinal));
            var b = objects.FirstOrDefault(item => string.Equals(item.Id, relation.B, StringComparison.Ordinal));
            if (a is null || b is null)
            {
                var unknown = (a is null ? relation.A : relation.B) ?? string.Empty;
                return Fail($"The relation {relation.Kind} names '{Bound(unknown, 64)}', which is not in the scene.");
            }

            if (!BenchmarkSceneSpec.Holds(relation.Kind ?? string.Empty, a, b))
            {
                return Fail($"'{a.Id}' is not {relation.Kind} '{b.Id}'.");
            }
        }

        return Pass($"scene: {objects.Count} objects");
    }

    private static bool IsJson(string answer)
    {
        try
        {
            using var _ = JsonDocument.Parse(ExtractJson(answer));
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsMarkdownList(string answer)
    {
        var lines = answer.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return lines.Length > 0 && Array.TrueForAll(lines, static line => MarkdownBullet.IsMatch(line));
    }

    /// <summary>
    ///     The first fenced JSON block, or the whole trimmed answer — models fence a JSON answer more often than not.
    /// </summary>
    /// <remarks>
    ///     Scanned rather than matched: the pattern that finds a fence needs a negative lookahead, which is exactly
    ///     what the linear-time engine every other pattern here uses refuses to compile.
    /// </remarks>
    private static string ExtractJson(string answer)
    {
        const string Fence = "```";
        var open = answer.IndexOf(Fence, StringComparison.Ordinal);
        if (open < 0)
        {
            return answer.Trim();
        }

        var bodyStart = answer.IndexOf('\n', open);
        var close = bodyStart < 0 ? -1 : answer.IndexOf(Fence, bodyStart, StringComparison.Ordinal);
        return close < 0 ? answer.Trim() : answer[(bodyStart + 1)..close].Trim();
    }

    private static string Normalize(string value, BenchmarkVerifierNormalizeV1 options)
    {
        var text = value;
        if (options.StripMarkdown)
        {
            text = MarkdownEmphasis.Replace(text, string.Empty).Replace("`", string.Empty, StringComparison.Ordinal);
        }

        if (options.CollapseWhitespace)
        {
            text = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        }

        return options.Trim ? text.Trim() : text;
    }

    // simplified: the structural subset BenchmarkJudgeVerifierConfig already refuses anything outside of. Keeping the
    // enforced set and the accepted set in one file is what makes "accepted implies enforced" checkable.
    private static string? SchemaFailure(JsonElement schema, JsonElement value, string path)
    {
        if (schema.TryGetProperty("const", out var constant) && !JsonElement.DeepEquals(constant, value))
        {
            return $"{path} is not the required constant.";
        }

        if (schema.TryGetProperty("enum", out var choices)
            && !choices.EnumerateArray().Any(choice => JsonElement.DeepEquals(choice, value)))
        {
            return $"{path} is not one of the permitted values.";
        }

        if (schema.TryGetProperty("type", out var type) && type.GetString() is { } expectedType && !MatchesType(expectedType, value))
        {
            return $"{path} should be {expectedType} but is {value.ValueKind}.";
        }

        if (schema.TryGetProperty("required", out var required) && value.ValueKind == JsonValueKind.Object)
        {
            foreach (var name in required.EnumerateArray())
            {
                if (name.GetString() is { } key && !value.TryGetProperty(key, out _))
                {
                    return $"{path} is missing the required property '{key}'.";
                }
            }
        }

        if (value.ValueKind == JsonValueKind.Object)
        {
            var declared = schema.TryGetProperty("properties", out var properties);
            var closed = schema.TryGetProperty("additionalProperties", out var additional) && additional.ValueKind == JsonValueKind.False;
            foreach (var member in value.EnumerateObject())
            {
                if (declared && properties.TryGetProperty(member.Name, out var memberSchema))
                {
                    if (SchemaFailure(memberSchema, member.Value, $"{path}.{member.Name}") is { } failure)
                    {
                        return failure;
                    }
                }
                else if (closed)
                {
                    return $"{path} carries the unexpected property '{member.Name}'.";
                }
            }
        }

        if (schema.TryGetProperty("items", out var items) && value.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var item in value.EnumerateArray())
            {
                if (SchemaFailure(items, item, $"{path}[{index}]") is { } failure)
                {
                    return failure;
                }

                index++;
            }
        }

        return null;
    }

    private static bool MatchesType(string expected, JsonElement value) =>
        expected switch
        {
            "object" => value.ValueKind == JsonValueKind.Object,
            "array" => value.ValueKind == JsonValueKind.Array,
            "string" => value.ValueKind == JsonValueKind.String,
            "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "null" => value.ValueKind == JsonValueKind.Null,
            "integer" => value.ValueKind == JsonValueKind.Number && IsInteger(value),
            _ => value.ValueKind == JsonValueKind.Number
        };

    private static bool IsInteger(JsonElement number)
    {
        if (number.TryGetInt64(out _))
        {
            return true;
        }

        // Count decimal places exactly. Floating-point conversion can round a fractional answer to an integer.
        var raw = number.GetRawText().AsSpan().TrimStart('-');
        var e = raw.IndexOfAny('e', 'E');
        var mantissa = e < 0 ? raw : raw[..e];
        var point = mantissa.IndexOf('.');
        var whole = point < 0 ? mantissa : mantissa[..point];
        var fraction = point < 0 ? default : mantissa[(point + 1)..].TrimEnd('0');
        var significant = whole.TrimEnd('0');
        if (fraction.IsEmpty && significant.IsEmpty)
        {
            return true;
        }

        var requiredPower = fraction.IsEmpty ? significant.Length - whole.Length : fraction.Length;
        if (e < 0)
        {
            return requiredPower <= 0;
        }

        // A valid JSON exponent outside Int32 has greater magnitude than any possible digit count.
        var exponent = raw[(e + 1)..];
        return int.TryParse(exponent, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var power)
            ? power >= requiredPower
            : exponent[0] != '-';
    }

    private static string Bound(string value, int maximum = MaximumDetailChars) =>
        value.Length <= maximum ? value : string.Concat(value.AsSpan(0, maximum), "…");
}
