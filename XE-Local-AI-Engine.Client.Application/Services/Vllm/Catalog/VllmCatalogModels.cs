namespace XE_Local_AI_Engine.Client.Services.Vllm.Catalog;

using XE_Local_AI_Engine.Providers.Abstractions.External;

/// <summary>The vLLM tool-call parsers an entry may name; <see cref="VllmCatalog.ToolParserName" /> maps each to its server value.</summary>
public enum VllmToolParser
{
    None = 0,
    Qwen3Coder = 1,
    Gemma4 = 2,

    /// <summary>The <c>&lt;tool_call&gt;</c> JSON format of the Qwen2 and Qwen3 families.</summary>
    Hermes = 3,

    /// <summary>The JSON tool calls of the Llama 3 chat format.</summary>
    Llama3Json = 4
}

/// <summary>The vLLM reasoning parsers an entry may name; <see cref="VllmCatalog.ReasoningParserName" /> maps each to its server value.</summary>
public enum VllmReasoningParser
{
    None = 0,
    Qwen3 = 1,
    Gemma4 = 2
}

/// <summary>Fixed serve switches a catalog entry turns on. A typed set, so no entry can carry a free-form flag.</summary>
[Flags]
public enum VllmServeSwitches
{
    None = 0,

    /// <summary>NVFP4 builds need FlashInfer's autotune off; with it on the first start stalls and ignores SIGTERM.</summary>
    DisableFlashInferAutotune = 1
}

/// <summary>What a catalog entry declares; the load test proves each declared one on this node.</summary>
[Flags]
public enum VllmModelCapabilities
{
    None = 0,
    Tools = 1,
    Vision = 2,
    Reasoning = 4,

    /// <summary>The chat template reads <c>chat_template_kwargs.enable_thinking</c>.</summary>
    ThinkingSwitch = 8,

    /// <summary>A <c>thinking_token_budget</c> may work; only a passed load-test step offers it (<c>BudgetSupported</c>).</summary>
    ThinkingBudgetCandidate = 16
}

/// <summary>One pinned model the managed vLLM runtime can serve. Every value is a catalog constant, never operator input.</summary>
public sealed record VllmCatalogEntry
{
    public string? Architecture { get; init; }
    public string? ModelType { get; init; }

    /// <summary>The wire id (<c>--served-model-name</c>) and the route segment; also the projected external wire id.</summary>
    public required string Id { get; init; }

    public required string DisplayName { get; init; }

    /// <summary>The Hugging Face repository, <c>org/name</c>.</summary>
    public required string Repo { get; init; }

    /// <summary>The pinned 40-hex commit; a branch name would let the same entry describe different weights.</summary>
    public required string Revision { get; init; }

    /// <summary>The license as the repository declares it, shown before download.</summary>
    public required string License { get; init; }

    public required long ApproxDownloadBytes { get; init; }

    /// <summary>The measured GPU footprint at <see cref="MaxModelLen" /> and <see cref="MaxNumSeqs" />, in GiB.</summary>
    public required double GpuMemoryGiB { get; init; }

    public required double HostRamGiB { get; init; }

    /// <summary>The lowest CUDA compute capability the weights' format runs on (NVFP4 needs Blackwell, 12.0).</summary>
    public required Version MinComputeCapability { get; init; }

    public required int MaxModelLen { get; init; }

    public required int MaxNumSeqs { get; init; }

    public required VllmToolParser ToolParser { get; init; }

    public required VllmReasoningParser ReasoningParser { get; init; }

    public required VllmServeSwitches Switches { get; init; }

    public required VllmModelCapabilities Capabilities { get; init; }

    /// <summary>The model card's recommended sampling, filled into a request only where the turn left a value unset.</summary>
    public ExternalProviderSamplingDefaults? Sampling { get; init; }

    /// <summary>The curated model catalog's id of the model this entry serves; <see langword="null" /> for an operator-added model. Never a launch value.</summary>
    public string? CatalogModelId { get; init; }
}
