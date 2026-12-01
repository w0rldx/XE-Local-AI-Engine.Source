namespace XE_Local_AI_Engine.Client.Services.Inference;

/// <summary>Inputs needed before an explored profile has been persisted.</summary>
public sealed record InferenceProfileFingerprintInput
{
    public required string ModelName { get; init; }

    public required int Role { get; init; }

    public required string Backend { get; init; }

    public required string ModelFilePath { get; init; }

    public required int CtxSize { get; init; }

    public required int? NGpuLayers { get; init; }

    public required string? TensorSplit { get; init; }

    public required string? OverrideTensor { get; init; }

    public required string? KvTypeK { get; init; }

    public required string? KvTypeV { get; init; }

    public required bool FlashAttn { get; init; }

    /// <summary>
    ///     The per-model thread pair the caller already read and launches with; <see langword="null" /> makes the
    ///     capture read the model's launch options once itself.
    /// </summary>
    public ModelThreadValues? ModelThreads { get; init; }

    /// <summary>
    ///     Resolve the runtime with the read-only installed-binary lookup: a read (the verification badge) never acquires
    ///     or repairs a runtime, and none installed fails the capture with <c>LlamaRuntimeNotInstalledException</c>.
    /// </summary>
    public bool InstalledBinaryOnly { get; init; }
}

/// <summary>
///     A model's validated per-model thread counts, as <c>LlamaCppLaunchOptions.GetEffectiveThreadsAsync</c> returns
///     them; a <see langword="null" /> value is automatic.
/// </summary>
public sealed record ModelThreadValues
{
    /// <summary>No per-model value: the launch and the fingerprint stay exactly as they are without options.</summary>
    public static readonly ModelThreadValues None = new();

    public int? Threads { get; init; }

    public int? ThreadsBatch { get; init; }

    /// <summary>Whether either value is set, which is exactly when a launch carries a per-model thread count.</summary>
    public bool IsSet => Threads is not null || ThreadsBatch is not null;
}

/// <summary>
///     Persisted launch-policy identity: schema version plus a strong capture hash and a cheap validation hash. The
///     validation half lets cold-spawn staleness checks avoid streaming multi-gigabyte model/runtime files.
/// </summary>
public sealed record LaunchPolicyFingerprint
{
    public required int Version { get; init; }

    public required string Value { get; init; }
}
