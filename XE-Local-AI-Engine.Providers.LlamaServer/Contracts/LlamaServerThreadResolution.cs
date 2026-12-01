namespace XE_Local_AI_Engine.Providers.LlamaServer.Contracts;

using XE_Local_AI_Engine.Providers.LlamaServer.Options;

/// <summary>
///     The one llama-server thread resolution (<c>-t</c>, <c>-tb</c>), shared by the launch policy and the launch-policy
///     fingerprint so the two can never disagree.
/// </summary>
/// <remarks>
///     Per value: a per-model value applies on every build, whether or not the CPU thread policy is on, so a stored value
///     is always the emitted one; otherwise a CPU build with the policy on takes the node option, else the heuristic;
///     anything else emits no flag.
/// </remarks>
public sealed class LlamaServerThreadResolution
{
    private LlamaServerThreadResolution()
    {
    }

    /// <summary>Generation threads (<c>-t</c>), or <see langword="null" /> for no flag.</summary>
    public int? Threads { get; private init; }

    /// <summary>Prompt-batch threads (<c>-tb</c>), or <see langword="null" /> for no flag.</summary>
    public int? ThreadsBatch { get; private init; }

    /// <summary>Resolves both thread counts for a spawn on <paramref name="variant" />.</summary>
    public static LlamaServerThreadResolution Resolve(GpuVariant variant,
        LlamaServerLaunchPolicyOptions options,
        int? threads,
        int? threadsBatch)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (variant != GpuVariant.Cpu || !options.EnableCpuThreadPolicy)
        {
            return new LlamaServerThreadResolution
            {
                Threads = threads,
                ThreadsBatch = threadsBatch
            };
        }

        // Environment.ProcessorCount is the LOGICAL core count; estimate physical cores by halving it when SMT is
        // assumed (the common x86 desktop case). Only a heuristic — the explicit overrides win for atypical topologies.
        var logical = Environment.ProcessorCount;
        var physical = options.AssumeSimultaneousMultithreading && logical >= 2 ? logical / 2 : logical;
        physical = Math.Max(physical, 1);

        // Generation threads: physical minus a small host reserve (floor 1) so inference does not starve the host/app.
        // Prompt-batch threads: the full physical estimate (prompt processing parallelizes well).
        var nodeThreads = options.CpuThreadCount is { } explicitThreads && explicitThreads > 0
            ? explicitThreads
            : Math.Max(physical - options.CpuThreadReserve, 1);
        var nodeThreadsBatch = options.CpuThreadsBatchCount is { } explicitBatch && explicitBatch > 0
            ? explicitBatch
            : physical;

        return new LlamaServerThreadResolution
        {
            Threads = threads ?? nodeThreads,
            ThreadsBatch = threadsBatch ?? nodeThreadsBatch
        };
    }
}
