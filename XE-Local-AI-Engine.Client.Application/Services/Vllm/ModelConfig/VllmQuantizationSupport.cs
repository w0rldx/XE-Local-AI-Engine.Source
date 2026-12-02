namespace XE_Local_AI_Engine.Client.Services.Vllm.ModelConfig;

using System.Text.Json;
using XE_Local_AI_Engine.Client.Services.Vllm.Catalog;

/// <summary>
///     The quantization decision table for custom models, one row per served weight format with its lowest compute
///     capability, serve switches and KV-cache element size; every combination not listed is refused.
/// </summary>
/// <remarks>
///     A gate, not a speed promise: the per-node load test decides whether a model that passes it runs. FP8 starts at
///     compute capability 8.9 (an operator decision), NVFP4 at 10.0, everything else at the runtime's 8.0 floor. A
///     <c>kv_cache_scheme</c> is allowed only absent or as 8-bit float, which halves the KV element size.
/// </remarks>
public static class VllmQuantizationSupport
{
    private static readonly Version Ampere = new(8, 0);
    private static readonly Version Ada = new(8, 9);
    private static readonly Version Fp4 = new(10, 0);

    /// <summary>The row <paramref name="facts" /> fall into.</summary>
    /// <exception cref="VllmModelRefusedException">No row matches, or <c>config.json</c> and <c>hf_quant_config.json</c> disagree.</exception>
    public static Classification Classify(VllmModelConfigFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        if (facts.QuantizationConfig is not { } config)
        {
            return facts.HfQuantAlgo is { } algo ? ModelOpt(algo, kvBytes: 2) : Unquantized(facts.Dtype);
        }

        var kvBytes = KvCacheBytes(config);
        var method = Text(config, "quant_method");
        if (method is "modelopt" or "modelopt_fp4" or "modelopt_fp8")
        {
            var algo = Text(config, "quant_algo") ?? method switch
            {
                "modelopt_fp4" => "NVFP4",
                "modelopt_fp8" => "FP8",
                _ => null
            };
            return facts.HfQuantAlgo is null || string.Equals(facts.HfQuantAlgo, algo, StringComparison.Ordinal)
                ? ModelOpt(algo, kvBytes)
                : throw Disagreeing();
        }

        if (facts.HfQuantAlgo is not null)
        {
            throw Disagreeing();
        }

        return method switch
        {
            "fp8" => Fp8(config, kvBytes),
            "awq" => Int(config, "bits") == 4 && Text(config, "version") is null or "gemm" or "GEMM"
                ? Make(VllmQuantizationRow.Awq, Ampere, kvBytes)
                : throw Unsupported("this AWQ variant"),
            "gptq" => Int(config, "bits") is 4 or 8 && Bool(config, "sym") == true
                ? Make(VllmQuantizationRow.Gptq, Ampere, kvBytes)
                : throw Unsupported("this GPTQ variant"),
            "compressed-tensors" => CompressedTensors(config, kvBytes),
            _ => throw Unsupported($"the quantization method {VllmModelConfigReader.Quote(method)}")
        };
    }

    private static Classification Unquantized(string? dtype) =>
        dtype switch
        {
            "bfloat16" => Make(VllmQuantizationRow.Bf16, Ampere, 2),
            "float16" => Make(VllmQuantizationRow.Fp16, Ampere, 2),
            null => throw VllmModelConfigReader.Refused("config.json declares no dtype, so the engine cannot size an unquantized checkpoint."),
            _ => throw Unsupported($"unquantized {VllmModelConfigReader.Quote(dtype)} weights")
        };

    private static Classification ModelOpt(string? algo, int kvBytes) =>
        algo switch
        {
            "FP8" => Make(VllmQuantizationRow.ModelOptFp8, Ada, kvBytes),
            "NVFP4" => Make(VllmQuantizationRow.ModelOptNvfp4, Fp4, kvBytes, VllmServeSwitches.DisableFlashInferAutotune),
            _ => throw Unsupported($"the ModelOpt algorithm {VllmModelConfigReader.Quote(algo)}")
        };

    private static Classification Fp8(JsonElement config, int kvBytes)
    {
        var activations = Text(config, "activation_scheme");
        if (!config.TryGetProperty("weight_block_size", out var block) || block.ValueKind == JsonValueKind.Null)
        {
            return activations is "dynamic" or "static" ? Make(VllmQuantizationRow.Fp8PerTensor, Ada, kvBytes) : throw Unsupported("this FP8 activation scheme");
        }

        var isBlock128 = block.ValueKind == JsonValueKind.Array && block.GetArrayLength() == 2
                                                                && block.EnumerateArray().All(static size => size.ValueKind == JsonValueKind.Number && size.TryGetInt32(out var value) && value == 128);
        return isBlock128 && activations == "dynamic"
            ? Make(VllmQuantizationRow.Fp8BlockWise, Ada, kvBytes)
            : throw Unsupported("block-wise FP8 other than 128×128 with dynamic activations");
    }

    private static Classification CompressedTensors(JsonElement config, int kvBytes)
    {
        if (config.TryGetProperty("sparsity_config", out var sparsity) && sparsity.ValueKind != JsonValueKind.Null)
        {
            throw Unsupported("sparse compressed-tensors checkpoints");
        }

        if (!config.TryGetProperty("config_groups", out var groups) || groups.ValueKind != JsonValueKind.Object || !groups.EnumerateObject().Any())
        {
            throw Unsupported("compressed-tensors without config_groups");
        }

        // Before any group's format is read: reading a property of a null or scalar throws.
        if (groups.EnumerateObject().Any(static group => group.Value.ValueKind != JsonValueKind.Object))
        {
            throw Unsupported("compressed-tensors config_groups entries that are not objects");
        }

        var format = Text(config, "format");
        var rows = groups.EnumerateObject().Select(group => GroupRow(group.Value, GroupFormat(format, group.Value))).Distinct().ToList();
        if (rows.Count != 1)
        {
            throw Unsupported("mixed compressed-tensors groups");
        }

        return rows[0] switch
        {
            VllmQuantizationRow.CompressedTensorsFp8 => Make(rows[0], Ada, kvBytes),
            VllmQuantizationRow.CompressedTensorsNvfp4 => Make(rows[0], Fp4, kvBytes, VllmServeSwitches.DisableFlashInferAutotune),
            _ => Make(rows[0], Ampere, kvBytes)
        };
    }

    // Each group's own format is read and type-checked before the root's applies, so a root format never hides a malformed or different one.
    private static string? GroupFormat(string? rootFormat, JsonElement group) =>
        Text(group, "format") switch
        {
            null => rootFormat,
            var own when rootFormat is null || own == rootFormat => own,
            _ => throw Unsupported("compressed-tensors groups whose format differs from the root format")
        };

    private static VllmQuantizationRow GroupRow(JsonElement group, string? format)
    {
        var weights = group.TryGetProperty("weights", out var w) && w.ValueKind == JsonValueKind.Object ? w : default;
        // Only a missing or null input_activations means "weight-only"; any other non-object is malformed, never absent.
        var inputs = group.TryGetProperty("input_activations", out var i) && i.ValueKind != JsonValueKind.Null ? i : default;
        if (inputs.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Object))
        {
            throw Unsupported("compressed-tensors input_activations that are not objects");
        }

        var hasInputs = inputs.ValueKind == JsonValueKind.Object;
        var weightType = weights.ValueKind == JsonValueKind.Object ? Text(weights, "type") : null;
        var weightBits = weights.ValueKind == JsonValueKind.Object ? Int(weights, "num_bits") : null;
        var row = (format, weightType, weightBits, hasInputs) switch
        {
            ("pack-quantized", "int", 4, false) => VllmQuantizationRow.CompressedTensorsW4A16,
            ("pack-quantized", "int", 8, false) => VllmQuantizationRow.CompressedTensorsW8A16,
            ("float-quantized" or "naive-quantized", "float", 8, true) when Text(inputs, "type") == "float" && Int(inputs, "num_bits") == 8 =>
                VllmQuantizationRow.CompressedTensorsFp8,
            ("nvfp4-pack-quantized", "float", 4, true) when Int(weights, "group_size") == 16 && Text(inputs, "type") == "float" && Int(inputs, "num_bits") == 4 =>
                VllmQuantizationRow.CompressedTensorsNvfp4,
            _ => (VllmQuantizationRow?)null
        };
        if (row is VllmQuantizationRow.CompressedTensorsW4A16 or VllmQuantizationRow.CompressedTensorsW8A16 && Text(weights, "strategy") is not ("group" or "channel"))
        {
            row = null;
        }

        return row ?? throw Unsupported($"the compressed-tensors scheme {VllmModelConfigReader.Quote(format)}");
    }

    private static int KvCacheBytes(JsonElement config)
    {
        if (!config.TryGetProperty("kv_cache_scheme", out var scheme) || scheme.ValueKind == JsonValueKind.Null)
        {
            return 2;
        }

        return scheme.ValueKind == JsonValueKind.Object && Text(scheme, "type") == "float" && Int(scheme, "num_bits") == 8
            ? 1
            : throw Unsupported("this KV-cache quantization");
    }

    private static Classification Make(VllmQuantizationRow row, Version minimum, int kvBytes, VllmServeSwitches switches = VllmServeSwitches.None) =>
        new()
        {
            Row = row,
            MinComputeCapability = minimum,
            Switches = switches,
            KvBytes = kvBytes
        };

    private static string? Text(JsonElement owner, string name) =>
        Member(owner, name, "a string", JsonValueKind.String)?.GetString();

    private static int? Int(JsonElement owner, string name) =>
        Member(owner, name, "a number", JsonValueKind.Number) is { } value && value.TryGetInt32(out var number) ? number : null;

    private static bool? Bool(JsonElement owner, string name) =>
        Member(owner, name, "true or false", JsonValueKind.True, JsonValueKind.False)?.GetBoolean();

    // Only a missing or null member is absent: several rows accept (or default) an absent one, so a value of the wrong kind is refused, never read as absent.
    private static JsonElement? Member(JsonElement owner, string name, string expected, JsonValueKind kind, JsonValueKind otherKind = JsonValueKind.Undefined)
    {
        if (!owner.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return value.ValueKind == kind || value.ValueKind == otherKind ? value : throw Unsupported($"quantization metadata whose {name} is not {expected}");
    }

    private static VllmModelRefusedException Unsupported(string what) =>
        VllmModelConfigReader.Refused($"The engine does not support {what} yet.");

    private static VllmModelRefusedException Disagreeing() =>
        VllmModelConfigReader.Refused("config.json and hf_quant_config.json describe different quantizations.");

    /// <summary>One row of the table as it applies to a repo.</summary>
    public sealed class Classification
    {
        public required VllmQuantizationRow Row { get; init; }

        public required Version MinComputeCapability { get; init; }

        public required VllmServeSwitches Switches { get; init; }

        /// <summary>Bytes per KV-cache element: 2, or 1 with an 8-bit float <c>kv_cache_scheme</c>.</summary>
        public required int KvBytes { get; init; }
    }
}

/// <summary>The weight formats a custom model may use; the persisted name is the member name.</summary>
public enum VllmQuantizationRow
{
    Bf16 = 0,
    Fp16 = 1,
    Fp8PerTensor = 2,
    Fp8BlockWise = 3,
    ModelOptFp8 = 4,
    ModelOptNvfp4 = 5,
    Awq = 6,
    Gptq = 7,
    CompressedTensorsW4A16 = 8,
    CompressedTensorsW8A16 = 9,
    CompressedTensorsFp8 = 10,
    CompressedTensorsNvfp4 = 11
}
