namespace XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>The runtime ids of the inference runtimes the node ships, as they appear in a <see cref="RuntimeModelId" />.</summary>
public static class RuntimeIds
{
    /// <summary>The llama.cpp runtime, serving GGUF models through supervised <c>llama-server</c> children.</summary>
    public const string LlamaCpp = "llamacpp";

    /// <summary>The opt-in Strata runtime serving qualified local GGUFs.</summary>
    public const string Strata = "strata";

    /// <summary>The managed vLLM runtime, serving safetensors models.</summary>
    public const string Vllm = "vllm";
}
