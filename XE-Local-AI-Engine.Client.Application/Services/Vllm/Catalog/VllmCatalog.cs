namespace XE_Local_AI_Engine.Client.Services.Vllm.Catalog;

using XE_Local_AI_Engine.Providers.Abstractions.External;

/// <summary>
///     The static table of models the managed vLLM runtime can serve (ADR 0025). Two pinned entries; there is no remote
///     catalog and no operator-entered model.
/// </summary>
/// <remarks>
///     Every field is typed (parsers and flags are enums), so an entry cannot express <c>--trust-remote-code</c> or any
///     other free-form server switch. <c>VllmCatalogTests</c> validates the table.
/// </remarks>
public static class VllmCatalog
{
    private static readonly Version Blackwell = new(12, 0);

    /// <summary>Every catalog entry, in display order.</summary>
    public static IReadOnlyList<VllmCatalogEntry> Entries { get; } =
    [
        new()
        {
            Id = "qwen3.5-9b-nvfp4",
            CatalogModelId = "qwen3.5-9b",
            Architecture = "Qwen3_5ForConditionalGeneration",
            ModelType = "qwen3_5",
            DisplayName = "Qwen3.5 9B (NVFP4)",
            Repo = "RedHatAI/Qwen3.5-9B-NVFP4",
            Revision = "a4df85a20fb7e54740f564f15af0c2f5d9c6616c",
            License = "apache-2.0",
            ApproxDownloadBytes = 9_381_207_329,

            // The measured serving footprint at a 16k context with four sequences; the host RAM was measured beside it.
            GpuMemoryGiB = 13.4,
            HostRamGiB = 8,
            MinComputeCapability = Blackwell,
            MaxModelLen = 16384,

            // The hybrid attention layout runs out of KV blocks at the server's default sequence count.
            MaxNumSeqs = 4,
            ToolParser = VllmToolParser.Qwen3Coder,
            ReasoningParser = VllmReasoningParser.Qwen3,
            Switches = VllmServeSwitches.DisableFlashInferAutotune,
            Capabilities = VllmModelCapabilities.Tools
                           | VllmModelCapabilities.Reasoning
                           | VllmModelCapabilities.ThinkingSwitch
                           | VllmModelCapabilities.ThinkingBudgetCandidate,

            // The Qwen3.5 card's thinking-mode preset for precise tasks. Its general preset's presence penalty applies to
            // every generated token and turns long answers into word salad; an explicit 0 keeps the wire value visible.
            Sampling = new ExternalProviderSamplingDefaults
            {
                Temperature = 0.6f,
                TopP = 0.95f,
                TopK = 20,
                PresencePenalty = 0f
            }
        },
        new()
        {
            Id = "gemma-4-26b-a4b-nvfp4",
            CatalogModelId = "gemma4-26b-a4b",
            Architecture = "Gemma4ForConditionalGeneration",
            ModelType = "gemma4",
            DisplayName = "Gemma 4 26B A4B (NVFP4)",
            Repo = "nvidia/Gemma-4-26B-A4B-NVFP4",
            Revision = "a19cfe00be84568a6867111c9a68c9c44fdcffe6",
            License = "apache-2.0",
            ApproxDownloadBytes = 18_825_668_663,

            // The measured serving footprint at a 16k context (the spike's 22.3 GiB was a larger, earlier measurement); the host
            // RAM was measured beside it.
            GpuMemoryGiB = 21.6,
            HostRamGiB = 8,
            MinComputeCapability = Blackwell,
            MaxModelLen = 16384,
            MaxNumSeqs = 4,
            ToolParser = VllmToolParser.Gemma4,
            ReasoningParser = VllmReasoningParser.Gemma4,
            Switches = VllmServeSwitches.DisableFlashInferAutotune,
            Capabilities = VllmModelCapabilities.Tools
                           | VllmModelCapabilities.Vision
                           | VllmModelCapabilities.Reasoning
                           | VllmModelCapabilities.ThinkingSwitch
                           | VllmModelCapabilities.ThinkingBudgetCandidate,

            // Gemma's published defaults.
            Sampling = new ExternalProviderSamplingDefaults
            {
                Temperature = 1.0f,
                TopP = 0.95f,
                TopK = 64
            }
        }
    ];

    /// <summary>The entry with <paramref name="id" /> (ordinal), or <see langword="null" />.</summary>
    public static VllmCatalogEntry? Find(string? id) =>
        Entries.FirstOrDefault(entry => string.Equals(entry.Id, id, StringComparison.Ordinal));

    /// <summary>The server's name for <paramref name="parser" />, or <see langword="null" /> for none.</summary>
    public static string? ToolParserName(VllmToolParser parser) =>
        parser switch
        {
            VllmToolParser.None => null,
            VllmToolParser.Qwen3Coder => "qwen3_coder",
            VllmToolParser.Gemma4 => "gemma4",
            VllmToolParser.Hermes => "hermes",
            VllmToolParser.Llama3Json => "llama3_json",
            _ => throw new ArgumentOutOfRangeException(nameof(parser), parser, "Unknown vLLM tool parser.")
        };

    /// <summary>The server's name for <paramref name="parser" />, or <see langword="null" /> for none.</summary>
    public static string? ReasoningParserName(VllmReasoningParser parser) =>
        parser switch
        {
            VllmReasoningParser.None => null,
            VllmReasoningParser.Qwen3 => "qwen3",
            VllmReasoningParser.Gemma4 => "gemma4",
            _ => throw new ArgumentOutOfRangeException(nameof(parser), parser, "Unknown vLLM reasoning parser.")
        };
}
