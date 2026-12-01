namespace XE_Local_AI_Engine.Client.Services.Training.Runs;

using System.Text.Json;
using XE_Local_AI_Engine.Client.Services.Training.BaseArtifacts;
using XE_Local_AI_Engine.Client.Services.Training.Datasets;

/// <summary>
///     Sizes one QLoRA run against the host: constants up front, one pure computation, mirroring
///     <c>MemoryFitEstimator</c>'s shape but sizing against parameter count and the activation levers rather than
///     GGUF quant bytes, because nothing here is a GGUF.
/// </summary>
/// <remarks>
///     The 4-bit frozen base dominates at ≈0.6 bytes/param (packed 4 bits plus NF4 scale
///     overhead); the bf16 LoRA weights and their two 8-bit Adam moment buffers cost ≈4 bytes per TRAINABLE param; activations
///     are budgeted as a headroom term with the batch/sequence lever kept linear, because gradient checkpointing keeps them
///     proportional to a few layers. Fail-safes: a headroom fraction on the fixed cost, and a floor at the frozen 4-bit weights
///     plus a CUDA context — NOT fp16 weights, which would make every estimate the floor (8B QLoRA sits near 6 GB).
/// </remarks>
public static class TrainingFootprintEstimator
{
    /// <summary>Bytes per parameter of the frozen 4-bit base, including per-block quantization scales.</summary>
    public const double QuantizedBytesPerParameter = 0.6;

    /// <summary>bf16 adapter weights (2) plus the two 8-bit Adam moment buffers (1 each), per trainable parameter.</summary>
    public const double TrainableBytesPerParameter = 4.0;

    /// <summary>CUDA context, cuBLAS handles and the driver's own allocations.</summary>
    public const long CudaContextOverheadBytes = 1L * 1024 * 1024 * 1024;

    public const double ActivationHeadroomFraction = 0.18;

    /// <summary>How many layers' worth of activations survive gradient checkpointing, as a budgeting constant.</summary>
    private const int CheckpointedLayerEquivalent = 8;

    /// <summary>bf16 activations.</summary>
    private const int ActivationBytesPerElement = 2;

    /// <summary>Above this the run is marked experimental — it is beyond what this feature has been exercised on.</summary>
    public const long ExperimentalParameterThreshold = 27_000_000_000L;

    /// <summary>LoRA touches the four attention projections plus the three MLP projections.</summary>
    private const int AttentionProjectionCount = 4;

    private const int MlpProjectionCount = 3;

    /// <summary>Host RAM the trainer needs beyond the GPU: the process, the tokenized dataset and the dataloader.</summary>
    private const long HostRamBytes = 6L * 1024 * 1024 * 1024;

    public static TrainingFootprintEstimate Estimate(long parameterCount, BaseCheckpointConfigV1 config, TrainingRunOptionsV1 options)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(options);

        var trainable = EstimateTrainableParameters(config, options.LoraR);
        var fixedCost = (long)((parameterCount * QuantizedBytesPerParameter) + (trainable * TrainableBytesPerParameter));

        var hiddenSize = config.HiddenSize ?? 0;
        var layers = Math.Min(config.NumHiddenLayers ?? 0, CheckpointedLayerEquivalent);
        var activations = (long)options.PerDeviceTrainBatchSize
                          * options.MaxSeqLength
                          * hiddenSize
                          * Math.Max(layers, val2: 1)
                          * ActivationBytesPerElement;

        var gpuBytes = fixedCost
                       + activations
                       + (long)(fixedCost * ActivationHeadroomFraction)
                       + CudaContextOverheadBytes;

        // The fail-safe floor: the frozen 4-bit weights plus a CUDA context have to be resident no matter what the
        // rest of the formula says, so a shape this estimator could not read still cannot produce a tiny answer.
        gpuBytes = Math.Max(gpuBytes, (long)(parameterCount * QuantizedBytesPerParameter) + CudaContextOverheadBytes);
        return new TrainingFootprintEstimate
        {
            GpuBytes = gpuBytes,
            RamBytes = HostRamBytes,
            ParameterCount = parameterCount,
            TrainableParameterCount = trainable,
            Experimental = parameterCount >= ExperimentalParameterThreshold
        };
    }

    /// <summary>
    ///     LoRA parameter count: two <c>r</c>-rank factors per adapted projection. The four attention projections are
    ///     square in the hidden size; the three MLP projections span hidden↔intermediate.
    /// </summary>
    public static long EstimateTrainableParameters(BaseCheckpointConfigV1 config, int loraRank)
    {
        ArgumentNullException.ThrowIfNull(config);
        var hiddenSize = (long)(config.HiddenSize ?? 0);
        if (hiddenSize <= 0 || loraRank <= 0)
        {
            return 0;
        }

        var layers = (long)Math.Max(config.NumHiddenLayers ?? 0, val2: 1);
        // Most Llama-architecture repos declare intermediate_size; 4x hidden is the family's usual ratio when absent.
        var intermediate = (long)(config.IntermediateSize ?? (config.HiddenSize!.Value * 4));
        var attention = AttentionProjectionCount * 2L * loraRank * hiddenSize;
        var mlp = MlpProjectionCount * (long)loraRank * (hiddenSize + intermediate);
        return layers * (attention + mlp);
    }

    /// <summary>Total parameter count derived from the checkpoint's own weight bytes.</summary>
    /// <remarks>
    ///     There is no safetensors header reader in this repo and none is needed: the manifest already records every
    ///     shard's size and a checkpoint's storage dtype is declared in its config, so bytes ÷ bytes-per-parameter is
    ///     both simpler and accurate to within the tied-embedding rounding the headroom term already absorbs.
    /// </remarks>
    public static long EstimateParameterCount(IReadOnlyList<BaseArtifactFileView> files, BaseCheckpointConfigV1 config)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(config);

        var weightBytes = files.Where(static file => string.Equals(file.Role, "Weights", StringComparison.OrdinalIgnoreCase))
                               .Where(static file => file.FileName.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase))
                               .Sum(static file => file.SizeBytes);
        var bytesPerParameter = BytesPerParameter(config.DeclaredDtype);
        return bytesPerParameter <= 0 ? 0 : (long)(weightBytes / bytesPerParameter);
    }

    private static double BytesPerParameter(string? dtype) =>
        dtype?.ToUpperInvariant() switch
        {
            "FLOAT32" or "FLOAT" => 4,
            "BFLOAT16" or "FLOAT16" or "HALF" => 2,
            "FLOAT8_E4M3FN" or "FLOAT8_E5M2" or "INT8" or "UINT8" => 1,
            // Undeclared or unrecognised: 1 byte over-counts parameters for any wider whole-byte storage (refuse, not admit).
            // It does NOT bound packed sub-byte weights (4-bit or lower), which hold more than one parameter per byte.
            _ => 1
        };

    /// <summary>Tolerant <c>config.json</c> read: only a document that will not parse at all returns null.</summary>
    /// <remarks>
    ///     A repository is free to omit any field, so a partial parse is normal. A multimodal checkpoint keeps its shape under
    ///     <c>text_config</c>, whose fields fill whatever the top level leaves out.
    /// </remarks>
    public static BaseCheckpointConfigV1? ReadConfigOrNull(string configPath)
    {
        if (string.IsNullOrWhiteSpace(configPath) || !File.Exists(configPath))
        {
            return null;
        }

        try
        {
            using var stream = File.OpenRead(configPath);
            var config = JsonSerializer.Deserialize<BaseCheckpointConfigV1>(stream, TrainingJson.Options);
            return config?.TextConfig is not { } text
                ? config
                : config with
                {
                    HiddenSize = config.HiddenSize ?? text.HiddenSize,
                    IntermediateSize = config.IntermediateSize ?? text.IntermediateSize,
                    NumHiddenLayers = config.NumHiddenLayers ?? text.NumHiddenLayers,
                    NumAttentionHeads = config.NumAttentionHeads ?? text.NumAttentionHeads,
                    VocabSize = config.VocabSize ?? text.VocabSize,
                    MaxPositionEmbeddings = config.MaxPositionEmbeddings ?? text.MaxPositionEmbeddings,
                    // Root before text_config, dtype before torch_dtype at each level; DeclaredDtype then reads Dtype first.
                    Dtype = config.Dtype ?? config.TorchDtype ?? text.Dtype ?? text.TorchDtype,
                    LayerTypes = config.LayerTypes ?? text.LayerTypes,
                    FullAttentionInterval = config.FullAttentionInterval ?? text.FullAttentionInterval,
                    // The trace reads the text model's own value, as transformers' get_text_config does.
                    OutputRouterLogits = text.OutputRouterLogits ?? config.OutputRouterLogits
                };
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
