namespace XE_Local_AI_Engine.Providers.LlamaServer.Contracts;

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>
///     The allow-listed, content-free projection of ONE llama-server spawn's launch shape, and the single canonical
///     description both the argument-vector builder emits from and a caller hashes.
/// </summary>
/// <remarks>
///     It covers the context window, placement, KV-cache and flash-attention vector, thread and batch sizes and the
///     role-derived serving flags, so an intended and an actual launch are described by the same values. NOTHING
///     ADDRESSABLE appears here — no model or executable path, no host, no port — so a receipt built around it is safe
///     to persist and display; <see cref="TensorSplit" />/<see cref="OverrideTensor" /> are llama.cpp placement
///     expressions, not filesystem locations. Property order is the canonical serialization order.
/// </remarks>
public sealed record LlamaServerLaunchProjection
{
    /// <summary>Whether the spawn hands placement to llama.cpp auto-fit (<c>--fit on</c>); GPU explore only.</summary>
    public required bool AutoFit { get; init; }

    /// <summary>Whether the spawn exposes <c>/metrics</c>; every GPU spawn does, a CPU spawn never does.</summary>
    public required bool Metrics { get; init; }

    /// <summary>The <c>-c</c> value emitted, or <see langword="null" /> when the spawn emits none.</summary>
    public required int? ContextTokens { get; init; }

    /// <summary>The replayed <c>--n-gpu-layers</c> value, or <see langword="null" />.</summary>
    public required int? GpuLayers { get; init; }

    /// <summary>The replayed <c>-ts</c> expression, or <see langword="null" />.</summary>
    public required string? TensorSplit { get; init; }

    /// <summary>The replayed <c>-ot</c> expression, or <see langword="null" />.</summary>
    public required string? OverrideTensor { get; init; }

    /// <summary>Whether every Mixture-of-Experts weight is pinned to system RAM (<c>--cpu-moe</c>); GPU explore only, and never together with <see cref="OverrideTensor" />.</summary>
    public required bool CpuMoe { get; init; }

    /// <summary>The <c>-ctk</c> element type, or <see langword="null" /> when KV stays at the f16 default.</summary>
    public required string? KvCacheTypeK { get; init; }

    /// <summary>The <c>-ctv</c> element type; always equal to <see cref="KvCacheTypeK" /> or null with it.</summary>
    public required string? KvCacheTypeV { get; init; }

    /// <summary><c>on</c> when the fused flash-attention path is pinned, otherwise <c>auto</c> (no flag emitted).</summary>
    public required string FlashAttentionMode { get; init; }

    /// <summary>The CPU generation thread count (<c>-t</c>), or <see langword="null" /> on a GPU build.</summary>
    public required int? Threads { get; init; }

    /// <summary>The CPU prompt-batch thread count (<c>-tb</c>), or <see langword="null" /> on a GPU build.</summary>
    public required int? ThreadsBatch { get; init; }

    /// <summary>The pooled-role logical batch size (<c>-b</c>), or <see langword="null" /> for chat.</summary>
    public required int? BatchSize { get; init; }

    /// <summary>The pooled-role physical micro-batch size (<c>-ub</c>), or <see langword="null" /> for chat.</summary>
    public required int? UbatchSize { get; init; }

    /// <summary>
    ///     The <c>--parallel</c> slot count: the admitted chat slot count (<see cref="LlamaServerChatSlots.Count" /> over
    ///     one unified KV pool, or 1), 1 for every other role.
    /// </summary>
    public required int Parallel { get; init; }

    /// <summary>
    ///     The per-slot context cap (<c>--kv-unified-per-slot</c>), the chat window when <see cref="ContextTokens" />
    ///     carries the window plus the background headroom; <see langword="null" /> for every other role.
    /// </summary>
    public required int? SlotContextTokens { get; init; }

    /// <summary>The chat prompt-prefix reuse window (<c>--cache-reuse</c>), or <see langword="null" /> when unset.</summary>
    public required int? CacheReuse { get; init; }

    /// <summary>The host prompt-cache budget (<c>--cache-ram</c>); 0 disables it.</summary>
    public required int CacheRamMiB { get; init; }

    /// <summary>Whether the chat template/tool grammar is enabled (<c>--jinja</c>); chat role only.</summary>
    public required bool Jinja { get; init; }

    /// <summary>The <c>--pooling</c> value: the embedding profile's pooling for embedding, <c>rank</c> for the reranker, null otherwise.</summary>
    public required string? Pooling { get; init; }

    /// <summary>The <c>--fit-target</c> margin in MiB beside <c>--fit on</c>, or <see langword="null" /> when none is emitted.</summary>
    /// <remarks>
    ///     Excluded from serialization and so from <see cref="ComputeIdentity" />: it follows live admission pressure, while the identity names the
    ///     launch shape a benchmark or receipt compares.
    /// </remarks>
    [JsonIgnore]
    public int? FitTargetMiB { get; init; }

    /// <summary>Device memory reserved for caching file-backed MoE experts, in MiB.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MoeCacheMiB { get; init; }

    /// <summary>
    ///     The version of the identity SCHEME this type computes, governed by the same contract as the member list
    ///     above: THE TWO MOVE TOGETHER. A persisted <see langword="null" /> reads as <c>1</c>.
    /// </summary>
    /// <remarks>
    ///     A hash computed under one scheme says nothing about a hash computed under another, so persisted intents
    ///     record the scheme they were frozen under and work that straddles a change is failed rather than compared.
    /// </remarks>
    public const int IdentitySchemeVersion = 3;

    /// <summary>Flash-attention left to llama.cpp (no <c>-fa</c> flag emitted) — the f16 KV default.</summary>
    public const string FlashAttentionAuto = "auto";

    /// <summary>Flash-attention pinned on, which explicit/quantized KV cache types require.</summary>
    public const string FlashAttentionOn = "on";

    /// <summary>
    ///     The canonical serializer behind <see cref="ComputeIdentity" />. Every member is written, including nulls, so
    ///     adding a value to a previously-unset field always changes the identity.
    /// </summary>
    private static readonly JsonSerializerOptions CanonicalOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    /// <summary>
    ///     Projects the launch shape of one spawn. Pure: the same inputs always produce the same projection, which is
    ///     what lets a caller compute the intended shape ahead of the spawn and compare it to what the spawn recorded.
    /// </summary>
    /// <param name="variant">The llama.cpp build the spawn runs on — a CPU build emits no GPU placement or KV args.</param>
    /// <param name="resolved">The spawn's explore/replay launch arguments.</param>
    /// <param name="plan">
    ///     The launch-policy plan layered on top, or <see langword="null" /> for a spawn built with no policy.
    /// </param>
    /// <param name="role">The serving role, which decides the pooling/jinja/batch flags.</param>
    /// <param name="chatCacheReuse">The chat <c>--cache-reuse</c> window; 0 emits no flag.</param>
    /// <param name="chatCacheRamMiB">The chat host prompt-cache budget in MiB.</param>
    /// <param name="embeddingPooling">The <see cref="EmbeddingModelProfile.Pooling" /> of the model; required for the embedding role, ignored otherwise.</param>
    public static LlamaServerLaunchProjection From(GpuVariant variant,
        ResolvedLaunchArguments resolved,
        LlamaServerLaunchPlan? plan,
        ModelRole role = ModelRole.Chat,
        int chatCacheReuse = 0,
        int chatCacheRamMiB = 0,
        string? embeddingPooling = null)
    {
        ArgumentNullException.ThrowIfNull(resolved);
        if (role == ModelRole.Embedding && string.IsNullOrWhiteSpace(embeddingPooling))
        {
            throw new ArgumentException("An embedding launch needs the model's profile pooling.", nameof(embeddingPooling));
        }

        var isGpu = variant != GpuVariant.Cpu;
        var isGpuExplore = isGpu && resolved.ExploreMode;
        var isGpuReplay = isGpu && !resolved.ExploreMode;

        // A GPU replay pins its own -c verbatim; every other mode takes the policy context (and emits none without one).
        var contextTokens = isGpuReplay ? resolved.CtxSize : plan?.RequestedContextTokens;

        // The optimized policy vector (explore) and a frozen profile's own types (replay) are the two independent
        // sources of an explicit KV cache type; both imply the fused flash-attention path.
        string? kvCacheTypeK = null;
        string? kvCacheTypeV = null;
        if (isGpuExplore && plan is { UseKvCacheQuantization: true } quantizedPlan && !string.IsNullOrWhiteSpace(quantizedPlan.KvCacheType))
        {
            kvCacheTypeK = quantizedPlan.KvCacheType;
            kvCacheTypeV = quantizedPlan.KvCacheType;
        }
        else if (isGpuReplay && !string.IsNullOrWhiteSpace(resolved.KvTypeK) && !string.IsNullOrWhiteSpace(resolved.KvTypeV))
        {
            kvCacheTypeK = resolved.KvTypeK;
            kvCacheTypeV = resolved.KvTypeV;
        }

        // A pooled role sizes -b/-ub to whichever context this spawn actually emits, so anything that fits the
        // advertised window survives one physical micro-batch.
        var isPooledRole = role is ModelRole.Embedding or ModelRole.Reranker or ModelRole.Decision;
        var pooledBatch = plan?.RequestedContextTokens ?? resolved.CtxSize;
        int? batchSize = isPooledRole && pooledBatch > 0 ? pooledBatch : null;

        var isChat = role == ModelRole.Chat;

        // Chat runs the admitted slot count; a policy-free spawn (replay profiling, smoke load, evaluation) admitted none, so it runs one.
        // With two, the pool grows by the background headroom and each slot stays capped at the window the policy chose.
        var parallel = isChat ? plan?.ChatSlots ?? 1 : 1;
        var slotContextTokens = parallel > 1 ? contextTokens : null;
        if (slotContextTokens is { } window)
        {
            contextTokens = checked(window + LlamaServerChatSlots.BackgroundHeadroomTokens);
        }

        return new LlamaServerLaunchProjection
        {
            AutoFit = isGpuExplore,
            Metrics = isGpu,
            ContextTokens = contextTokens,
            GpuLayers = isGpuReplay ? resolved.NGpuLayers : null,
            TensorSplit = isGpuReplay ? NullIfBlank(resolved.TensorSplit) : null,
            OverrideTensor = isGpuReplay ? NullIfBlank(resolved.OverrideTensor) : null,
            CpuMoe = isGpuExplore && plan?.CpuMoe == true,
            MoeCacheMiB = isChat && isGpuExplore && plan?.CpuMoe == true ? plan.Value.MoeCacheMiB : null,
            KvCacheTypeK = kvCacheTypeK,
            KvCacheTypeV = kvCacheTypeV,
            FlashAttentionMode = kvCacheTypeK is null ? FlashAttentionAuto : FlashAttentionOn,
            Threads = plan?.CpuThreads,
            ThreadsBatch = plan?.CpuThreadsBatch,
            BatchSize = batchSize,
            UbatchSize = batchSize,
            Parallel = parallel,
            SlotContextTokens = slotContextTokens,
            CacheReuse = isChat && chatCacheReuse > 0 ? chatCacheReuse : null,
            CacheRamMiB = isChat ? chatCacheRamMiB : 0,
            Jinja = isChat,
            Pooling = role switch
            {
                ModelRole.Embedding => embeddingPooling,
                ModelRole.Reranker => "rank",
                _ => null
            },
            FitTargetMiB = isGpuExplore && plan?.FitTargetBytes is { } fitTargetBytes ? checked((int)(fitTargetBytes / (1024 * 1024))) : null
        };
    }

    /// <summary>
    ///     The EFFECTIVE launch shape, read back out of the argument vector the process was actually started with.
    /// </summary>
    /// <remarks>
    ///     <see cref="From" /> describes what a spawn INTENDED before the capability gate ran; the gate can drop
    ///     optional flags a runtime does not advertise, so the intended shape can name a flag the process never
    ///     received. Re-reading the final argv is the only description that is a fact rather than a derivation,
    ///     last-wins for a repeated scalar flag as llama.cpp is. Tolerant and pure: unknown arguments and anything addressable are ignored.
    /// </remarks>
    /// <param name="arguments">The final argument vector handed to the process.</param>
    /// <returns>
    ///     The effective projection, or <see langword="null" /> when the vector could not be parsed, a malformed
    ///     numeric value included, so a caller falls back rather than record a wrong fact.
    /// </returns>
    public static LlamaServerLaunchProjection? FromArgumentsOrNull(IReadOnlyList<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        var projection = new LlamaServerLaunchProjection
        {
            AutoFit = false,
            Metrics = false,
            ContextTokens = null,
            GpuLayers = null,
            TensorSplit = null,
            OverrideTensor = null,
            CpuMoe = false,
            KvCacheTypeK = null,
            KvCacheTypeV = null,
            FlashAttentionMode = FlashAttentionAuto,
            Threads = null,
            ThreadsBatch = null,
            BatchSize = null,
            UbatchSize = null,
            Parallel = 1,
            SlotContextTokens = null,
            CacheReuse = null,
            CacheRamMiB = 0,
            Jinja = false,
            Pooling = null
        };

        var index = 0;
        while (index < arguments.Count)
        {
            var argument = arguments[index];
            index++;
            switch (argument)
            {
                case "--jinja":
                    projection = projection with
                    {
                        Jinja = true
                    };
                    continue;
                case "--metrics":
                    projection = projection with
                    {
                        Metrics = true
                    };
                    continue;
                case "--cpu-moe" or "-cmoe":
                    projection = projection with
                    {
                        CpuMoe = true
                    };
                    continue;
            }

            // Everything below is a value flag. A trailing flag with no value is a vector this method cannot describe.
            if (!IsAllowListedValueOption(argument))
            {
                continue;
            }

            if (index >= arguments.Count)
            {
                return null;
            }

            var value = arguments[index];
            index++;
            if (value.StartsWith('-') && !TryParseInt(value, out _))
            {
                // A value flag followed by another flag is a vector this method cannot describe truthfully.
                return null;
            }

            if (WithValueFlag(projection, argument, value) is not { } next)
            {
                return null;
            }

            projection = next;
        }

        return projection with
        {
            CacheReuse = projection.CacheReuse is > 0 ? projection.CacheReuse : null
        };
    }

    /// <summary>
    ///     <paramref name="projection" /> with one allow-listed value flag applied, or null when its value does not parse. A later spelling of
    ///     the same flag wins, as it does on the llama-server command line.
    /// </summary>
    private static LlamaServerLaunchProjection? WithValueFlag(LlamaServerLaunchProjection projection, string argument, string value) =>
        argument switch
        {
            "--fit" => projection with
            {
                AutoFit = string.Equals(value, "on", StringComparison.Ordinal)
            },
            LlamaServerManagedFlags.MoeCache => TryParseInt(value, out var cacheMiB)
                ? projection with
                {
                    MoeCacheMiB = cacheMiB
                }
                : null,
            "--fit-target" or "-fitt" => TryParseInt(value, out var fitTargetMiB)
                ? projection with
                {
                    FitTargetMiB = fitTargetMiB
                }
                : null,
            "-c" or "--ctx-size" => TryParseInt(value, out var contextTokens)
                ? projection with
                {
                    ContextTokens = contextTokens
                }
                : null,
            "-ngl" or "--n-gpu-layers" => TryParseInt(value, out var gpuLayers)
                ? projection with
                {
                    GpuLayers = gpuLayers
                }
                : null,
            "-ts" or "--tensor-split" => projection with
            {
                TensorSplit = NullIfBlank(value)
            },
            "-ot" or "--override-tensor" => projection with
            {
                OverrideTensor = NullIfBlank(value)
            },
            "-ctk" or "--cache-type-k" => projection with
            {
                KvCacheTypeK = NullIfBlank(value)
            },
            "-ctv" or "--cache-type-v" => projection with
            {
                KvCacheTypeV = NullIfBlank(value)
            },
            "-fa" or "--flash-attn" => projection with
            {
                FlashAttentionMode = NullIfBlank(value) ?? FlashAttentionAuto
            },
            "-t" or "--threads" => TryParseInt(value, out var threads)
                ? projection with
                {
                    Threads = threads
                }
                : null,
            "-tb" or "--threads-batch" => TryParseInt(value, out var threadsBatch)
                ? projection with
                {
                    ThreadsBatch = threadsBatch
                }
                : null,
            "-b" or "--batch-size" => TryParseInt(value, out var batchSize)
                ? projection with
                {
                    BatchSize = batchSize
                }
                : null,
            "-ub" or "--ubatch-size" => TryParseInt(value, out var ubatchSize)
                ? projection with
                {
                    UbatchSize = ubatchSize
                }
                : null,
            "--parallel" or "-np" => TryParseInt(value, out var parallel) && parallel is { } slots
                ? projection with
                {
                    Parallel = slots
                }
                : null,
            "--kv-unified-per-slot" => TryParseInt(value, out var slotContext)
                ? projection with
                {
                    SlotContextTokens = slotContext
                }
                : null,
            "--cache-reuse" => TryParseInt(value, out var cacheReuse)
                ? projection with
                {
                    CacheReuse = cacheReuse
                }
                : null,
            "--cache-ram" => TryParseInt(value, out var cacheRam) && cacheRam is { } cacheRamMiB
                ? projection with
                {
                    CacheRamMiB = cacheRamMiB
                }
                : null,
            "--pooling" => projection with
            {
                Pooling = NullIfBlank(value)
            },
            _ => projection
        };

    /// <summary>
    ///     The deterministic identity of this launch shape: lowercase SHA-256 hex over the canonical JSON above. Two
    ///     projections with equal values always hash equally; any differing field produces a different hash.
    /// </summary>
    /// <remarks>
    ///     The type's PROPERTY ORDER is the serialization order this hashes, so reordering, renaming, adding or
    ///     removing a member changes every identity this type has ever produced. The identity pin test in
    ///     <c>LlamaServerLaunchProjectionTests</c> fails loudly when that happens.
    /// </remarks>
    public string ComputeIdentity()
    {
        var canonical = JsonSerializer.Serialize(this, CanonicalOptions);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    private static string? NullIfBlank(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    /// <summary>The value-taking flags <see cref="FromArgumentsOrNull" /> reads; every other argument is ignored.</summary>
    private static bool IsAllowListedValueOption(string argument) =>
        argument switch
        {
            LlamaServerManagedFlags.MoeCache or "--fit" or "--fit-target" or "-fitt" or "-c" or "--ctx-size" or "-ngl" or "--n-gpu-layers" or "-ts" or "--tensor-split"
                or "-ot" or "--override-tensor" or "-ctk" or "--cache-type-k" or "-ctv" or "--cache-type-v"
                or "-fa" or "--flash-attn" or "-t" or "--threads" or "-tb" or "--threads-batch"
                or "-b" or "--batch-size" or "-ub" or "--ubatch-size" or "--parallel" or "-np"
                or "--kv-unified-per-slot" or "--cache-reuse" or "--cache-ram" or "--pooling" => true,
            _ => false
        };

    private static bool TryParseInt(string value, [NotNullWhen(true)] out int? parsed)
    {
        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result))
        {
            parsed = result;
            return true;
        }

        parsed = null;
        return false;
    }
}
