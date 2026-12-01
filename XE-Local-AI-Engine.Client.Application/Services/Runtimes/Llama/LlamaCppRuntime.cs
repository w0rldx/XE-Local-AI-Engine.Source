namespace XE_Local_AI_Engine.Client.Services.Runtimes.Llama;

using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>The llama.cpp runtime: GGUF models served by supervised <c>llama-server</c> children within the shared capacity budget.</summary>
public sealed class LlamaCppRuntime : IInferenceRuntime
{
    /// <inheritdoc />
    public string RuntimeId => RuntimeIds.LlamaCpp;

    /// <inheritdoc />
    public RuntimeDescriptor Descriptor { get; } = new()
    {
        RuntimeId = RuntimeIds.LlamaCpp,
        DisplayName = "llama.cpp",
        Formats = [RuntimeArtifactFormat.Gguf],
        Residency = RuntimeResidencyClass.FitEstimatedPool,
        RequiresTurnLease = false,
        Verification = RuntimeVerificationPolicy.OptionalBadge
    };
}
