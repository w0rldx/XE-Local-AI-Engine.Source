namespace XE_Local_AI_Engine.Client.Services.Strata;

using Microsoft.Extensions.AI;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.OpenAICompat;

internal sealed class StrataDirectInference : IRuntimeDirectInference
{
    public string RuntimeId => RuntimeIds.Strata;

    public Task<DirectInferenceCapabilities> GetCapabilitiesAsync(string artifactKey, CancellationToken ct) =>
        Task.FromResult(new DirectInferenceCapabilities
        {
            Usage = true,
            Timings = false,
            Logprobs = DirectInferenceLogprobs.None,
            MaxTopLogprobs = 0,
            ThinkingSwitch = true,
            ReasoningBudget = false,
            Tokenize = false,
            TokenSpecialMarks = false
        });

    public ChatOptions Shape(ChatOptions options, DirectInferenceShaping shaping)
    {
        var shaped = options.Clone();
        var properties = shaped.AdditionalProperties = options.AdditionalProperties?.Clone() ?? [];
        properties[ExternalProviderConstants.ThinkKey] = !shaping.DisableThinking;
        return shaped;
    }

    public DirectInferenceSignals Read(ChatResponseUpdate update) =>
        new()
        {
            Logprobs = []
        };

    public Task<PromptTokenization?> TokenizeAsync(string artifactKey, PromptTokenizationRequest request, CancellationToken ct) =>
        Task.FromResult<PromptTokenization?>(null);
}
