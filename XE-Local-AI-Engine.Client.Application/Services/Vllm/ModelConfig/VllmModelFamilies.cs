namespace XE_Local_AI_Engine.Client.Services.Vllm.ModelConfig;

using XE_Local_AI_Engine.Client.Services.Vllm.Catalog;

/// <summary>
///     The parsers and capabilities a custom model starts with, picked by family (<c>architectures[0]</c>, then
///     <c>model_type</c>) and kept only where the chat template carries the format each parser reads.
/// </summary>
/// <remarks>
///     A family row applies a parser only when its marker is in the template, so a Llama 2 or ChatML fine-tune under
///     <c>LlamaForCausalLM</c> starts chat-only instead of failing Verify. Tools also need the template to read
///     <c>tools</c>; reasoning is claimed only with the <c>enable_thinking</c> switch, whose load-test step proves it.
///     An unknown family starts with no parsers. The operator may override every pick; the load test is the proof.
/// </remarks>
public static class VllmModelFamilies
{
    private static readonly Family[] Table =
    [
        new()
        {
            Architectures = ["Qwen2ForCausalLM"],
            ModelTypes = ["qwen2"],
            ToolParser = VllmToolParser.Hermes,
            ToolMarker = "<tool_call>"
        },
        new()
        {
            Architectures = ["Qwen3ForCausalLM", "Qwen3MoeForCausalLM"],
            ModelTypes = ["qwen3", "qwen3_moe"],
            ToolParser = VllmToolParser.Hermes,
            ToolMarker = "<tool_call>",
            ReasoningParser = VllmReasoningParser.Qwen3,
            ReasoningMarker = "<think>"
        },
        new()
        {
            Architectures = ["LlamaForCausalLM"],
            ModelTypes = ["llama"],
            ToolParser = VllmToolParser.Llama3Json,
            ToolMarker = "<|start_header_id|>"
        }
    ];

    /// <summary>Every architecture the table names, which the snapshot must list as text generation.</summary>
    public static IEnumerable<string> KnownArchitectures => Table.SelectMany(static family => family.Architectures);

    /// <summary>The parsers and capabilities the family of <paramref name="facts" /> and its chat template support.</summary>
    public static Pick Resolve(VllmModelConfigFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        var family = Array.Find(Table, family => family.Architectures.Contains(facts.Architecture, StringComparer.Ordinal))
                     ?? Array.Find(Table, family => family.ModelTypes.Contains(facts.ModelType, StringComparer.Ordinal));
        if (family is null)
        {
            return new Pick();
        }

        var template = facts.ChatTemplate;
        var tools = family.ToolParser != VllmToolParser.None && Has(template, family.ToolMarker) && Has(template, "tools");
        var thinking = family.ReasoningParser != VllmReasoningParser.None && Has(template, family.ReasoningMarker) && Has(template, "enable_thinking");
        return new Pick
        {
            ToolParser = tools ? family.ToolParser : VllmToolParser.None,
            ReasoningParser = thinking ? family.ReasoningParser : VllmReasoningParser.None,
            Capabilities = (tools ? VllmModelCapabilities.Tools : VllmModelCapabilities.None)
                           | (thinking
                               ? VllmModelCapabilities.Reasoning | VllmModelCapabilities.ThinkingSwitch | VllmModelCapabilities.ThinkingBudgetCandidate
                               : VllmModelCapabilities.None)
        };
    }

    private static bool Has(string template, string? marker) =>
        marker is not null && template.Contains(marker, StringComparison.Ordinal);

    /// <summary>What a custom model starts with; an unknown family gets none of it.</summary>
    public sealed class Pick
    {
        public VllmToolParser ToolParser { get; init; }

        public VllmReasoningParser ReasoningParser { get; init; }

        public VllmModelCapabilities Capabilities { get; init; }
    }

    private sealed class Family
    {
        public required string[] Architectures { get; init; }

        public required string[] ModelTypes { get; init; }

        public VllmToolParser ToolParser { get; init; }

        public string? ToolMarker { get; init; }

        public VllmReasoningParser ReasoningParser { get; init; }

        public string? ReasoningMarker { get; init; }
    }
}
