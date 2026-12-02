namespace XE_Local_AI_Engine.Tests.Vllm;

using System.Text;
using System.Text.Json;
using XE_Local_AI_Engine.Client.Services.Vllm.Catalog;
using XE_Local_AI_Engine.Client.Services.Vllm.ModelConfig;
using XE_Local_AI_Engine.Tests.Testing;
using static VllmCustomModelTestData;

/// <summary>The config reader over synthetic repo files: hostile JSON, the snapshot refusals, the KV shape and every chat-template form.</summary>
[Category(TestCategories.Unit)]
public sealed class VllmModelConfigReaderTests
{
    [Test]
    public void AQwen3Config_ReadsItsShapeDtypeAndTemplate()
    {
        var facts = Read(Config());

        AssertEx.Equal("Qwen3ForCausalLM", facts.Architecture);
        AssertEx.Equal("qwen3", facts.ModelType);
        AssertEx.Equal("bfloat16", facts.Dtype);
        AssertEx.Null(facts.QuantizationConfig);
        AssertEx.Null(facts.HfQuantAlgo);
        AssertEx.Equal(4, facts.FullAttentionLayers);
        AssertEx.Equal(0, facts.SlidingAttentionLayers);
        AssertEx.Equal(0, facts.SlidingWindow);
        AssertEx.Equal(2, facts.NumKeyValueHeads);
        AssertEx.Equal(64, facts.HeadDim);
        AssertEx.Equal(32768, facts.NativeMaxContext);
        AssertEx.Equal(Template, facts.ChatTemplate);
    }

    [Test]
    public void WithoutHeadDimOrKvHeads_TheyDeriveFromHiddenSizeAndAttentionHeads()
    {
        var facts = Read(
            """{"architectures":["LlamaForCausalLM"],"model_type":"llama","num_hidden_layers":2,"num_attention_heads":8,"hidden_size":512,"n_positions":4096,"seq_length":2048,"torch_dtype":"float16"}""");

        AssertEx.Equal(8, facts.NumKeyValueHeads);
        AssertEx.Equal(64, facts.HeadDim);
        AssertEx.Equal(2048, facts.NativeMaxContext, "the smallest declared context wins");
        AssertEx.Equal("float16", facts.Dtype);
    }

    [Test]
    [Arguments("8192", 8192)]
    [Arguments("65536", 32768)]
    [Arguments("1e30", 32768)]
    [Arguments("1000000000000000019884624838656", 32768)]
    [Arguments("8192.5", 32768)]
    [Arguments("0", 32768)]
    [Arguments("null", 32768)]
    public void TheTokenizersModelMaxLength_CapsTheNativeContext_OnlyWhenItIsAnIntegerInRange(string modelMaxLength, int expected)
    {
        var tokenizer = $$"""{"chat_template":{{JsonSerializer.Serialize(Template)}},"model_max_length":{{modelMaxLength}}}""";

        var facts = VllmModelConfigReader.Read(Files(Config(), tokenizer), VllmSupportSnapshot.Current);

        AssertEx.Equal(expected, facts.NativeMaxContext);
    }

    [Test]
    [Arguments("\"8192\"")]
    [Arguments("true")]
    [Arguments("{}")]
    public void AModelMaxLengthThatIsNotANumber_IsRefusedRatherThanReadAsAbsent(string modelMaxLength)
    {
        var tokenizer = $$"""{"chat_template":{{JsonSerializer.Serialize(Template)}},"model_max_length":{{modelMaxLength}}}""";

        AssertRefused(() => VllmModelConfigReader.Read(Files(Config(), tokenizer), VllmSupportSnapshot.Current), "model_max_length that is not a number");
    }

    [Test]
    public void AHybridLayout_CountsFullAndSlidingLayers_AndNoneForLinearLayers()
    {
        var facts = Read(Config(extra: ""","layer_types":["full_attention","sliding_attention","linear_attention","full_attention"],"sliding_window":1024"""));

        AssertEx.Equal(2, facts.FullAttentionLayers);
        AssertEx.Equal(1, facts.SlidingAttentionLayers);
        AssertEx.Equal(1024, facts.SlidingWindow);
    }

    [Test]
    [Arguments(""","layer_types":["full_attention","full_attention"]""", "do not match")]
    [Arguments(""","layer_types":["full_attention","full_attention","full_attention","chunked_attention"]""", "layer type 'chunked_attention'")]
    [Arguments(""","layer_types":["full_attention","full_attention","full_attention","sliding_attention"]""", "no sliding_window")]
    [Arguments(""","kv_lora_rank":512""", "multi-head latent attention")]
    public void AnArchitectureTheEstimateCannotSize_IsRefused(string extra, string expected) =>
        AssertRefused(() => Read(Config(extra: extra)), expected);

    [Test]
    public void HostileNesting_IsRefused()
    {
        var nested = string.Concat(Enumerable.Repeat("[", 70)) + string.Concat(Enumerable.Repeat("]", 70));

        AssertRefused(() => Read(Config(extra: $",\"deep\":{nested}")), "deeper than 64");
    }

    [Test]
    public void AnOverlongString_IsRefused() =>
        AssertRefused(() => Read(Config(modelType: new string('q', 300))), "longer than 256");

    [Test]
    [Arguments("[]")]
    [Arguments("\"config\"")]
    [Arguments("{not json")]
    public void AConfigThatIsNotAJsonObject_IsRefused(string config) =>
        AssertRefused(() => Read(config), "config.json");

    [Test]
    public void AutoMapAtAnyDepthOfAnyConfig_IsRefused()
    {
        AssertRefused(() => Read(Config(extra: ""","text":{"layers":[{"auto_map":{"AutoModel":"modeling_x.Model"}}]}""")), "auto_map");

        var tokenizerConfig = JsonSerializer.Serialize(new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["chat_template"] = Template,
            ["auto_map"] = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["AutoTokenizer"] = "tokenization_x.Tokenizer"
            }
        });
        AssertRefused(() => VllmModelConfigReader.Read(Files(Config(), tokenizerConfig), VllmSupportSnapshot.Current), "auto_map");
    }

    [Test]
    public void TheSnapshotDecidesModelTypeAndArchitecture()
    {
        AssertRefused(() => Read(Config("Qwen2_5_VLForConditionalGeneration", "qwen2_5_vl")), "Multimodal models are not supported yet.");
        AssertRefused(() => Read(Config("SmolLM3ForCausalLM", "smollm3")), "as a text-generation model");
        AssertRefused(() => Read(Config("NotARealForCausalLM")), "as a text-generation model");
        AssertRefused(() => Read(Config(modelType: "not-a-model-type")), "model type 'not-a-model-type'");
        AssertRefused(() => Read(Config().Replace("[\"Qwen3ForCausalLM\"]", "[\"Qwen3ForCausalLM\",\"Qwen2ForCausalLM\"]", StringComparison.Ordinal)), "exactly one architecture");
    }

    [Test]
    [Arguments("\"num_hidden_layers\":4", "\"num_hidden_layers\":0")]
    [Arguments("\"num_hidden_layers\":4", "\"num_hidden_layers\":2000")]
    [Arguments("\"num_hidden_layers\":4", "\"num_hidden_layers\":3.5")]
    [Arguments("\"num_hidden_layers\":4", "\"num_hidden_layers\":\"4\"")]
    [Arguments("\"head_dim\":64", "\"head_dim\":5000")]
    [Arguments("\"num_key_value_heads\":2", "\"num_key_value_heads\":-2")]
    [Arguments("\"max_position_embeddings\":32768", "\"max_position_embeddings\":20000000")]
    [Arguments("\"max_position_embeddings\":32768", "\"other\":1")]
    [Arguments("\"num_attention_heads\":8", "\"other\":1")]
    public void AMissingOrOutOfRangeNumber_IsRefused(string original, string replacement) =>
        AssertRefused(() => Read(Config().Replace(original, replacement, StringComparison.Ordinal)), "config.json");

    [Test]
    public void EachChatTemplateRepresentation_IsRead()
    {
        var named = JsonSerializer.Serialize(new
        {
            chat_template = new[]
            {
                new
                {
                    name = "default",
                    template = "DEFAULT"
                },
                new
                {
                    name = "tool_use",
                    template = "TOOLS"
                }
            }
        });
        AssertEx.Equal("DEFAULT\nTOOLS", VllmModelConfigReader.Read(Files(Config(), named), VllmSupportSnapshot.Current).ChatTemplate);

        var jinja = Files(Config());
        jinja["chat_template.jinja"] = Encoding.UTF8.GetBytes("JINJA");
        AssertEx.Equal("JINJA", VllmModelConfigReader.Read(jinja, VllmSupportSnapshot.Current).ChatTemplate);

        var json = Files(Config(), TokenizerConfig("FROM-TOKENIZER-CONFIG"));
        json["chat_template.json"] = Encoding.UTF8.GetBytes("""{"chat_template":"FROM-JSON"}""");
        AssertEx.Equal("FROM-JSON", VllmModelConfigReader.Read(json, VllmSupportSnapshot.Current).ChatTemplate);
    }

    [Test]
    [Arguments("tokenizer_config.json", """{"chat_template":""}""", "empty chat_template")]
    [Arguments("tokenizer_config.json", """{"chat_template":[{"name":"tool_use","template":"T"}]}""", "no default")]
    [Arguments("tokenizer_config.json", """{"chat_template":[{"name":"default"}]}""", "without a name and a template")]
    [Arguments("tokenizer_config.json", """{"chat_template":42}""", "malformed chat_template")]
    [Arguments("tokenizer_config.json", """{"bos_token":"<s>"}""", "no chat template")]
    [Arguments("chat_template.json", """{"chat_template":5}""", "chat_template.json")]
    [Arguments("chat_template.jinja", "  \n", "chat_template.jinja is empty")]
    public void AnEmptyMalformedOrMissingTemplate_IsRefused(string fileName, string content, string expected)
    {
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["config.json"] = Encoding.UTF8.GetBytes(Config()),
            [fileName] = Encoding.UTF8.GetBytes(content)
        };

        AssertRefused(() => VllmModelConfigReader.Read(files, VllmSupportSnapshot.Current), expected);
    }

    [Test]
    public void AJinjaTemplateThatIsNotUtf8_IsRefused()
    {
        var files = Files(Config());
        files["chat_template.jinja"] = [0x7B, 0xFF, 0xFE, 0x7D];

        AssertRefused(() => VllmModelConfigReader.Read(files, VllmSupportSnapshot.Current), "not valid UTF-8");
    }

    [Test]
    public void TheTemplateIsKeptWhole_SoAMarkerBeyondTheStringLimitIsFound()
    {
        var template = new string('x', 5000) + "<tool_call>";

        var facts = Read(Config(), template);

        AssertEx.Equal(template, facts.ChatTemplate);
    }

    [Test]
    public void AnHfQuantConfig_IsReadForItsAlgorithm_AndRefusedWithoutOne()
    {
        var files = Files(Config());
        files["hf_quant_config.json"] = Encoding.UTF8.GetBytes("""{"quantization":{"quant_algo":"FP8"}}""");
        AssertEx.Equal("FP8", VllmModelConfigReader.Read(files, VllmSupportSnapshot.Current).HfQuantAlgo);

        files["hf_quant_config.json"] = Encoding.UTF8.GetBytes("""{"producer":{"name":"modelopt"}}""");
        AssertRefused(() => VllmModelConfigReader.Read(files, VllmSupportSnapshot.Current), "quant_algo");
    }

    [Test]
    public void AQuantizationConfig_IsKeptAsTheObject()
    {
        var facts = Read(Config(extra: ""","quantization_config":{"quant_method":"awq","bits":4}"""));

        AssertEx.Equal("awq", facts.QuantizationConfig?.GetProperty("quant_method").GetString());
        AssertRefused(() => Read(Config(extra: ""","quantization_config":"awq" """)), "not an object");
    }

    [Test]
    public void NoConfig_IsRefused() =>
        AssertRefused(() => VllmModelConfigReader.Read(new Dictionary<string, byte[]>(StringComparer.Ordinal), VllmSupportSnapshot.Current), "no config.json");

    [Test]
    public void ATokenizerIsAJsonOrSentencePieceOrBpeVocabulary()
    {
        AssertEx.True(VllmModelConfigReader.HasTokenizer(["config.json", "tokenizer.json"]));
        AssertEx.True(VllmModelConfigReader.HasTokenizer(["tokenizer.model"]));
        AssertEx.True(VllmModelConfigReader.HasTokenizer(["vocab.json", "merges.txt"]));
        AssertEx.False(VllmModelConfigReader.HasTokenizer(["vocab.json", "tokenizer_config.json"]));
        AssertEx.False(VllmModelConfigReader.HasTokenizer(["Tokenizer.json"]));
    }
}
