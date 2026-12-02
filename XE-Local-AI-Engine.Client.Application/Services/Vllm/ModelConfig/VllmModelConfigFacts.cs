namespace XE_Local_AI_Engine.Client.Services.Vllm.ModelConfig;

using System.Text.Json;

/// <summary>What <see cref="VllmModelConfigReader" /> read from a repo's configs: the identity, the quantization inputs, the KV shape and the chat template.</summary>
public sealed class VllmModelConfigFacts
{
    /// <summary>The one <c>architectures</c> entry of <c>config.json</c>.</summary>
    public required string Architecture { get; init; }

    public required string ModelType { get; init; }

    /// <summary><c>dtype</c>, else <c>torch_dtype</c>, or <see langword="null" /> when neither is set.</summary>
    public string? Dtype { get; init; }

    /// <summary>The <c>quantization_config</c> object of <c>config.json</c>, or <see langword="null" /> for an unquantized checkpoint.</summary>
    public JsonElement? QuantizationConfig { get; init; }

    /// <summary><c>quantization.quant_algo</c> of <c>hf_quant_config.json</c>, or <see langword="null" /> when the repo has no such file.</summary>
    public string? HfQuantAlgo { get; init; }

    /// <summary>Layers whose KV cache grows with the whole context (all of them without <c>layer_types</c>).</summary>
    public required int FullAttentionLayers { get; init; }

    /// <summary>Layers whose KV cache is bounded by <see cref="SlidingWindow" />; linear and recurrent layers count in neither.</summary>
    public required int SlidingAttentionLayers { get; init; }

    /// <summary>The sliding window in tokens, or 0 when no layer slides.</summary>
    public required int SlidingWindow { get; init; }

    public required int NumKeyValueHeads { get; init; }

    public required int HeadDim { get; init; }

    /// <summary>The smallest of <c>max_position_embeddings</c>, <c>n_positions</c>, <c>max_seq_len</c> and <c>seq_length</c> present; rope scaling ignored.</summary>
    public required int NativeMaxContext { get; init; }

    /// <summary>The full chat template text, every named template of a list joined, so markers are searched in all of it.</summary>
    public required string ChatTemplate { get; init; }
}
