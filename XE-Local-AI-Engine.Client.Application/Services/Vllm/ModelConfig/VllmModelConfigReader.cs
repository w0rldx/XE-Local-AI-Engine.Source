namespace XE_Local_AI_Engine.Client.Services.Vllm.ModelConfig;

using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using XE_Local_AI_Engine.Client.Services.Vllm.Catalog;

/// <summary>
///     Reads a custom repo's config files into <see cref="VllmModelConfigFacts" />, refusing remote code, architectures the
///     runtime does not serve as text generation, MLA and a missing chat template.
/// </summary>
/// <remarks>
///     Pure: the caller hands in the bytes of the root files it read (keyed by file name). Every document is depth-limited,
///     every number range-checked and every non-template string the reader keeps length-limited, since all of it is
///     untrusted repo content. Refusal messages are user-safe and echo a repo value only when it is a short plain token.
/// </remarks>
public static partial class VllmModelConfigReader
{
    public const int MaxDepth = 64;

    /// <summary>The longest non-template string the reader keeps; the template is bounded by the caller's file cap instead.</summary>
    public const int MaxStringLength = 256;

    public const int MaxContext = 10_485_760;

    private const int MaxLayers = 1024;
    private const int MaxHeads = 1024;
    private const int MaxHeadDim = 4096;

    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        MaxDepth = MaxDepth
    };

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly string[] ContextKeys = ["max_position_embeddings", "n_positions", "max_seq_len", "seq_length"];

    /// <summary>The facts of <paramref name="files" /> (<c>config.json</c> required; tokenizer, quantization and template files optional).</summary>
    /// <exception cref="VllmModelRefusedException">The repo is refused; the message says why.</exception>
    public static VllmModelConfigFacts Read(IReadOnlyDictionary<string, byte[]> files, VllmSupportSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(snapshot);
        using var config = ParseOrNull(files, "config.json") ?? throw Refused("The repo has no config.json.");
        using var tokenizerConfig = ParseOrNull(files, "tokenizer_config.json");
        using var hfQuantConfig = ParseOrNull(files, "hf_quant_config.json");
        using var templateJson = ParseOrNull(files, "chat_template.json");
        if (new[]
            {
                config,
                tokenizerConfig,
                hfQuantConfig,
                templateJson
            }.Any(static document => document is not null && ContainsAutoMap(document.RootElement)))
        {
            throw Refused("The repo's configs declare auto_map: it names remote code, which the engine never runs.");
        }

        var root = config.RootElement;
        var architecture = Architecture(root);
        var modelType = String(root, "model_type") ?? throw Refused("config.json names no model_type.");
        CheckSupport(snapshot, architecture, modelType);
        if (root.TryGetProperty("kv_lora_rank", out var kvLoraRank) && kvLoraRank.ValueKind != JsonValueKind.Null)
        {
            throw Refused("The engine cannot estimate this architecture yet (multi-head latent attention).");
        }

        var layers = Int(root, "num_hidden_layers", MaxLayers) ?? throw Refused("config.json has no num_hidden_layers.");
        var heads = Int(root, "num_attention_heads", MaxHeads) ?? throw Refused("config.json has no num_attention_heads.");
        var layerCounts = CountLayers(root, layers);
        return new VllmModelConfigFacts
        {
            Architecture = architecture,
            ModelType = modelType,
            Dtype = String(root, "dtype") ?? String(root, "torch_dtype"),
            QuantizationConfig = QuantizationConfig(root),
            HfQuantAlgo = hfQuantConfig is null ? null : HfQuantAlgo(hfQuantConfig.RootElement),
            FullAttentionLayers = layerCounts.Full,
            SlidingAttentionLayers = layerCounts.Sliding,
            SlidingWindow = layerCounts.Sliding > 0
                ? Int(root, "sliding_window", MaxContext) ?? throw Refused("config.json has sliding layers but no sliding_window.")
                : 0,
            NumKeyValueHeads = Int(root, "num_key_value_heads", MaxHeads) ?? heads,
            HeadDim = Int(root, "head_dim", MaxHeadDim) ?? DerivedHeadDim(root, heads),
            NativeMaxContext = Math.Min(ContextKeys.Select(key => Int(root, key, MaxContext)).Min() ?? throw Refused("config.json declares no maximum context length."),
                ModelMaxLength(tokenizerConfig) ?? MaxContext),
            ChatTemplate = ChatTemplate(files, tokenizerConfig, templateJson)
        };
    }

    /// <summary>Whether the manifest holds a tokenizer vLLM can load: <c>tokenizer.json</c>, <c>tokenizer.model</c>, or <c>vocab.json</c> with <c>merges.txt</c>.</summary>
    public static bool HasTokenizer(IReadOnlyCollection<string> fileNames)
    {
        ArgumentNullException.ThrowIfNull(fileNames);
        return fileNames.Contains("tokenizer.json", StringComparer.Ordinal)
               || fileNames.Contains("tokenizer.model", StringComparer.Ordinal)
               || (fileNames.Contains("vocab.json", StringComparer.Ordinal) && fileNames.Contains("merges.txt", StringComparer.Ordinal));
    }

    /// <summary><paramref name="value" /> quoted when it is a short plain token, else <c>(not shown)</c>, so a refusal never echoes arbitrary repo text.</summary>
    internal static string Quote(string? value) =>
        value is not null && PlainToken().IsMatch(value) ? $"'{value}'" : "(not shown)";

    internal static VllmModelRefusedException Refused(string message) =>
        new(message);

    private static JsonDocument? ParseOrNull(IReadOnlyDictionary<string, byte[]> files, string name)
    {
        if (!files.TryGetValue(name, out var bytes))
        {
            return null;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(bytes, DocumentOptions);
        }
        catch (JsonException exception)
        {
            throw new VllmModelRefusedException($"{name} is not valid JSON or nests deeper than {MaxDepth} levels.", exception);
        }

        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            document.Dispose();
            throw Refused($"{name} is not a JSON object.");
        }

        return document;
    }

    /// <summary>Whether <c>auto_map</c> is a property name anywhere under <paramref name="element" />; the parse's depth cap bounds the walk.</summary>
    internal static bool ContainsAutoMap(JsonElement element) =>
        element.ValueKind switch
        {
            JsonValueKind.Object => element.EnumerateObject().Any(static property => string.Equals(property.Name, "auto_map", StringComparison.Ordinal) || ContainsAutoMap(property.Value)),
            JsonValueKind.Array => element.EnumerateArray().Any(ContainsAutoMap),
            _ => false
        };

    private static string Architecture(JsonElement root)
    {
        if (!root.TryGetProperty("architectures", out var architectures) || architectures.ValueKind != JsonValueKind.Array || architectures.GetArrayLength() != 1)
        {
            throw Refused("config.json must name exactly one architecture.");
        }

        return BoundedString(architectures[0], "architectures");
    }

    private static void CheckSupport(VllmSupportSnapshot snapshot, string architecture, string modelType)
    {
        if (!snapshot.IsKnownModelType(modelType))
        {
            throw Refused($"vLLM {snapshot.VllmVersion} does not know the model type {Quote(modelType)}.");
        }

        switch (snapshot.ArchitectureKind(architecture))
        {
            case VllmArchitectureKind.TextGeneration:
                return;
            case VllmArchitectureKind.Multimodal:
                throw Refused("Multimodal models are not supported yet.");
            default:
                throw Refused($"vLLM {snapshot.VllmVersion} does not serve the architecture {Quote(architecture)} as a text-generation model.");
        }
    }

    private static LayerCounts CountLayers(JsonElement root, int layers)
    {
        if (!root.TryGetProperty("layer_types", out var layerTypes) || layerTypes.ValueKind == JsonValueKind.Null)
        {
            return new LayerCounts(layers, 0);
        }

        if (layerTypes.ValueKind != JsonValueKind.Array || layerTypes.GetArrayLength() != layers)
        {
            throw Refused("config.json has layer_types that do not match num_hidden_layers.");
        }

        int full = 0, sliding = 0;
        foreach (var layerType in layerTypes.EnumerateArray())
        {
            switch (BoundedString(layerType, "layer_types"))
            {
                case "full_attention":
                    full++;
                    break;
                case "sliding_attention":
                    sliding++;
                    break;

                // A fixed-size state per sequence: counted as no KV cache, a caveat of the estimate.
                case "linear_attention" or "mamba" or "recurrent":
                    break;
                case var other:
                    throw Refused($"The engine cannot estimate this architecture yet (layer type {Quote(other)}).");
            }
        }

        return new LayerCounts(full, sliding);
    }

    private static int DerivedHeadDim(JsonElement root, int heads)
    {
        var hiddenSize = Int(root, "hidden_size", MaxHeads * MaxHeadDim) ?? throw Refused("config.json has neither head_dim nor hidden_size.");
        return hiddenSize % heads == 0 && hiddenSize / heads <= MaxHeadDim
            ? hiddenSize / heads
            : throw Refused("config.json has a hidden_size that does not divide into its attention heads.");
    }

    private static JsonElement? QuantizationConfig(JsonElement root)
    {
        if (!root.TryGetProperty("quantization_config", out var quantization) || quantization.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return quantization.ValueKind == JsonValueKind.Object
            ? quantization.Clone()
            : throw Refused("config.json has a quantization_config that is not an object.");
    }

    private static string HfQuantAlgo(JsonElement root) =>
        (root.TryGetProperty("quantization", out var quantization) && quantization.ValueKind == JsonValueKind.Object ? String(quantization, "quant_algo") : null)
        ?? throw Refused("hf_quant_config.json names no quant_algo.");

    private static string ChatTemplate(IReadOnlyDictionary<string, byte[]> files, JsonDocument? tokenizerConfig, JsonDocument? templateJson)
    {
        // Every template the repo ships must be well formed; the first present of jinja, json, tokenizer config is the text.
        string? jinja = null;
        if (files.TryGetValue("chat_template.jinja", out var bytes))
        {
            try
            {
                jinja = StrictUtf8.GetString(bytes);
            }
            catch (DecoderFallbackException exception)
            {
                throw new VllmModelRefusedException("chat_template.jinja is not valid UTF-8.", exception);
            }

            if (string.IsNullOrWhiteSpace(jinja))
            {
                throw Refused("chat_template.jinja is empty.");
            }
        }

        var fromJson = templateJson is null
            ? null
            : TemplateText(templateJson.RootElement, "chat_template") ?? throw Refused("chat_template.json has no chat_template text.");
        var fromTokenizerConfig = tokenizerConfig is null ? null : TokenizerConfigTemplate(tokenizerConfig.RootElement);
        return jinja ?? fromJson ?? fromTokenizerConfig ?? throw Refused("The repo has no chat template, which the engine needs to talk to the model.");
    }

    private static string? TokenizerConfigTemplate(JsonElement root)
    {
        if (!root.TryGetProperty("chat_template", out var template) || template.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (template.ValueKind == JsonValueKind.String)
        {
            return TemplateText(root, "chat_template") ?? throw Refused("tokenizer_config.json has an empty chat_template.");
        }

        if (template.ValueKind != JsonValueKind.Array)
        {
            throw Refused("tokenizer_config.json has a malformed chat_template.");
        }

        var texts = new List<string>();
        var hasDefault = false;
        foreach (var named in template.EnumerateArray())
        {
            var text = named.ValueKind == JsonValueKind.Object ? TemplateText(named, "template") : null;
            var name = named.ValueKind == JsonValueKind.Object && named.TryGetProperty("name", out var nameElement) && nameElement.ValueKind == JsonValueKind.String
                ? nameElement.GetString()
                : null;
            if (text is null || name is null)
            {
                throw Refused("tokenizer_config.json has a chat_template entry without a name and a template.");
            }

            hasDefault |= string.Equals(name, "default", StringComparison.Ordinal);
            texts.Add(text);
        }

        return hasDefault ? string.Join('\n', texts) : throw Refused("tokenizer_config.json has named chat templates but no default one.");
    }

    private static string? TemplateText(JsonElement owner, string name) =>
        owner.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { } text && !string.IsNullOrWhiteSpace(text)
            ? text
            : null;

    private static string? String(JsonElement owner, string name) =>
        owner.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? BoundedString(value, name) : null;

    private static string BoundedString(JsonElement value, string name)
    {
        if (value.ValueKind != JsonValueKind.String)
        {
            throw Refused($"The config value {name} is not a string.");
        }

        var text = value.GetString()!;
        return text.Length <= MaxStringLength ? text : throw Refused($"The config value {name} is longer than {MaxStringLength} characters.");
    }

    // vLLM refuses a context above the tokenizer's model_max_length; the "unset" sentinel (1e30) and any number that is not an integer in range count as
    // absent, but a value that is not a number at all is malformed and refused rather than read as absent (which would leave the context uncapped).
    private static int? ModelMaxLength(JsonDocument? tokenizerConfig)
    {
        if (tokenizerConfig is null || !tokenizerConfig.RootElement.TryGetProperty("model_max_length", out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Number)
        {
            throw Refused("tokenizer_config.json has a model_max_length that is not a number.");
        }

        return value.TryGetInt32(out var length) && length is >= 1 and <= MaxContext ? length : null;
    }

    private static int? Int(JsonElement owner, string name, int max)
    {
        if (!owner.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) && number >= 1 && number <= max
            ? number
            : throw Refused($"config.json has a {name} that is not an integer between 1 and {max}.");
    }

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex PlainToken();

    [StructLayout(LayoutKind.Auto)]
    private readonly record struct LayerCounts(int Full, int Sliding);
}
