namespace XE_Local_AI_Engine.Client.Services.Capacity.Implementation;

using XE_Local_AI_Engine.Client.Services.ModelFit.Fit;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Providers.LlamaServer.Options;

public sealed partial class ProcessContextAllocationResolver
{
    public bool TryPlaceWithinLiveBudget(ProcessContextAllocation current, LiveBudget live, PlacementStage stage, out ProcessContextAllocation placed)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(live);
        placed = current;
        if (current.Source != ProcessContextAllocationSource.HardwareTier
            || current.IsTransient
            || !_hardwareAllocationContexts.TryGetValue(current.CacheKey, out var context)
            || context.Role != ModelRole.Chat
            || !string.Equals(current.ContentIdentity, context.ContentIdentity, StringComparison.Ordinal)
            || !BuildEstimationContext(context.Variant, context.Profile, context.ProcessGpuBudget).UseGpu)
        {
            return false;
        }

        var liveGpuBudget = live.GlobalFreeGpuBytes - live.ReservedGpuBytes;
        if (liveGpuBudget <= 0)
        {
            return false;
        }

        if (stage == PlacementStage.BeforeLadder)
        {
            if (current.Placement == ProcessPlacementMode.ExpertOffload && TryCacheExperts(current, context, live, liveGpuBudget, out placed))
            {
                return true;
            }

            if (!TryPlaceExpertOffload(current, context, liveGpuBudget, out var offload))
            {
                return false;
            }

            if (!TryCacheExperts(offload, context, live, liveGpuBudget, out placed))
            {
                placed = offload;
            }

            return true;
        }

        return TryCacheExperts(current, context, live, liveGpuBudget, out placed)
               || TryPlaceLiveShareHybrid(current, context, live, liveGpuBudget, out placed);
    }

    private IEnumerable<int> LiveWindows(ProcessContextAllocation current, HardwareAllocationContext context)
    {
        var ceiling = _adjustedAllocations.TryGetValue(current.CacheKey, out var adjusted)
            ? Math.Min(current.ProcessContextTokens, adjusted.ProcessContextTokens)
            : current.ProcessContextTokens;
        foreach (var tier in LlamaServerLaunchPolicyOptions.ChatContextTiers)
        {
            var window = CapAndAlign(tier, context.TrainCeiling);
            if (window <= ceiling)
            {
                yield return window;
            }
        }
    }

    private bool TryCacheExperts(ProcessContextAllocation current, HardwareAllocationContext context, LiveBudget live,
        long liveGpuBudget, out ProcessContextAllocation placed)
    {
        placed = current;
        if (context.Facts.ExpertWeightBytes is not > 0 || context.Profile.GpuProbeIndeterminate
                                                       || !(OperatingSystem.IsWindows() || OperatingSystem.IsLinux()))
        {
            return false;
        }

        var budget = Math.Min(context.ProcessGpuBudget ?? 0, liveGpuBudget);
        var estimation = BuildEstimationContext(context.Variant, context.Profile, budget);
        var ram = UsableRamBudget(live.AvailableRamBytes - live.ReservedRamBytes) - live.ChatCacheRamBytes;
        foreach (var window in LiveWindows(current, context))
        {
            var split = EstimateExpertOffload(context.Facts, window, estimation.Profile, kvCacheQuant: null);
            if (MemoryFitEstimator.ExpertCacheBudget(context.Facts, split.GpuBytes ?? long.MaxValue, estimation.GpuBudget, ram) is not { } cache)
            {
                continue;
            }

            var requiresMapping = context.Facts.FileSizeBytes > ram;
            var hostBytes = requiresMapping ? cache.RamBytes : context.Facts.FileSizeBytes;
            placed = current with
            {
                ProcessContextTokens = window,
                Placement = ProcessPlacementMode.ExpertOffload,
                ChatSlots = 1,
                Footprint = new ResourceFootprint(cache.GpuBytes, hostBytes + live.ChatCacheRamBytes),
                MoeCacheMiB = cache.CacheMiB,
                RequiresMappedExperts = requiresMapping,
                GpuPlacementBudgetBytes = budget,
                IsTransient = true
            };
            return true;
        }

        return false;
    }

    /// <summary>The tier walk at the live GPU budget, kept only when it lands on expert offload; a resident answer is left to the ladder.</summary>
    private bool TryPlaceExpertOffload(ProcessContextAllocation current, HardwareAllocationContext context, long liveGpuBudget, out ProcessContextAllocation placed)
    {
        placed = current;
        if (context.Facts.ExpertCount is not > 0)
        {
            return false;
        }

        var walked = WalkTiers(current.CacheKey, context with
        {
            ProcessGpuBudget = liveGpuBudget
        }, ProcessContextAllocationSource.HardwareTier);
        if (walked.Placement != ProcessPlacementMode.ExpertOffload)
        {
            return false;
        }

        placed = walked;
        return true;
    }

    /// <summary>A single-slot allocation at the live GPU share: the largest chat tier at or below the current window and any OOM cap whose RAM fits live RAM.</summary>
    /// <remarks>Windows and WSL only, where the child sees a stable per-process budget rather than live free memory.</remarks>
    private bool TryPlaceLiveShareHybrid(ProcessContextAllocation current,
        HardwareAllocationContext context,
        LiveBudget live,
        long liveGpuBudget,
        out ProcessContextAllocation placed)
    {
        placed = current;
        if (!_liveShareHybridEnabled || UsableGpuBudget(liveGpuBudget) <= LlamaServerLaunchPolicyOptions.MinimumGpuReserveBytes)
        {
            return false;
        }

        var liveContext = context with
        {
            ProcessGpuBudget = liveGpuBudget
        };
        var freeRam = live.AvailableRamBytes - live.ReservedRamBytes;
        foreach (var window in LiveWindows(current, context))
        {
            var candidate = BuildAllocation(current.CacheKey, liveContext, window, chatSlots: 1, ProcessContextAllocationSource.HardwareTier);
            if (candidate.Footprint.RamBytes > freeRam || candidate.Footprint.GpuBytes > liveGpuBudget)
            {
                continue;
            }

            placed = candidate.Placement == ProcessPlacementMode.Hybrid
                ? candidate with
                {
                    FitTargetBytes = Math.Max(MinimumFitTargetBytes,
                        Math.Max(context.ProcessGpuBudget ?? 0, live.GlobalFreeGpuBytes) - candidate.Footprint.GpuBytes)
                }
                : candidate;
            return true;
        }

        return false;
    }
}
