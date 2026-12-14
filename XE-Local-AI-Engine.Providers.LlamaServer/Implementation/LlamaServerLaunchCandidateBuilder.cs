namespace XE_Local_AI_Engine.Providers.LlamaServer.Implementation;

using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;

/// <summary>Builds the ordered primary and safe-fallback launch candidates for one process spawn.</summary>
internal sealed class LlamaServerLaunchCandidateBuilder
{
    private readonly IProcessContextAllocationResolver _allocationResolver;
    private readonly ILlamaServerLaunchPolicy _launchPolicy;

    public LlamaServerLaunchCandidateBuilder(IProcessContextAllocationResolver allocationResolver,
        ILlamaServerLaunchPolicy launchPolicy)
    {
        _allocationResolver = allocationResolver;
        _launchPolicy = launchPolicy;
    }

    public async Task<LlamaServerLaunchPlanSet> BuildAsync(LlamaServerProcessSupervisor.ProcessKey key,
        GpuVariant variant,
        ResolvedLaunchArguments resolved,
        bool applyLaunchPolicy,
        ProcessContextAllocation? admittedAllocation,
        ProcessLaunchAdmission? booking,
        Func<string, LlamaRuntimeException> reject,
        CancellationToken ct)
    {
        if (!applyLaunchPolicy)
        {
            if (booking?.Allocation.MoeCacheMiB is > 0)
            {
                throw reject("A transient expert cache cannot be replayed without its launch policy.");
            }

            LlamaServerLaunchPlan? cpuReplayPlan = variant == GpuVariant.Cpu && !resolved.ExploreMode
                ? _launchPolicy.ResolveCpuReplayPlan(resolved)
                : null;
            return new LlamaServerLaunchPlanSet
            {
                Allocation = null,
                Candidates =
                [
                    new LlamaServerLaunchCandidate
                    {
                        Resolved = resolved,
                        Plan = cpuReplayPlan,
                        AttemptKind = LlamaServerLoadAttemptKind.Primary
                    }
                ]
            };
        }

        ProcessContextAllocation allocation;
        if (admittedAllocation is null)
        {
            allocation = await _allocationResolver.ResolveAsync(key.ModelName, key.Role, variant, resolved, ct).ConfigureAwait(false)
                         ?? throw reject("The requested model's process context could not be allocated.");

            // A ticket issued for another variant: the allocation checked against its booking is the one launched, never a second resolve.
            if (booking is not null && !LlamaServerAdmittedBooking.Fits(allocation, booking.Allocation))
            {
                throw reject(
                    $"The local model launch was admitted for the {booking.Variant} runtime, but the {variant} runtime is served and needs more memory than that admission booked. Align the runtime selection and try again.");
            }
        }
        else if (admittedAllocation.Source == ProcessContextAllocationSource.HardwareTier)
        {
            if (!_allocationResolver.TryGetEffectiveCommittedAllocation(admittedAllocation, out allocation)
                || !string.Equals(allocation.CacheKey, admittedAllocation.CacheKey, StringComparison.Ordinal)
                || !string.Equals(allocation.ContentIdentity, admittedAllocation.ContentIdentity, StringComparison.Ordinal)
                || !LlamaServerAdmittedBooking.Fits(allocation, admittedAllocation))
            {
                throw reject("The admitted local model context allocation is no longer valid.");
            }
        }
        else
        {
            allocation = admittedAllocation;
        }

        var plan = await _launchPolicy.ResolveAsync(key.Role, variant, resolved, allocation, ct).ConfigureAwait(false);

        // INVARIANT: the only optimization a safe candidate may drop is KV-cache quantization. Expert offload is carried through untouched (dropping it would
        // launch the over-subscription the capability gate refuses), so a plan carrying only that gets no retry — which is what keeps fallback attribution sound.
        if (plan.UseKvCacheQuantization)
        {
            return new LlamaServerLaunchPlanSet
            {
                Allocation = allocation,
                Candidates =
                [
                    new LlamaServerLaunchCandidate
                    {
                        Resolved = resolved,
                        Plan = plan,
                        AttemptKind = LlamaServerLoadAttemptKind.Primary
                    },
                    new LlamaServerLaunchCandidate
                    {
                        Resolved = resolved,
                        Plan = plan.WithoutKvCacheQuantization(),
                        AttemptKind = LlamaServerLoadAttemptKind.SafeRetry
                    }
                ]
            };
        }

        if (variant != GpuVariant.Cpu && !resolved.ExploreMode && !string.IsNullOrWhiteSpace(resolved.KvTypeK))
        {
            return new LlamaServerLaunchPlanSet
            {
                Allocation = allocation,
                Candidates =
                [
                    new LlamaServerLaunchCandidate
                    {
                        Resolved = resolved,
                        Plan = plan,
                        AttemptKind = LlamaServerLoadAttemptKind.Primary
                    },
                    new LlamaServerLaunchCandidate
                    {
                        Resolved = resolved.WithoutKvCacheQuantization(),
                        Plan = plan,
                        AttemptKind = LlamaServerLoadAttemptKind.SafeRetry
                    }
                ]
            };
        }

        return new LlamaServerLaunchPlanSet
        {
            Allocation = allocation,
            Candidates =
            [
                new LlamaServerLaunchCandidate
                {
                    Resolved = resolved,
                    Plan = plan,
                    AttemptKind = LlamaServerLoadAttemptKind.Primary
                }
            ]
        };
    }
}
