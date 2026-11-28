namespace XE_Local_AI_Engine.Providers.OpenAICompat.Implementation;

using Microsoft.Extensions.AI;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Providers.OpenAICompatible.Core;

/// <summary>
///     Applies an external model's declared thinking switch, thinking budget and default sampling to a Chat Completions
///     request. A model that declares none of them gets its options back untouched, so its request is byte-identical.
/// </summary>
/// <remarks>
///     Runs on every send, after <see cref="ExternalReasoningEffort" />, so the budget marker it reads is the final
///     per-round value. Explicit turn sampling always wins; only unset values are filled.
/// </remarks>
internal static class ExternalRequestOptions
{
    private const string ChatTemplateKwargsPath = "$.chat_template_kwargs";
    private const string ThinkingBudgetPath = "$.thinking_token_budget";
    private const string TopKPath = "$.top_k";

    private static ReadOnlySpan<byte> ThinkingOnKwargs => "{\"enable_thinking\":true}"u8;

    private static ReadOnlySpan<byte> ThinkingOffKwargs => "{\"enable_thinking\":false}"u8;

    /// <summary>
    ///     Returns <paramref name="options" /> with the model's declarations applied, or the same instance when the
    ///     model declares none. The caller's instance is never mutated.
    /// </summary>
    /// <param name="options">The turn's options; may be <see langword="null" />.</param>
    /// <param name="model">The registered model's declarations.</param>
    public static ChatOptions? Apply(ChatOptions? options, ExternalProviderModelDescriptor model)
    {
        ArgumentNullException.ThrowIfNull(model);

        if (!model.ThinkingSwitch && model.Sampling is null)
        {
            return options;
        }

        bool? thinking = model.ThinkingSwitch ? ResolveThinking(options, model) : null;
        var budget = thinking == true && model.ThinkingBudget ? ResolveBudget(options, model.ContextLength) : null;
        var sampling = model.Sampling;

        var patched = options?.Clone() ?? new ChatOptions();
        if (sampling is not null)
        {
            patched.Temperature ??= sampling.Temperature;
            patched.TopP ??= sampling.TopP;
            patched.PresencePenalty ??= sampling.PresencePenalty;
        }

        // MEAI's OpenAI adapter drops ChatOptions.TopK, so it rides as a raw field; the turn's own value still wins.
        var topK = sampling is null ? null : options?.TopK ?? sampling.TopK;
        if (thinking is null && topK is null)
        {
            return patched;
        }

        return OpenAICompatibleRequestBody.Chain(patched, body =>
        {
            if (thinking is { } enabled)
            {
                OpenAICompatibleRequestBody.SetRawField(body, ChatTemplateKwargsPath, enabled ? ThinkingOnKwargs : ThinkingOffKwargs);
            }

            if (budget is { } tokens)
            {
                OpenAICompatibleRequestBody.SetField(body, ThinkingBudgetPath, tokens);
            }

            if (topK is { } k)
            {
                OpenAICompatibleRequestBody.SetField(body, TopKPath, k);
            }
        });
    }

    /// <summary>
    ///     Off when the effective effort is <c>none</c>, or the think value is <see langword="false" /> or absent;
    ///     otherwise on.
    /// </summary>
    /// <remarks>
    ///     An absent think value means a caller outside the agent factories (a draft, an evaluation, a direct
    ///     inference), which must not inherit a template that thinks by default.
    /// </remarks>
    private static bool ResolveThinking(ChatOptions? options, ExternalProviderModelDescriptor model)
    {
        var properties = options?.AdditionalProperties;
        // The same precedence ExternalReasoningEffort.Apply uses: the turn's selection beats the registered default.
        var selected = properties is not null
                       && properties.TryGetValue<string>(ExternalProviderConstants.ReasoningEffortMarkerKey, out var marker)
            ? marker
            : null;
        var effective = selected ?? model.DefaultReasoningEffort;
        if (string.Equals(effective?.Trim(), "none", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return properties is not null
               && properties.TryGetValue(ExternalProviderConstants.ThinkKey, out var think)
               && think is not (null or false);
    }

    private static int? ResolveBudget(ChatOptions? options, int? contextLength)
    {
        if (options?.AdditionalProperties is not { } properties
            || !properties.TryGetValue<int>(ExternalProviderConstants.ReasoningBudgetMarkerKey, out var marker)
            || marker <= 0)
        {
            return null;
        }

        return contextLength is { } window ? Math.Min(marker, window / 2) : marker;
    }
}
