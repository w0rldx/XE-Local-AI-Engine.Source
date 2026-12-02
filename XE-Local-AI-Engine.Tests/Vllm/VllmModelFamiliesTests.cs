namespace XE_Local_AI_Engine.Tests.Vllm;

using XE_Local_AI_Engine.Client.Services.Vllm.Catalog;
using XE_Local_AI_Engine.Client.Services.Vllm.ModelConfig;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>Family parsers apply only with their template markers; reasoning only with the thinking switch; an unknown family is chat-only.</summary>
[Category(TestCategories.Unit)]
public sealed class VllmModelFamiliesTests
{
    internal const VllmModelCapabilities Thinking = VllmModelCapabilities.Reasoning | VllmModelCapabilities.ThinkingSwitch | VllmModelCapabilities.ThinkingBudgetCandidate;

    private const string QwenTemplate = "{% if tools %}<tools>{{ tools }}</tools> reply in <tool_call>{% endif %}{% if enable_thinking %}<think>{% endif %}";
    private const string LlamaTemplate = "{% if tools %}{{ tools | tojson }}{% endif %}<|start_header_id|>user<|end_header_id|>";
    private const string ChatMlTemplate = "{% if tools %}{{ tools }}{% endif %}<|im_start|>user<|im_end|>";

    [Test]
    [Arguments("Qwen2ForCausalLM", "qwen2", VllmToolParser.Hermes, VllmReasoningParser.None, VllmModelCapabilities.Tools)]
    [Arguments("Qwen3ForCausalLM", "qwen3", VllmToolParser.Hermes, VllmReasoningParser.Qwen3, VllmModelCapabilities.Tools | Thinking)]
    [Arguments("Qwen3MoeForCausalLM", "qwen3_moe", VllmToolParser.Hermes, VllmReasoningParser.Qwen3, VllmModelCapabilities.Tools | Thinking)]
    [Arguments("SomeQwen3Variant", "qwen3", VllmToolParser.Hermes, VllmReasoningParser.Qwen3, VllmModelCapabilities.Tools | Thinking)]
    public void EachQwenRow_PicksItsParsers(string architecture, string modelType, VllmToolParser tool, VllmReasoningParser reasoning, VllmModelCapabilities capabilities) =>
        AssertPick(Resolve(architecture, modelType, QwenTemplate), tool, reasoning, capabilities);

    [Test]
    public void TheLlamaRow_PicksLlama3Json_OnlyForTheLlama3Format()
    {
        AssertPick(Resolve("LlamaForCausalLM", "llama", LlamaTemplate), VllmToolParser.Llama3Json, VllmReasoningParser.None, VllmModelCapabilities.Tools);

        // A ChatML or Llama 2 fine-tune under the same architecture lacks the header marker: chat only, never a failing Verify.
        AssertPick(Resolve("LlamaForCausalLM", "llama", ChatMlTemplate), VllmToolParser.None, VllmReasoningParser.None, VllmModelCapabilities.None);
        AssertPick(Resolve("LlamaForCausalLM", "llama", "[INST] {{ message }} [/INST]"), VllmToolParser.None, VllmReasoningParser.None, VllmModelCapabilities.None);
    }

    [Test]
    public void EachMarkerIsRequired()
    {
        AssertPick(Resolve("Qwen3ForCausalLM", "qwen3", "{% if tools %}{{ tools }}{% endif %}{% if enable_thinking %}<think>{% endif %}"),
            VllmToolParser.None, VllmReasoningParser.Qwen3, Thinking);
        AssertPick(Resolve("Qwen3ForCausalLM", "qwen3", "<tool_call> <think>"), VllmToolParser.None, VllmReasoningParser.None, VllmModelCapabilities.None);
        AssertPick(Resolve("Qwen3ForCausalLM", "qwen3", "{{ tools }} <tool_call> {{ enable_thinking }}"),
            VllmToolParser.Hermes, VllmReasoningParser.None, VllmModelCapabilities.Tools);
    }

    [Test]
    public void AnUnknownFamily_StartsChatOnly_EvenWithEveryMarker() =>
        AssertPick(Resolve("GraniteForCausalLM", "granite", QwenTemplate + LlamaTemplate), VllmToolParser.None, VllmReasoningParser.None, VllmModelCapabilities.None);

    [Test]
    public void AMarkerFarIntoALongTemplate_IsFound() =>
        AssertPick(Resolve("Qwen2ForCausalLM", "qwen2", new string('x', 20_000) + QwenTemplate),
            VllmToolParser.Hermes, VllmReasoningParser.None, VllmModelCapabilities.Tools);

    private static VllmModelFamilies.Pick Resolve(string architecture, string modelType, string template) =>
        VllmModelFamilies.Resolve(new VllmModelConfigFacts
        {
            Architecture = architecture,
            ModelType = modelType,
            FullAttentionLayers = 4,
            SlidingAttentionLayers = 0,
            SlidingWindow = 0,
            NumKeyValueHeads = 2,
            HeadDim = 64,
            NativeMaxContext = 32768,
            ChatTemplate = template
        });

    private static void AssertPick(VllmModelFamilies.Pick pick, VllmToolParser tool, VllmReasoningParser reasoning, VllmModelCapabilities capabilities)
    {
        AssertEx.Equal(tool, pick.ToolParser);
        AssertEx.Equal(reasoning, pick.ReasoningParser);
        AssertEx.Equal(capabilities, pick.Capabilities);
    }
}
