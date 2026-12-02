namespace XE_Local_AI_Engine.Tests.Vllm;

using System.Text;
using XE_Local_AI_Engine.Client.Services.Vllm.Catalog;
using XE_Local_AI_Engine.Client.Services.Vllm.ModelConfig;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>The quantization decision table over synthetic configs: every listed row, the refused combinations, and the GPU floor per row.</summary>
[Category(TestCategories.Unit)]
public sealed class VllmQuantizationSupportTests
{
    private const string W4A16 = """{"weights":{"type":"int","num_bits":4,"strategy":"group","group_size":128},"input_activations":null,"targets":["Linear"]}""";
    private const string W8A16 = """{"weights":{"type":"int","num_bits":8,"strategy":"channel"},"targets":["Linear"]}""";
    private const string Fp8Group = """{"weights":{"type":"float","num_bits":8,"strategy":"tensor"},"input_activations":{"type":"float","num_bits":8,"dynamic":true},"targets":["Linear"]}""";
    private const string Nvfp4Group = """{"weights":{"type":"float","num_bits":4,"group_size":16},"input_activations":{"type":"float","num_bits":4},"targets":["Linear"]}""";

    [Test]
    [Arguments(null, "bfloat16", null, VllmQuantizationRow.Bf16, "8.0", 2)]
    [Arguments(null, "float16", null, VllmQuantizationRow.Fp16, "8.0", 2)]
    [Arguments("""{"quant_method":"fp8","activation_scheme":"dynamic"}""", null, null, VllmQuantizationRow.Fp8PerTensor, "8.9", 2)]
    [Arguments("""{"quant_method":"fp8","activation_scheme":"static","weight_block_size":null}""", null, null, VllmQuantizationRow.Fp8PerTensor, "8.9", 2)]
    [Arguments("""{"quant_method":"fp8","activation_scheme":"dynamic","weight_block_size":[128,128]}""", null, null, VllmQuantizationRow.Fp8BlockWise, "8.9", 2)]
    [Arguments(null, null, "FP8", VllmQuantizationRow.ModelOptFp8, "8.9", 2)]
    [Arguments("""{"quant_method":"modelopt","quant_algo":"NVFP4","kv_cache_scheme":{"type":"float","num_bits":8}}""", null, "NVFP4", VllmQuantizationRow.ModelOptNvfp4, "10.0", 1)]
    [Arguments("""{"quant_method":"modelopt_fp4"}""", null, null, VllmQuantizationRow.ModelOptNvfp4, "10.0", 2)]
    [Arguments("""{"quant_method":"awq","bits":4,"version":"gemm","group_size":128}""", "float16", null, VllmQuantizationRow.Awq, "8.0", 2)]
    [Arguments("""{"quant_method":"awq","bits":4}""", null, null, VllmQuantizationRow.Awq, "8.0", 2)]
    [Arguments("""{"quant_method":"awq","bits":4,"version":null}""", null, null, VllmQuantizationRow.Awq, "8.0", 2)]
    [Arguments("""{"quant_method":"awq","bits":4,"version":"GEMM"}""", null, null, VllmQuantizationRow.Awq, "8.0", 2)]
    [Arguments("""{"quant_method":"gptq","bits":4,"sym":true}""", null, null, VllmQuantizationRow.Gptq, "8.0", 2)]
    [Arguments("""{"quant_method":"gptq","bits":8,"sym":true}""", null, null, VllmQuantizationRow.Gptq, "8.0", 2)]
    [Arguments("""{"quant_method":"compressed-tensors","format":"pack-quantized","config_groups":{"group_0":""" + W4A16 + "}}", null, null,
        VllmQuantizationRow.CompressedTensorsW4A16, "8.0", 2)]
    [Arguments("""{"quant_method":"compressed-tensors","format":"pack-quantized","config_groups":{"group_0":{"format":"pack-quantized","weights":{"type":"int","num_bits":4,"strategy":"group"}}}}""",
        null, null, VllmQuantizationRow.CompressedTensorsW4A16, "8.0", 2)]
    [Arguments("""{"quant_method":"compressed-tensors","format":"pack-quantized","config_groups":{"group_0":""" + W8A16 + "}}", null, null,
        VllmQuantizationRow.CompressedTensorsW8A16, "8.0", 2)]
    [Arguments("""{"quant_method":"compressed-tensors","format":"float-quantized","config_groups":{"group_0":""" + Fp8Group + "}}", null, null,
        VllmQuantizationRow.CompressedTensorsFp8, "8.9", 2)]
    [Arguments(
        """{"quant_method":"compressed-tensors","config_groups":{"group_0":{"format":"naive-quantized","weights":{"type":"float","num_bits":8},"input_activations":{"type":"float","num_bits":8}}},"kv_cache_scheme":{"type":"float","num_bits":8}}""",
        null, null, VllmQuantizationRow.CompressedTensorsFp8, "8.9", 1)]
    [Arguments("""{"quant_method":"compressed-tensors","format":"nvfp4-pack-quantized","config_groups":{"group_0":""" + Nvfp4Group + "}}", null, null,
        VllmQuantizationRow.CompressedTensorsNvfp4, "10.0", 2)]
    public void EachListedRow_Classifies(string? quantization, string? dtype, string? hfAlgo, VllmQuantizationRow row, string minimum, int kvBytes)
    {
        var classification = Classify(quantization, dtype, hfAlgo);

        AssertEx.Equal(row, classification.Row);
        AssertEx.Equal(Version.Parse(minimum), classification.MinComputeCapability);
        AssertEx.Equal(kvBytes, classification.KvBytes);
        var nvfp4 = row is VllmQuantizationRow.ModelOptNvfp4 or VllmQuantizationRow.CompressedTensorsNvfp4;
        AssertEx.Equal(nvfp4 ? VllmServeSwitches.DisableFlashInferAutotune : VllmServeSwitches.None, classification.Switches);
    }

    [Test]
    [Arguments("""{"quant_method":"fp8","activation_scheme":"static","weight_block_size":[128,128]}""", null, null, "block-wise FP8")]
    [Arguments("""{"quant_method":"fp8","activation_scheme":"dynamic","weight_block_size":[64,64]}""", null, null, "block-wise FP8")]
    [Arguments("""{"quant_method":"fp8","activation_scheme":"weird"}""", null, null, "FP8 activation scheme")]
    [Arguments("""{"quant_method":"compressed-tensors","format":"pack-quantized","config_groups":{"group_0":""" + W4A16 + ",\"group_1\":" + W8A16 + "}}", null, null, "mixed")]
    [Arguments("""{"quant_method":"compressed-tensors","format":"pack-quantized","sparsity_config":{"format":"sparse-24-bitmask"},"config_groups":{"group_0":""" + W4A16 + "}}", null, null,
        "sparse")]
    [Arguments("""{"quant_method":"compressed-tensors","format":"pack-quantized","config_groups":{}}""", null, null, "config_groups")]
    [Arguments("""{"quant_method":"compressed-tensors","config_groups":{"group_0":null}}""", null, null, "entries that are not objects")]
    [Arguments("""{"quant_method":"compressed-tensors","config_groups":{"group_0":"int4"}}""", null, null, "entries that are not objects")]
    [Arguments("""{"quant_method":"compressed-tensors","format":"pack-quantized","config_groups":{"group_0":""" + W4A16 + ",\"group_1\":7}}", null, null,
        "entries that are not objects")]
    [Arguments("""{"quant_method":"compressed-tensors","format":"pack-quantized","config_groups":{"group_0":{"weights":{"type":"int","num_bits":4,"strategy":"tensor"}}}}""", null, null,
        "compressed-tensors scheme")]
    [Arguments(
        """{"quant_method":"compressed-tensors","format":"int-quantized","config_groups":{"group_0":{"weights":{"type":"int","num_bits":8,"strategy":"channel"},"input_activations":{"type":"int","num_bits":8}}}}""",
        null, null, "compressed-tensors scheme 'int-quantized'")]
    [Arguments(
        """{"quant_method":"compressed-tensors","format":"pack-quantized","config_groups":{"group_0":{"weights":{"type":"int","num_bits":4,"strategy":"group"},"input_activations":{"type":"int","num_bits":8}}}}""",
        null, null, "compressed-tensors scheme")]
    [Arguments("""{"quant_method":"compressed-tensors","format":"pack-quantized","config_groups":{"group_0":{"weights":{"type":"int","num_bits":4,"strategy":"group"},"input_activations":[]}}}""",
        null, null, "input_activations that are not objects")]
    [Arguments("""{"quant_method":"compressed-tensors","format":"pack-quantized","config_groups":{"group_0":{"weights":{"type":"int","num_bits":4,"strategy":"group"},"input_activations":"int8"}}}""",
        null, null, "input_activations that are not objects")]
    [Arguments("""{"quant_method":"compressed-tensors","format":"pack-quantized","kv_cache_scheme":{"type":"int","num_bits":8},"config_groups":{"group_0":""" + W4A16 + "}}", null, null,
        "KV-cache quantization")]
    [Arguments(null, "float32", null, "unquantized 'float32' weights")]
    [Arguments(null, null, null, "declares no dtype")]
    [Arguments("""{"quant_method":"fp8","activation_scheme":"dynamic"}""", null, "FP8", "describe different quantizations")]
    [Arguments("""{"quant_method":"modelopt","quant_algo":"NVFP4"}""", null, "FP8", "describe different quantizations")]
    [Arguments(null, null, "W4A8_AWQ", "ModelOpt algorithm 'W4A8_AWQ'")]
    [Arguments("""{"quant_method":"bitsandbytes","load_in_4bit":true}""", "bfloat16", null, "quantization method 'bitsandbytes'")]
    [Arguments("""{"quant_method":"mxfp4"}""", null, null, "quantization method 'mxfp4'")]
    [Arguments("""{"quant_method":"gguf"}""", null, null, "quantization method 'gguf'")]
    [Arguments("""{"bits":4}""", null, null, "quantization method (not shown)")]
    [Arguments("""{"quant_method":"awq","bits":8}""", null, null, "AWQ variant")]
    [Arguments("""{"quant_method":"awq","bits":4,"version":"gemv"}""", null, null, "AWQ variant")]
    [Arguments("""{"quant_method":"gptq","bits":4,"sym":false}""", null, null, "GPTQ variant")]
    [Arguments("""{"quant_method":"gptq","bits":3,"sym":true}""", null, null, "GPTQ variant")]
    // A present member of the wrong kind is malformed, never absent: these rows accept or default an absent one.
    [Arguments("""{"quant_method":"awq","bits":4,"version":4}""", null, null, "version is not a string")]
    [Arguments("""{"quant_method":"awq","bits":4,"version":{"name":"gemm"}}""", null, null, "version is not a string")]
    [Arguments("""{"quant_method":"modelopt_fp4","quant_algo":4}""", null, null, "quant_algo is not a string")]
    [Arguments("""{"quant_method":"compressed-tensors","format":7,"config_groups":{"group_0":{"format":"pack-quantized","weights":{"type":"int","num_bits":4,"strategy":"group"}}}}""",
        null, null, "format is not a string")]
    [Arguments("""{"quant_method":"compressed-tensors","format":"pack-quantized","config_groups":{"group_0":{"format":7,"weights":{"type":"int","num_bits":4,"strategy":"group"}}}}""",
        null, null, "format is not a string")]
    [Arguments("""{"quant_method":"compressed-tensors","format":"pack-quantized","config_groups":{"group_0":{"format":"float-quantized","weights":{"type":"int","num_bits":4,"strategy":"group"}}}}""",
        null, null, "format differs from the root format")]
    [Arguments("""{"quant_method":"gptq","bits":"4","sym":true}""", null, null, "bits is not a number")]
    [Arguments("""{"quant_method":"gptq","bits":4,"sym":"true"}""", null, null, "sym is not true or false")]
    public void EachUnlistedCombination_IsRefused(string? quantization, string? dtype, string? hfAlgo, string expected) =>
        VllmCustomModelTestData.AssertRefused(() => Classify(quantization, dtype, hfAlgo), expected);

    [Test]
    [Arguments("8.0", true, false, false)]
    [Arguments("8.6", true, false, false)]
    [Arguments("8.9", true, true, false)]
    [Arguments("9.0", true, true, false)]
    [Arguments("10.0", true, true, true)]
    [Arguments("12.0", true, true, true)]
    public void TheFloorPerRow_AdmitsOnlyTheGpuGenerationsThatRunIt(string gpu, bool bf16, bool fp8, bool nvfp4)
    {
        var capability = Version.Parse(gpu);

        AssertEx.Equal(bf16, Classify(null, "bfloat16", null).MinComputeCapability <= capability);
        AssertEx.Equal(bf16, Classify("""{"quant_method":"awq","bits":4}""", null, null).MinComputeCapability <= capability);
        AssertEx.Equal(fp8, Classify("""{"quant_method":"fp8","activation_scheme":"dynamic"}""", null, null).MinComputeCapability <= capability);
        AssertEx.Equal(nvfp4, Classify(null, null, "NVFP4").MinComputeCapability <= capability);
    }

    private static VllmQuantizationSupport.Classification Classify(string? quantization, string? dtype, string? hfAlgo)
    {
        var files = VllmCustomModelTestData.Files(VllmCustomModelTestData.Config(dtype: dtype, extra: quantization is null ? string.Empty : ",\"quantization_config\":" + quantization));
        if (hfAlgo is not null)
        {
            files["hf_quant_config.json"] = Encoding.UTF8.GetBytes($$$"""{"producer":{"name":"modelopt"},"quantization":{"quant_algo":"{{{hfAlgo}}}"}}""");
        }

        return VllmQuantizationSupport.Classify(VllmModelConfigReader.Read(files, VllmSupportSnapshot.Current));
    }
}
