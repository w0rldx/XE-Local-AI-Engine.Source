namespace XE_Local_AI_Engine.Tests.Vllm;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using XE_Local_AI_Engine.Client.Services.Vllm;
using XE_Local_AI_Engine.Client.Services.Vllm.Catalog;
using XE_Local_AI_Engine.Client.Services.Vllm.CustomModels;
using XE_Local_AI_Engine.Client.Services.Vllm.ModelConfig;
using XE_Local_AI_Engine.Client.Services.Vllm.Store;
using XE_Local_AI_Engine.Tests.Testing;
using ManifestFile = Client.Services.Vllm.CustomModels.VllmCustomModelDefinition.ManifestFile;

/// <summary>Synthetic custom-model inputs the vLLM tests share: repo config files, a valid definition and the refusal assertion; every value is made up.</summary>
internal static class VllmCustomModelTestData
{
    public const string Template = "{% for message in messages %}{{ message.content }}{% endfor %}";

    /// <summary>The owner token a seeded custom record and its directories carry.</summary>
    public const string OwnerToken = "custom-owner";

    /// <summary>A Qwen3-shaped <c>config.json</c>; <paramref name="extra" /> is spliced in as further members.</summary>
    public static string Config(string architecture = "Qwen3ForCausalLM", string modelType = "qwen3", string? dtype = "bfloat16", string extra = "")
    {
        var dtypeMember = dtype is null ? string.Empty : $",\"dtype\":\"{dtype}\"";
        return
            $$"""{"architectures":["{{architecture}}"],"model_type":"{{modelType}}","num_hidden_layers":4,"num_attention_heads":8,"num_key_value_heads":2,"head_dim":64,"max_position_embeddings":32768{{dtypeMember}}{{extra}}}""";
    }

    public static string TokenizerConfig(string template) =>
        JsonSerializer.Serialize(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["chat_template"] = template
        });

    /// <summary>The root files an inspect hands the reader: <paramref name="config" /> and a tokenizer config carrying the template.</summary>
    public static Dictionary<string, byte[]> Files(string config, string? tokenizerConfig = null) =>
        new(StringComparer.Ordinal)
        {
            ["config.json"] = Encoding.UTF8.GetBytes(config),
            ["tokenizer_config.json"] = Encoding.UTF8.GetBytes(tokenizerConfig ?? TokenizerConfig(Template))
        };

    public static VllmModelConfigFacts Read(string config, string template = Template) =>
        VllmModelConfigReader.Read(Files(config, TokenizerConfig(template)), VllmSupportSnapshot.Current);

    public static void AssertRefused(Action action, string expected)
    {
        var refusal = AssertEx.Throws<VllmModelRefusedException>(action);
        AssertEx.Contains(refusal.Message, expected);
    }

    /// <summary>A valid definition of an AWQ Qwen3 repo with tools and the thinking switch.</summary>
    public static VllmCustomModelDefinition Definition(string repo = "Qwen/Qwen3-4B-AWQ")
    {
        ManifestFile[] manifest =
        [
            File("config.json", 1_200, "Config"),
            File("tokenizer.json", 7_000_000, "Tokenizer"),
            File("model.safetensors", 2_600_000_000, "Weights")
        ];
        return new VllmCustomModelDefinition
        {
            Id = VllmCustomModelDefinition.DeriveId(repo),
            Repo = repo,
            Revision = new string('a', 40),
            License = "apache-2.0",
            Manifest = manifest,
            ManifestDigest = VllmCustomModelDefinition.ComputeManifestDigest(manifest),
            Architecture = "Qwen3ForCausalLM",
            ModelType = "qwen3",
            Quantization = nameof(VllmQuantizationRow.Awq),
            MinComputeCapability = "8.0",
            NativeMaxContext = 40960,
            KvBytesPerToken = 147_456,
            MaxModelLen = 16384,
            MaxNumSeqs = 4,
            GpuMemoryGiB = 7.5,
            HostRamGiB = VllmFootprintEstimator.HostRamGiB,
            ToolParser = "hermes",
            ReasoningParser = "qwen3",
            Capabilities = ["Tools", "Reasoning", "ThinkingSwitch", "ThinkingBudgetCandidate"],
            Switches = []
        };
    }

    /// <summary>A manifest file whose hash is the SHA-256 of its name.</summary>
    public static ManifestFile File(string name, long size, string role) =>
        new()
        {
            Name = name,
            SizeBytes = size,
            Sha256 = Sha256(name),
            Role = role
        };

    public static string Sha256(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    /// <summary>A custom record as the store writes it: the definition as its <c>custom</c> member, bound to <paramref name="ownerToken" />.</summary>
    public static JsonObject Record(VllmCustomModelDefinition definition, string state, string? ownerToken = OwnerToken)
    {
        var record = new JsonObject
        {
            ["id"] = definition.Id,
            ["repo"] = definition.Repo,
            ["revision"] = definition.Revision,
            ["state"] = state,
            ["files"] = new JsonArray(),
            ["custom"] = JsonSerializer.SerializeToNode(definition, JsonSerializerOptions.Web)
        };
        if (ownerToken is not null)
        {
            record["ownerToken"] = ownerToken;
        }

        return record;
    }

    /// <summary>A records document of <paramref name="records" /> at <paramref name="schemaVersion" />.</summary>
    public static string Document(int schemaVersion, params JsonNode[] records) =>
        new JsonObject
        {
            ["schemaVersion"] = schemaVersion,
            ["models"] = new JsonArray([.. records.Select(static record => record.DeepClone())])
        }.ToJsonString();

    /// <summary>The published directory of <paramref name="definition" /> under <paramref name="modelsDirectory" />.</summary>
    public static string ModelDirectory(string modelsDirectory, VllmCustomModelDefinition definition) =>
        Path.Combine(modelsDirectory, VllmModelStore.ModelsSubdirectory, definition.Repo.Replace("/", "--", StringComparison.Ordinal), definition.Revision);

    /// <summary>Creates <paramref name="directory" /> with a config file and, unless <see langword="null" />, the owner marker <paramref name="marker" />.</summary>
    public static string SeedTree(string directory, string? marker = OwnerToken)
    {
        _ = Directory.CreateDirectory(directory);
        System.IO.File.WriteAllText(Path.Combine(directory, "config.json"), """{"model_type":"qwen3"}""");
        if (marker is not null)
        {
            System.IO.File.WriteAllText(Path.Combine(directory, VllmModelLayout.OwnerMarkerFileName), marker);
        }

        return directory;
    }
}
