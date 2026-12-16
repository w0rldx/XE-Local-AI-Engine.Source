namespace XE_Local_AI_Engine.Providers.LlamaServer.Implementation;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Providers.LlamaServer.Options;

/// <summary>
///     Default <see cref="ILlamaServerLaunchPolicy" />: turns <see cref="LlamaServerLaunchPolicyOptions" /> plus the
///     recorded safe-fallback state into a concrete <see cref="LlamaServerLaunchPlan" /> for one spawn.
/// </summary>
internal sealed class LlamaServerLaunchPolicy : ILlamaServerLaunchPolicy
{
    private readonly ILlamaServerLaunchFallbackStore _fallbackStore;
    private readonly ILogger<LlamaServerLaunchPolicy> _logger;
    private readonly LlamaServerLaunchPolicyOptions _options;

    public LlamaServerLaunchPolicy(LlamaServerLaunchPolicyOptions options,
        ILlamaServerLaunchFallbackStore fallbackStore,
        ILogger<LlamaServerLaunchPolicy>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _options.Validate();
        ArgumentNullException.ThrowIfNull(fallbackStore);
        _fallbackStore = fallbackStore;
        _logger = logger ?? NullLogger<LlamaServerLaunchPolicy>.Instance;
    }

    /// <inheritdoc />
    public async Task<LlamaServerLaunchPlan> ResolveAsync(ModelRole role,
        GpuVariant variant,
        ResolvedLaunchArguments resolved,
        ProcessContextAllocation allocation,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(resolved);
        ArgumentNullException.ThrowIfNull(allocation);

        var threads = ResolveCpuThreads(variant, resolved);
        var fallbackSlots = allocation.RequiresQuantizedSwarmPool ? LlamaServerChatSlots.Count : allocation.ChatSlots;

        // A CPU build never replays a frozen GPU profile, whose -ngl/-ts/-ot/-ctk are GPU-specific, so a CPU spawn always gets the
        // deterministic policy context plus the CPU thread policy, whether or not a profile exists.
        if (variant == GpuVariant.Cpu)
        {
            return new LlamaServerLaunchPlan(allocation.ProcessContextTokens,
                UseKvCacheQuantization: false,
                _options.KvCacheType,
                threads.Threads,
                threads.ThreadsBatch,
                ChatSlots: fallbackSlots);
        }

        // GPU: a frozen-profile replay pins its own -c / KV / FA verbatim (highest precedence), so the policy leaves the
        // context and KV to the replay args; threads come only from a per-model value.
        if (!resolved.ExploreMode)
        {
            return new LlamaServerLaunchPlan(RequestedContextTokens: null,
                UseKvCacheQuantization: false,
                _options.KvCacheType,
                threads.Threads,
                threads.ThreadsBatch,
                ChatSlots: fallbackSlots);
        }

        // GPU explore: the shared allocation's context plus the KV-cache quantization + flash attention optimization,
        // unless this backend already had the optimized config recorded as unable to reach readiness.
        var useKvQuant = await ResolveExploreKvCacheTypeAsync(variant, ct).ConfigureAwait(false) is not null;

        // --cpu-moe is emitted from the ADMITTED placement, never from an architecture name: only MoeFitVerdict.FitsWithExpertOffload produces ExpertOffload, and that
        // needs a positive expert_count in the GGUF header. The flag makes the placement the ledger already booked true — see LlamaServerLaunchPlan.CpuMoe.
        return new LlamaServerLaunchPlan(allocation.ProcessContextTokens,
            useKvQuant,
            _options.KvCacheType,
            threads.Threads,
            threads.ThreadsBatch,
            allocation.Placement == ProcessPlacementMode.ExpertOffload,
            ChatSlots: useKvQuant && _options.KvCacheType is LlamaServerKvCacheTypes.Q8_0 or LlamaServerKvCacheTypes.Q4_0
                ? allocation.ChatSlots
                : fallbackSlots)
        {
            FitTargetBytes = allocation.FitTargetBytes,
            MoeCacheMiB = allocation.MoeCacheMiB
        };
    }

    /// <inheritdoc />
    public LlamaServerLaunchPlan ResolveCpuReplayPlan(ResolvedLaunchArguments resolved)
    {
        ArgumentNullException.ThrowIfNull(resolved);

        var threads = ResolveCpuThreads(GpuVariant.Cpu, resolved);

        // Explore mode pins no context of its own, so there is nothing to carry over; a replay's frozen -c is the only
        // context a policy-free CPU spawn can honor.
        var requestedContextTokens = resolved.ExploreMode || resolved.CtxSize <= 0
            ? (int?)null
            : resolved.CtxSize;

        // Policy-free, so nothing admitted a background slot: one chat slot, like every other policy-free spawn.
        return new LlamaServerLaunchPlan(requestedContextTokens,
            UseKvCacheQuantization: false,
            _options.KvCacheType,
            threads.Threads,
            threads.ThreadsBatch,
            ChatSlots: 1);
    }

    /// <inheritdoc />
    public async Task<string?> ResolveExploreKvCacheTypeAsync(GpuVariant variant, CancellationToken ct)
    {
        return _options.EnableGpuKvCacheQuantization
               && !await _fallbackStore.IsOptimizedConfigDisabledAsync(variant, _options.KvCacheType, ct).ConfigureAwait(false)
            ? _options.KvCacheType
            : null;
    }

    /// <inheritdoc />
    public async Task RecordOptimizedConfigFailedAsync(GpuVariant variant, string kvCacheType, CancellationToken ct)
    {
        _logger.LogWarning(
            "Recording optimized llama-server launch config (KV-cache quant + flash attention) as unsupported for backend {Variant} at KV-cache type {KvCacheType}; future spawns of that pair will use the safe config.",
            variant, kvCacheType);
        try
        {
            await _fallbackStore.DisableOptimizedConfigAsync(variant, kvCacheType, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The verdict is BOOKKEEPING and a lost one costs one failed spawn, as the store's own note prices it. The only caller is a safe retry that has ALREADY reached readiness,
            // so letting an unwritable cache root escape here would tree-kill a serving process — one a concurrent EnsureRunningAsync may hold — to save a cache entry.
            _logger.LogWarning(exception,
                "Could not persist the optimized-config failure for backend {Variant} at KV-cache type {KvCacheType}; the spawn keeps its process and the next spawn will retry the optimized config once.",
                variant,
                kvCacheType);
        }
    }

    /// <summary>Derives (<c>-t</c>, <c>-tb</c>): the per-model values stamped on <paramref name="resolved" /> first, then the CPU policy.</summary>
    private LlamaServerThreadResolution ResolveCpuThreads(GpuVariant variant, ResolvedLaunchArguments resolved)
    {
        return LlamaServerThreadResolution.Resolve(variant, _options, resolved.CpuThreadsOverride, resolved.CpuThreadsBatchOverride);
    }
}
