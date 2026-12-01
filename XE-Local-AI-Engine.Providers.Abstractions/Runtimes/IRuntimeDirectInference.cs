namespace XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

using Microsoft.Extensions.AI;

/// <summary>The optional direct-inference facet of a runtime: per-model capabilities, request shaping, stream signals and prompt tokenization.</summary>
public interface IRuntimeDirectInference : IRuntimeFacet
{
    /// <summary>What direct inference may ask of the model; the caller refuses a request the capabilities do not allow.</summary>
    Task<DirectInferenceCapabilities> GetCapabilitiesAsync(string artifactKey, CancellationToken ct);

    /// <summary>Puts an allowed request's settings on the options; the caller sends what it returns, which may be a new instance.</summary>
    ChatOptions Shape(ChatOptions options, DirectInferenceShaping shaping);

    /// <summary>The logprobs and timings one streamed update carries in the runtime's wire format.</summary>
    DirectInferenceSignals Read(ChatResponseUpdate update);

    /// <summary>Tokenizes a prompt with the model's template, only when it is loaded now: <see langword="null" /> when not, and nothing loads, starts or drains.</summary>
    Task<PromptTokenization?> TokenizeAsync(string artifactKey, PromptTokenizationRequest request, CancellationToken ct);
}
