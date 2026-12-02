namespace XE_Local_AI_Engine.Client.Services.Training.Runs;

using System.Text.Json;
using System.Text.Json.Serialization;
using XE_Local_AI_Engine.Client.Services.Training.Datasets;

/// <summary>
///     The resolved hyper-parameters a run trains under, persisted (encrypted) in <c>training_runs.options_json</c>.
/// </summary>
/// <remarks>
///     Frozen at creation: the wizard's computed defaults and any operator override are both resolved before the run
///     is enqueued, so the trainer reads one settled document rather than re-deriving anything from live hardware.
/// </remarks>
public sealed record TrainingRunOptionsV1
{
    public int SchemaVersion { get; init; } = 1;

    public int MaxSeqLength { get; init; } = 2048;

    public int LoraR { get; init; } = 16;

    public int LoraAlpha { get; init; } = 16;

    public double LoraDropout { get; init; }

    public int PerDeviceTrainBatchSize { get; init; } = 2;

    public int GradientAccumulationSteps { get; init; } = 4;

    public double LearningRate { get; init; } = 2e-4;

    public double WarmupRatio { get; init; } = 0.03;

    public int Epochs { get; init; } = 1;

    public int Seed { get; init; } = 3407;

    /// <summary>bitsandbytes 8-bit Adam. Halves optimizer-state VRAM against fp32 adamw and is the QLoRA default.</summary>
    public string Optimizer { get; init; } = "adamw_8bit";
}

/// <summary>
///     What the run trained on, recorded at creation. The membership lists and the frozen copy's digest are what make
///     "the dataset was edited after the run started" answerable rather than a guess.
/// </summary>
public sealed record TrainingRunFreezeV1
{
    /// <summary>3 added <see cref="Tools" />. A run frozen earlier cannot train: its tool schemas were never recorded.</summary>
    public const int CurrentSchemaVersion = 3;

    /// <summary>The first schema version that records <see cref="Tools" />.</summary>
    public const int ToolsSchemaVersion = 3;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    /// <summary>Names the frozen copy on disk. See <c>TrainingRunWorkspace.FrozenDatasetPath</c> for why it is not the run id.</summary>
    public Guid FreezeId { get; init; }

    public string DatasetContentFingerprint { get; init; } = string.Empty;

    public int DatasetRevision { get; init; }

    /// <summary>SHA-256 of the canonical JSONL PLAINTEXT, so the digest is stable across re-encryption.</summary>
    public string FrozenCopySha256 { get; init; } = string.Empty;

    public double HoldoutFraction { get; init; }

    public IReadOnlyList<Guid> TrainSampleIds { get; init; } = [];

    public IReadOnlyList<Guid> HoldoutSampleIds { get; init; } = [];

    /// <summary>
    ///     The holdout members' canonical sequence numbers. The frozen JSONL carries sequences, not sample ids, so this
    ///     is the form the trainer can act on — without it the split would be recorded but never applied.
    /// </summary>
    public IReadOnlyList<int> HoldoutSequences { get; init; } = [];

    /// <summary>
    ///     The pinned definition's tool snapshot, in its order, so the trainer renders the same schemas the samples were
    ///     generated against. Empty on a v3 freeze is a no-tool dataset; empty below v3 means "never recorded".
    /// </summary>
    public IReadOnlyList<DatasetToolSnapshotV1> Tools { get; init; } = [];

    /// <summary>How the grouped split covered each sample kind. Empty on a freeze made before grouping was recorded.</summary>
    public IReadOnlyList<TrainingSplitKindCoverageV1> SplitCoverage { get; init; } = [];

    /// <summary>Kinds the split could not evaluate, with the reason. Empty on a freeze made before grouping was recorded.</summary>
    public IReadOnlyList<string> SplitWarnings { get; init; } = [];
}

/// <summary>
///     One sample kind's share of the split. <see cref="Groups" /> counts the distinct prompts holding a sample of this
///     kind, whichever kind's stratum the prompt was split in.
/// </summary>
public sealed record TrainingSplitKindCoverageV1
{
    public string Kind { get; init; } = string.Empty;

    public int Samples { get; init; }

    public int Groups { get; init; }

    public int Train { get; init; }

    public int Holdout { get; init; }
}

/// <summary>
///     The operator's recorded acknowledgement of the base checkpoint's licensing. A <see cref="License" /> of
///     <see langword="null" /> with <see cref="MetadataPresent" /> false is itself a recorded fact — "the repository
///     declares no license" still requires an explicit confirmation, it just confirms a different thing.
/// </summary>
public sealed record TrainingLicenseConfirmationV1
{
    public int SchemaVersion { get; init; } = 1;

    public string RepoId { get; init; } = string.Empty;

    public string? License { get; init; }

    public bool IsGated { get; init; }

    public bool MetadataPresent { get; init; }

    public long ConfirmedAtUtc { get; init; }

    /// <summary>SHA-256 of the exact text the operator was shown, so a later reword cannot be mistaken for the same consent.</summary>
    public string ConfirmationTextSha256 { get; init; } = string.Empty;
}

/// <summary>Latest progress snapshot, replaced (not appended) on every tick.</summary>
public sealed record TrainingRunProgressV1
{
    public int SchemaVersion { get; init; } = 1;

    /// <summary>The trainer's own phase: <c>loading</c>, <c>tokenizing</c>, <c>training</c> or <c>saving</c>.</summary>
    public string Phase { get; init; } = string.Empty;

    public int Step { get; init; }

    public int TotalSteps { get; init; }

    public double? Epoch { get; init; }

    public double? Loss { get; init; }

    public double? LearningRate { get; init; }

    public long? VramBytes { get; init; }

    public long UpdatedAtUtc { get; init; }
}

/// <summary>The persisted form of the spawn receipt. Every field is a reaper gate — see the startup reaper.</summary>
public sealed record TrainingLaunchReceiptV1
{
    public int SchemaVersion { get; init; } = 1;

    public int Pid { get; init; }

    public int Pgid { get; init; }

    public string? ExecutablePath { get; init; }

    public long StartTicks { get; init; }

    public string RunToken { get; init; } = string.Empty;

    /// <summary>The boot the process was spawned in; null when unknown, including every receipt written before it was recorded (still schema 1).</summary>
    public string? BootId { get; init; }
}

/// <summary>
///     The minimum of a Hugging Face <c>config.json</c> the defaults calculator needs. Every field is nullable: a
///     repository is free to omit any of them, and a missing field must degrade the estimate rather than fail the parse.
/// </summary>
public sealed record BaseCheckpointConfigV1
{
    [JsonPropertyName("model_type")]
    public string? ModelType { get; init; }

    [JsonPropertyName("architectures")]
    public IReadOnlyList<string>? Architectures { get; init; }

    [JsonPropertyName("hidden_size")]
    public int? HiddenSize { get; init; }

    [JsonPropertyName("intermediate_size")]
    public int? IntermediateSize { get; init; }

    [JsonPropertyName("num_hidden_layers")]
    public int? NumHiddenLayers { get; init; }

    [JsonPropertyName("num_attention_heads")]
    public int? NumAttentionHeads { get; init; }

    [JsonPropertyName("vocab_size")]
    public int? VocabSize { get; init; }

    [JsonPropertyName("max_position_embeddings")]
    public int? MaxPositionEmbeddings { get; init; }

    /// <summary>The storage dtype as current transformers writes it. A non-string value (a per-module map) reads as undeclared.</summary>
    [JsonPropertyName("dtype")]
    [JsonConverter(typeof(StringOrNullConverter))]
    public string? Dtype { get; init; }

    /// <summary>The older spelling of <see cref="Dtype" />, read only when <c>dtype</c> is absent.</summary>
    [JsonPropertyName("torch_dtype")]
    [JsonConverter(typeof(StringOrNullConverter))]
    public string? TorchDtype { get; init; }

    /// <summary><c>dtype</c>, else <c>torch_dtype</c>; null when neither is a string.</summary>
    [JsonIgnore]
    public string? DeclaredDtype => Dtype ?? TorchDtype;

    /// <summary>Each block's kind, in order, on a model that mixes them.</summary>
    [JsonPropertyName("layer_types")]
    public IReadOnlyList<string>? LayerTypes { get; init; }

    /// <summary>On a hybrid model that leaves out <see cref="LayerTypes" />: every this-many-th block is full attention.</summary>
    [JsonPropertyName("full_attention_interval")]
    public int? FullAttentionInterval { get; init; }

    /// <summary>Kept as read, of any JSON type: Model Lab only asks whether a window is set. The two below likewise.</summary>
    [JsonPropertyName("sliding_window")]
    public JsonElement? SlidingWindow { get; init; }

    [JsonPropertyName("attention_chunk_size")]
    public JsonElement? AttentionChunkSize { get; init; }

    [JsonPropertyName("num_kv_shared_layers")]
    public JsonElement? NumKvSharedLayers { get; init; }

    /// <summary>A mixture-of-experts model's switch for returning its router logits, which a Model Lab trace does not support.</summary>
    [JsonPropertyName("output_router_logits")]
    public bool? OutputRouterLogits { get; init; }

    /// <summary>The nested text model of a multimodal checkpoint; <see cref="TrainingFootprintEstimator.ReadConfigOrNull" /> lifts its fields to this level.</summary>
    [JsonPropertyName("text_config")]
    public BaseCheckpointConfigV1? TextConfig { get; init; }

    /// <summary>Reads a JSON string, and any other JSON value as null rather than failing the whole document.</summary>
    private sealed class StringOrNullConverter : JsonConverter<string?>
    {
        public override bool HandleNull => true;

        public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String)
            {
                return reader.GetString();
            }

            reader.Skip();
            return null;
        }

        public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value);
    }
}

/// <summary>What one run is expected to cost, and whether the host can pay it.</summary>
/// <remarks>
///     Fails toward rejection by construction: the activation term is inherently fuzzy, so the estimate carries
///     headroom and a floor rather than pretending to predict VRAM to the megabyte.
/// </remarks>
public sealed class TrainingFootprintEstimate
{
    public required long GpuBytes { get; init; }

    public required long RamBytes { get; init; }

    public required long ParameterCount { get; init; }

    public required long TrainableParameterCount { get; init; }

    public required bool Experimental { get; init; }
}

/// <summary>The wizard's computed starting point plus the estimate behind it.</summary>
public sealed record TrainingRunDefaults
{
    public required TrainingRunOptionsV1 Options { get; init; }

    public required TrainingFootprintEstimate Estimate { get; init; }

    public required long AvailableVramBytes { get; init; }

    public required bool VramKnown { get; init; }

    public required bool Fits { get; init; }

    public required string? RejectionReason { get; init; }
}

/// <summary>The base checkpoint's licensing as the run wizard presents it.</summary>
public sealed class TrainingLicenseGateView
{
    public required Guid BaseArtifactId { get; init; }

    public required string RepoId { get; init; }

    public required string? License { get; init; }

    public required bool IsGated { get; init; }

    public required bool MetadataPresent { get; init; }

    public required string ConfirmationText { get; init; }
}

/// <summary>A refusal the run surface reports as a 4xx rather than as a fault. Message is operator-facing.</summary>
public sealed class TrainingRunRejectedException : Exception
{
    public TrainingRunRejectedException()
    {
    }

    public TrainingRunRejectedException(string message)
        : base(message)
    {
    }

    public TrainingRunRejectedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>What the operator asked for. Options are optional — omitted means "use the computed defaults".</summary>
public sealed class CreateTrainingRunCommand
{
    public required Guid DatasetId { get; init; }

    public required long ExpectedDatasetVersion { get; init; }

    public required Guid BaseArtifactId { get; init; }

    public required bool LicenseConfirmed { get; init; }

    public TrainingRunOptionsV1? Options { get; init; }

    /// <summary>The installed GGUF to link as the base's counterpart; null lets the linker suggest one by repo convention.</summary>
    public string? LinkedModelName { get; init; }
}
