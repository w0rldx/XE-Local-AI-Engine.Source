namespace XE_Local_AI_Engine.Client.Services.Inference;

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Inference.Implementation;
using XE_Local_AI_Engine.Client.Services.Runtimes.Llama;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Providers.LlamaServer.Options;

/// <summary>
///     Captures the versioned identity of every launch-affecting fact that makes a persisted replay comparable.
/// </summary>
/// <remarks>
///     The canonical document deliberately represents llama.cpp-owned batch defaults as an explicit mode rather than
///     treating an absent numeric value as equivalent to any particular default.
/// </remarks>
public interface ILaunchPolicyFingerprintProvider
{
    Task<LaunchPolicyFingerprint> CaptureAsync(InferenceProfileFingerprintInput input, CancellationToken ct);

    Task<LaunchPolicyFingerprint> CaptureAsync(InferenceProfileRecord profile, string modelFilePath, CancellationToken ct);

    Task<bool> MatchesAsync(InferenceProfileRecord profile, string modelFilePath, CancellationToken ct);

    /// <summary>
    ///     <see cref="MatchesAsync(InferenceProfileRecord, string, CancellationToken)" /> checked against the per-model
    ///     thread pair the caller already read; <see langword="null" /> reads the model's launch options once instead.
    ///     <paramref name="installedBinaryOnly" /> as <see cref="InferenceProfileFingerprintInput.InstalledBinaryOnly" />.
    /// </summary>
    Task<bool> MatchesAsync(InferenceProfileRecord profile, string modelFilePath, ModelThreadValues? modelThreads, bool installedBinaryOnly, CancellationToken ct);
}

public sealed class LaunchPolicyFingerprintProvider : ILaunchPolicyFingerprintProvider
{
    // 5: the LoRA adapter member joined the model identity — a frozen replay captured before adapters existed cannot
    // prove whether an adapter was applied, so every v4 fingerprint is hard-rejected and re-fitted once.
    public const int CurrentVersion = 5;

    private const char FingerprintSeparator = '.';
    private const int ParallelSlots = 1;
    private const int StableCaptureAttempts = 3;
    private const string RuntimeDefaultMode = "llama-runtime-default";

    private static readonly JsonSerializerOptions SerializerOptions = JsonSerializerOptions.Web;
    private readonly IInstalledRuntimeStore _installedRuntimeStore;
    private readonly ILlamaCppBinaryManager _binaryManager;
    private readonly LlamaServerLaunchPolicyOptions _launchPolicyOptions;
    private readonly LaunchPolicyFileHashCache _fileHashCache;
    private readonly LlamaCppLaunchOptions _launchOptions;
    private readonly IGgufModelStore _modelStore;
    private readonly IGgufModelRegistry _modelRegistry;
    private readonly LlamaServerSupervisorOptions _supervisorOptions;

    public LaunchPolicyFingerprintProvider(IInstalledRuntimeStore installedRuntimeStore,
        ILlamaCppBinaryManager binaryManager,
        IGgufModelStore modelStore,
        IGgufModelRegistry modelRegistry,
        LlamaServerSupervisorOptions supervisorOptions,
        LlamaServerLaunchPolicyOptions launchPolicyOptions,
        LaunchPolicyFileHashCache fileHashCache,
        LlamaCppLaunchOptions launchOptions)
    {
        ArgumentNullException.ThrowIfNull(launchOptions);
        _launchOptions = launchOptions;
        ArgumentNullException.ThrowIfNull(installedRuntimeStore);
        ArgumentNullException.ThrowIfNull(binaryManager);
        ArgumentNullException.ThrowIfNull(launchPolicyOptions);
        ArgumentNullException.ThrowIfNull(fileHashCache);
        ArgumentNullException.ThrowIfNull(modelStore);
        ArgumentNullException.ThrowIfNull(modelRegistry);
        ArgumentNullException.ThrowIfNull(supervisorOptions);
        _installedRuntimeStore = installedRuntimeStore;
        _binaryManager = binaryManager;
        _launchPolicyOptions = launchPolicyOptions;
        _fileHashCache = fileHashCache;
        _modelStore = modelStore;
        _modelRegistry = modelRegistry;
        _supervisorOptions = supervisorOptions;
    }

    internal long FullFileHashComputationCount => _fileHashCache.FullHashComputationCount;

    public Task<LaunchPolicyFingerprint> CaptureAsync(InferenceProfileRecord profile, string modelFilePath, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);

        return CaptureAsync(ToInput(profile, modelFilePath), ct);
    }

    public Task<bool> MatchesAsync(InferenceProfileRecord profile, string modelFilePath, CancellationToken ct)
    {
        return MatchesAsync(profile, modelFilePath, modelThreads: null, installedBinaryOnly: false, ct);
    }

    public async Task<bool> MatchesAsync(InferenceProfileRecord profile,
        string modelFilePath,
        ModelThreadValues? modelThreads,
        bool installedBinaryOnly,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (profile.LaunchPolicyFingerprintVersion != CurrentVersion
            || !TrySplitFingerprint(profile.LaunchPolicyFingerprint, out var expectedStrongHash, out var expectedValidationHash))
        {
            return false;
        }

        var input = ToInput(profile, modelFilePath) with
        {
            InstalledBinaryOnly = installedBinaryOnly
        };
        var currentValidationDocumentHash = await CaptureValueAsync(input,
            includeContentHashes: false,
            modelThreads ?? await _launchOptions.GetEffectiveThreadsAsync(input.ModelName, ct),
            ct);
        var currentValidationHash = BindValidationHash(expectedStrongHash, currentValidationDocumentHash);
        return string.Equals(currentValidationHash, expectedValidationHash, StringComparison.Ordinal);
    }

    private static InferenceProfileFingerprintInput ToInput(InferenceProfileRecord profile, string modelFilePath)
    {
        return new InferenceProfileFingerprintInput
        {
            ModelName = profile.ModelName,
            Role = profile.Role,
            Backend = profile.Backend,
            ModelFilePath = modelFilePath,
            CtxSize = profile.CtxSize,
            NGpuLayers = profile.NGpuLayers,
            TensorSplit = profile.TensorSplit,
            OverrideTensor = profile.OverrideTensor,
            KvTypeK = profile.KvTypeK,
            KvTypeV = profile.KvTypeV,
            FlashAttn = profile.FlashAttn
        };
    }

    /// <summary>Captures the versioned launch-policy fingerprint for <paramref name="input" />.</summary>
    /// <remarks>
    ///     The canonical document is an anonymous type serialized with <c>JsonSerializerDefaults.Web</c>, which writes
    ///     nulls, so no member can be omitted conditionally and adding one would change every hash ever produced. A
    ///     fact outside that shape is therefore APPENDED as a fixed literal suffix, which can never be read as
    ///     document content (<c>BindValidationHash</c> combines values the same way), and folded at its default so a
    ///     node that never touched the knob hashes exactly the bytes it always has.
    /// </remarks>
    public async Task<LaunchPolicyFingerprint> CaptureAsync(InferenceProfileFingerprintInput input, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (string.IsNullOrWhiteSpace(input.ModelName))
        {
            throw new ArgumentException("Model name must be non-empty.", nameof(input));
        }

        if (string.IsNullOrWhiteSpace(input.Backend))
        {
            throw new ArgumentException("Backend must be non-empty.", nameof(input));
        }

        if (string.IsNullOrWhiteSpace(input.ModelFilePath))
        {
            throw new ArgumentException("Model file path must be non-empty.", nameof(input));
        }

        ct.ThrowIfCancellationRequested();

        // One option read per capture: every pass below hashes the same pair, the one the caller launches with when it supplied it.
        var modelThreads = input.ModelThreads ?? await _launchOptions.GetEffectiveThreadsAsync(input.ModelName, ct);
        for (var attempt = 0; attempt < StableCaptureAttempts; attempt++)
        {
            var validationBefore = await CaptureValueAsync(input, includeContentHashes: false, modelThreads, ct);
            var strongHash = await CaptureValueAsync(input, includeContentHashes: true, modelThreads, ct);
            var validationAfter = await CaptureValueAsync(input, includeContentHashes: false, modelThreads, ct);
            if (string.Equals(validationBefore, validationAfter, StringComparison.Ordinal))
            {
                var boundValidationHash = BindValidationHash(strongHash, validationAfter);
                return new LaunchPolicyFingerprint
                {
                    Version = CurrentVersion,
                    Value = string.Concat(strongHash, FingerprintSeparator, boundValidationHash)
                };
            }
        }

        throw new IOException("The model or selected llama.cpp runtime changed while its launch-policy fingerprint was being captured. Retry after file updates finish.");
    }

    private async Task<string> CaptureValueAsync(InferenceProfileFingerprintInput input,
        bool includeContentHashes,
        ModelThreadValues modelThreads,
        CancellationToken ct)
    {
        var file = new FileInfo(input.ModelFilePath);
        file.Refresh();
        if (!file.Exists)
        {
            throw new FileNotFoundException("The local GGUF file no longer exists.", input.ModelFilePath);
        }

        var modelIdentity = await ResolveModelIdentityAsync(input.ModelName,
            input.ModelFilePath,
            file,
            includeContentHashes,
            ct);
        var runtime = await _installedRuntimeStore.ReadAsync(ct);
        var requestedVariant = input.Backend.ToUpperInvariant() switch
        {
            "CUDA" => GpuVariant.Cuda,
            "VULKAN" => GpuVariant.Vulkan,
            "CPU" => GpuVariant.Cpu,
            _ => throw new ArgumentException("Backend is not a supported llama.cpp variant.", nameof(input))
        };
        var binary = input.InstalledBinaryOnly
            ? await _binaryManager.FindInstalledBinaryAsync(requestedVariant, ct)
              ?? throw new LlamaRuntimeNotInstalledException("The llama.cpp runtime is not installed.")
            : await _binaryManager.EnsureBinaryAsync(requestedVariant, ct);
        var executableIdentity = includeContentHashes
            ? await _fileHashCache.GetSha256Async(binary.ServerExecutablePath, ct)
            : await RuntimeBundleIdentityCalculator.GetFileValidationIdentityAsync(binary.ServerExecutablePath,
                _fileHashCache,
                ct);
        var runtimeBundle = await RuntimeBundleIdentityCalculator.ComputeAsync(binary.ServerExecutablePath,
            (path, token) => includeContentHashes
                ? _fileHashCache.GetSha256Async(path, token)
                : RuntimeBundleIdentityCalculator.GetFileValidationIdentityAsync(path, _fileHashCache, token),
            ct);
        var isOperatorOverride = string.Equals(binary.Version, "override", StringComparison.OrdinalIgnoreCase);
        var isManagedSourceBuild = !isOperatorOverride && runtime?.SourceBuildPath is not null;
        var runtimeProvenance = "prebuilt-or-unavailable";
        if (isOperatorOverride)
        {
            runtimeProvenance = "operator-override";
        }
        else if (isManagedSourceBuild)
        {
            runtimeProvenance = "managed-source-build";
        }

        var role = Enum.IsDefined(typeof(ModelRole), input.Role)
            ? (ModelRole)input.Role
            : (ModelRole?)null;
        var roleIdentity = role?.ToString() ?? $"unknown:{input.Role}";
        var effectivePerSequenceContext = ResolvePerSequenceContext(input.CtxSize, ParallelSlots, kvUnified: false);
        var chatLaunch = await ResolveChatLaunchIdentityAsync(role, includeContentHashes, ct);
        var cpuThreadPolicy = ResolveCpuThreadPolicyIdentity(requestedVariant, modelThreads);

        var canonical = new
        {
            schemaVersion = CurrentVersion,
            contentIdentityMode = includeContentHashes ? "strong-sha256" : "validation-stamp-v1",
            runtime = new
            {
                tag = isOperatorOverride ? "not-applicable" : runtime?.Tag ?? "unavailable",
                asset = isOperatorOverride ? "not-applicable" : runtime?.Asset ?? "unavailable",
                archiveSha256 = isOperatorOverride ? "not-applicable" : runtime?.Sha256 ?? "unavailable",
                variant = isOperatorOverride ? "not-applicable" : runtime?.Variant.ToString() ?? "unavailable",
                provenance = runtimeProvenance,
                sourceRepository = isManagedSourceBuild ? runtime?.SourceRepository : null,
                sourceCommit = isManagedSourceBuild ? runtime?.SourceCommit : null,
                selectedExecutable = new
                {
                    version = binary.Version,
                    variant = binary.Variant.ToString(),
                    contentIdentity = executableIdentity,
                    runtimeBundleIdentity = runtimeBundle.Identity,
                    runtimeBundle.FileCount,
                    binary.IsPinnedFallback
                }
            },
            model = new
            {
                identity = input.ModelName,
                identitySource = modelIdentity.Source,
                contentIdentity = modelIdentity.ContentIdentity,
                guardSha256 = modelIdentity.GuardSha256,
                fileLengthBytes = file.Length,
                fileLastWriteUtcTicks = file.LastWriteTimeUtc.Ticks,
                adapter = await ResolveAdapterIdentityAsync(input.ModelName, ct)
            },
            launch = new
            {
                contextAllocation = ContextAllocationIdentity(_launchPolicyOptions),
                role = roleIdentity,
                backend = input.Backend.ToUpperInvariant(),
                parallel = ParallelSlots,
                batch = new
                {
                    mode = RuntimeDefaultMode,
                    value = (int?)null
                },
                microBatch = new
                {
                    mode = RuntimeDefaultMode,
                    value = (int?)null
                },
                requestedTotalContextTokens = input.CtxSize,
                effectiveTotalContextTokens = effectivePerSequenceContext * ParallelSlots,
                perSequenceContext = new
                {
                    derivation = "ceil((requested-total / parallel) / 256) * 256",
                    tokens = effectivePerSequenceContext
                },
                kvUnified = false,
                noWarmup = true,
                input.NGpuLayers,
                input.TensorSplit,
                input.OverrideTensor,
                input.KvTypeK,
                input.KvTypeV,
                input.FlashAttn,
                chat = chatLaunch,
                cpuThreadPolicy
            }
        };

        var json = JsonSerializer.Serialize(canonical, SerializerOptions);

        // The node's SELECTED KV-cache type is part of a profile's identity, so a frozen profile explored under another type goes stale
        // instead of replaying a type the operator has since changed. A CPU spawn never quantizes KV, so a CPU row must not stale for a knob it cannot reach.
        var selectedKv = ResolveSelectedKvCacheIdentity();
        if (requestedVariant != GpuVariant.Cpu
            && !string.Equals(selectedKv, LlamaServerKvCacheTypes.Q8_0, StringComparison.Ordinal))
        {
            json = string.Concat(json, "|selectedKvCacheType=", selectedKv);
        }

        // Per-model threads reach the launch on every build, so they are identity on every build; a model without one hashes today's bytes.
        if (modelThreads.IsSet)
        {
            json = string.Concat(json, "|model-threads=", FormatThreadCount(modelThreads.Threads), "/", FormatThreadCount(modelThreads.ThreadsBatch));
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
    }

    /// <summary>
    ///     The context-allocation member of the fingerprint: the versioned policy constants and the node values they combine with.
    /// </summary>
    /// <remarks>
    ///     The llama badge's launch stamp carries this same value, so a policy-version or tier bump clears both. A new
    ///     launch-affecting member of the fingerprint needs a member in that stamp (<c>LlamaCppLoadTest.LaunchStampAsync</c>) too.
    /// </remarks>
    internal static object ContextAllocationIdentity(LlamaServerLaunchPolicyOptions options) =>
        new
        {
            policyVersion = LlamaServerLaunchPolicyOptions.ContextAllocationPolicyVersion,
            precedence = "frozen-profile>deterministic-override>hardware-tier",
            chatTiers = LlamaServerLaunchPolicyOptions.ChatContextTiers,
            roleDefaults = new
            {
                providerFallbackChatTokens = options.ChatContextTokens,
                embeddingTokens = options.EmbeddingContextTokens,
                rerankerTokens = options.RerankerContextTokens
            },
            deterministicOverrideTokens = options.DeterministicContextTokensOverride,
            trainCeilingSafetyMarginTokens = options.ContextSafetyMarginTokens,
            contextAlignmentTokens = LlamaServerLaunchPolicyOptions.ContextAlignmentTokens,
            gpuReserve = new
            {
                fraction = options.GpuReserveFraction,
                minimumBytes = LlamaServerLaunchPolicyOptions.MinimumGpuReserveBytes
            },
            ramReserve = new
            {
                fraction = options.RamReserveFraction,
                minimumBytes = LlamaServerLaunchPolicyOptions.MinimumRamReserveBytes
            },
            kvFootprintBaseline = "f16-conservative",
            admission = "global-free-gpu-and-available-ram",
            processAllocationEvidence = "stable-total-or-process-budget-no-live-free-sample"
        };

    // The KV-cache type this node would launch with today. EnableGpuKvCacheQuantization is what the launch policy actually
    // tests, so the flag and the type collapse into one token here: quantization off reads as f16 whatever the type says.
    private string ResolveSelectedKvCacheIdentity() =>
        _launchPolicyOptions.EnableGpuKvCacheQuantization
            ? _launchPolicyOptions.KvCacheType
            : LlamaServerKvCacheTypes.F16;

    /// <summary>
    ///     The adapter member of a LoRA model's identity — <see langword="null" /> for an ordinary model, so an entry
    ///     without an adapter contributes a stable absent marker rather than a shifting shape.
    /// </summary>
    /// <remarks>
    ///     Uses the registry's recorded member fingerprint, not a file read: it already commits to the adapter's bytes
    ///     and size, and the entry's own RegistryRevision commits to it in turn.
    /// </remarks>
    private async Task<object?> ResolveAdapterIdentityAsync(string modelName, CancellationToken ct)
    {
        var entry = await _modelRegistry.FindAsync(modelName, ct);
        if (entry?.AdapterFileName is null)
        {
            return null;
        }

        return new
        {
            fileName = entry.AdapterFileName,
            memberFingerprint = entry.AdapterMemberFingerprint,
            sizeBytes = entry.AdapterSizeBytes,
            baseModelName = entry.BaseModelName
        };
    }

    private async Task<object?> ResolveChatLaunchIdentityAsync(ModelRole? role,
        bool includeContentHashes,
        CancellationToken ct)
    {
        if (role != ModelRole.Chat)
        {
            return null;
        }

        var speculative = _supervisorOptions.Speculative;
        var mode = speculative.NormalizedMode;
        if (!speculative.IsEnabled)
        {
            return new
            {
                cacheReuseTokens = _supervisorOptions.ChatCacheReuse > 0
                    ? _supervisorOptions.ChatCacheReuse
                    : (int?)null,
                speculative = new
                {
                    mode
                }
            };
        }

        if (!speculative.RequiresExternalDraftModel)
        {
            // No second GGUF to identify: ngram-* self-speculates and draft-mtp drafts from heads in the main model.
            // draft-mtp does still honor --spec-draft-n-max, so that knob stays part of the launch identity for it.
            var draftMaxTokens = speculative.DraftMaxTokens > 0 ? speculative.DraftMaxTokens : (int?)null;
            object identity = speculative.ModeClass is SpeculativeModeClass.MainModelHeads
                ? new
                {
                    mode,
                    draftMaxTokens
                }
                : new
                {
                    mode
                };

            return new
            {
                cacheReuseTokens = _supervisorOptions.ChatCacheReuse > 0
                    ? _supervisorOptions.ChatCacheReuse
                    : (int?)null,
                speculative = identity
            };
        }

        var draftModelPath = speculative.DraftModelPath;
        if (string.IsNullOrWhiteSpace(draftModelPath)
            && !string.IsNullOrWhiteSpace(_supervisorOptions.SpeculativeDraftModelName))
        {
            draftModelPath = await _modelStore.ResolveModelFilePathAsync(_supervisorOptions.SpeculativeDraftModelName,
                ct);
        }

        if (string.IsNullOrWhiteSpace(draftModelPath) || !File.Exists(draftModelPath))
        {
            throw new FileNotFoundException("The configured speculative-decoding draft GGUF file no longer exists.",
                draftModelPath);
        }

        return new
        {
            cacheReuseTokens = _supervisorOptions.ChatCacheReuse > 0
                ? _supervisorOptions.ChatCacheReuse
                : (int?)null,
            speculative = new
            {
                mode,
                draftModel = new
                {
                    configuredName = _supervisorOptions.SpeculativeDraftModelName,
                    resolvedFileName = Path.GetFileName(draftModelPath),
                    identity = await ResolveModelIdentityAsync(_supervisorOptions.SpeculativeDraftModelName,
                        draftModelPath,
                        new FileInfo(draftModelPath),
                        includeContentHashes,
                        ct)
                },
                draftMaxTokens = speculative.DraftMaxTokens > 0 ? speculative.DraftMaxTokens : (int?)null,
                speculative.DraftGpuLayers
            }
        };
    }

    private static string FormatThreadCount(int? value) =>
        value?.ToString(CultureInfo.InvariantCulture) ?? "-";

    // With a per-model value set, only what the launch emits is identity, so a node count that value shadows changes nothing.
    private object? ResolveCpuThreadPolicyIdentity(GpuVariant variant, ModelThreadValues modelThreads)
    {
        if (modelThreads.IsSet)
        {
            var emitted = LlamaServerThreadResolution.Resolve(variant, _launchPolicyOptions, modelThreads.Threads, modelThreads.ThreadsBatch);
            return new
            {
                resolvedThreads = emitted.Threads,
                resolvedThreadsBatch = emitted.ThreadsBatch
            };
        }

        if (variant != GpuVariant.Cpu)
        {
            return null;
        }

        var logicalProcessorCount = Environment.ProcessorCount;
        var estimatedPhysicalProcessorCount =
            _launchPolicyOptions.AssumeSimultaneousMultithreading && logicalProcessorCount >= 2
                ? logicalProcessorCount / 2
                : logicalProcessorCount;
        estimatedPhysicalProcessorCount = Math.Max(estimatedPhysicalProcessorCount, 1);

        var threads = _launchPolicyOptions.EnableCpuThreadPolicy
            ? _launchPolicyOptions.CpuThreadCount
              ?? Math.Max(estimatedPhysicalProcessorCount - _launchPolicyOptions.CpuThreadReserve, 1)
            : (int?)null;
        var threadsBatch = _launchPolicyOptions.EnableCpuThreadPolicy
            ? _launchPolicyOptions.CpuThreadsBatchCount ?? estimatedPhysicalProcessorCount
            : (int?)null;

        return new
        {
            _launchPolicyOptions.EnableCpuThreadPolicy,
            _launchPolicyOptions.AssumeSimultaneousMultithreading,
            _launchPolicyOptions.CpuThreadReserve,
            _launchPolicyOptions.CpuThreadCount,
            _launchPolicyOptions.CpuThreadsBatchCount,
            logicalProcessorCount,
            estimatedPhysicalProcessorCount,
            resolvedThreads = threads,
            resolvedThreadsBatch = threadsBatch
        };
    }

    private static int ResolvePerSequenceContext(int requestedTotalContext, int parallel, bool kvUnified)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(requestedTotalContext, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(parallel, 1);

        if (kvUnified)
        {
            return requestedTotalContext;
        }

        const int contextAlignment = 256;
        var divided = Math.Max(1, requestedTotalContext / parallel);
        return checked(((divided + contextAlignment - 1) / contextAlignment) * contextAlignment);
    }

    private async Task<ModelContentIdentity> ResolveModelIdentityAsync(string? modelName,
        string filePath,
        FileInfo file,
        bool includeContentHashes,
        CancellationToken ct)
    {
        file.Refresh();
        if (!file.Exists)
        {
            throw new FileNotFoundException("The local GGUF file no longer exists.", filePath);
        }

        if (!string.IsNullOrWhiteSpace(modelName))
        {
            var entry = await _modelRegistry.FindAsync(modelName, ct);
            if (entry is not null
                && PathContainment.PathsEqual(entry.LocalPath, file.FullName)
                && entry.SizeBytes == file.Length
                && TryNormalizeSha256(entry.Sha256, out var registrySha256))
            {
                var guard = await _fileHashCache.GetGuardSha256Async(file.FullName, ct);
                return includeContentHashes
                    ? new ModelContentIdentity
                    {
                        Source = "verified-registry-sha256",
                        ContentIdentity = registrySha256,
                        GuardSha256 = guard
                    }
                    : new ModelContentIdentity
                    {
                        Source = "validation-stamp-v1",
                        ContentIdentity = RuntimeBundleIdentityCalculator.BuildValidationIdentity(file, guard, registrySha256),
                        GuardSha256 = guard
                    };
            }
        }

        if (includeContentHashes)
        {
            return new ModelContentIdentity
            {
                Source = "memoized-local-file-sha256",
                ContentIdentity = await _fileHashCache.GetSha256Async(file.FullName, ct),
                GuardSha256 = null
            };
        }

        var validationGuard = await _fileHashCache.GetGuardSha256Async(file.FullName, ct);
        return new ModelContentIdentity
        {
            Source = "validation-stamp-v1",
            ContentIdentity = RuntimeBundleIdentityCalculator.BuildValidationIdentity(file, validationGuard, authoritySha256: null),
            GuardSha256 = validationGuard
        };
    }

    private static bool TryNormalizeSha256(string? value, [NotNullWhen(true)] out string? normalized)
    {
        if (value is { Length: 64 } && value.All(Uri.IsHexDigit))
        {
            normalized = value.ToUpperInvariant();
            return true;
        }

        normalized = null;
        return false;
    }

    private static bool TrySplitFingerprint(string? value,
        [NotNullWhen(true)] out string? strongHash,
        [NotNullWhen(true)] out string? validationHash)
    {
        strongHash = null;
        validationHash = null;
        if (value is not { Length: 129 } || value[64] != FingerprintSeparator)
        {
            return false;
        }

        var candidateStrong = value[..64];
        var candidateValidation = value[65..];
        if (!candidateStrong.All(Uri.IsHexDigit) || !candidateValidation.All(Uri.IsHexDigit))
        {
            return false;
        }

        strongHash = candidateStrong;
        validationHash = candidateValidation;
        return true;
    }

    private static string BindValidationHash(string strongHash, string validationDocumentHash)
    {
        var canonical = string.Concat(strongHash, ":", validationDocumentHash);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    private sealed record ModelContentIdentity
    {
        public required string Source { get; init; }

        public required string ContentIdentity { get; init; }

        public required string? GuardSha256 { get; init; }
    }
}
