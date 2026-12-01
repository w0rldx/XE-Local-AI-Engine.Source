namespace XE_Local_AI_Engine.Client.Services.Vllm;

using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>The managed vLLM runtime's registration: safetensors models on one fixed-footprint server, verified before they are offered.</summary>
public sealed class VllmRuntime : IInferenceRuntime
{
    private static readonly RuntimeDescriptor Fixed = new()
    {
        RuntimeId = RuntimeIds.Vllm,
        DisplayName = "vLLM",
        Formats = [RuntimeArtifactFormat.Safetensors],
        Residency = RuntimeResidencyClass.FixedFootprintTenant,
        RequiresTurnLease = true,
        Verification = RuntimeVerificationPolicy.RequiredBeforeOffer
    };

    public string RuntimeId => RuntimeIds.Vllm;

    public RuntimeDescriptor Descriptor => Fixed;
}
