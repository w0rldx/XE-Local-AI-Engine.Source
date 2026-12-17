namespace XE_Local_AI_Engine.Tests.Capacity;

using NSubstitute;
using XE_Local_AI_Engine.Client.Services.Capacity;
using XE_Local_AI_Engine.Client.Services.Capacity.Implementation;
using XE_Local_AI_Engine.Client.Services.ModelFit.Fit;
using XE_Local_AI_Engine.Providers.Abstractions.Capabilities;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Providers.LlamaServer.Implementation;
using XE_Local_AI_Engine.Providers.LlamaServer.Options;
using XE_Local_AI_Engine.Tests.Providers.LlamaServer;
using XE_Local_AI_Engine.Tests.Testing;

[Category(TestCategories.Unit)]
public sealed class ProcessContextAllocationResolverTests
{
    private const long Gb = 1024L * 1024 * 1024;
    private const long Mib = 1024L * 1024;

    // What --cpu-moe installs and llama-fit-params echoes back, and a fitted single-layer expert pin.
    private const string AllExpertsOverride = @"\.ffn_(up|down|gate|gate_up)_(ch|)exps=CPU";
    private const string PartialExpertsOverride = @"blk\.14\.ffn_(up|down|gate)_(ch|)exps=CPU";
    private const string Model = "repo/model:Q4_K_M";

    // What the process VRAM probe returned on the measured RTX 5090 host, and that host's RAM.
    private const long MeasuredProcessBudget = 32_429_309_952;
    private const long RamOfTheMeasuredHost = 50_509_557_760;

    // What every chat allocation books for the background slot's recurrent state and buffers, beyond its headroom KV.
    private const long ChatSlotStateAllowanceBytes = 256L * 1024 * 1024;

    [Test]
    public async Task Resolve_ChatSlotAllowanceCannotWrapAnOversizedReservation()
    {
        var resolver = BuildResolver(Profile(32 * Gb, vram: 0, vramKnown: false), facts: Facts(fileSizeBytes: long.MaxValue, paramCount: null));

        var allocation = await ResolveChatAsync(resolver);

        AssertEx.Equal(ProcessPlacementMode.Cpu, allocation.Placement);
        AssertEx.Equal(long.MaxValue, allocation.Footprint.RamBytes);
    }

    [Test]
    public async Task Resolve_CpuOrPhantomVram_UsesCpuRamOnly()
    {
        var resolver = BuildResolver(Profile(32 * Gb, vram: 32 * Gb, vramKnown: false));

        var allocation = AssertEx.NotNull(await resolver.ResolveAsync(Model,
            ModelRole.Chat,
            GpuVariant.Cuda,
            ResolvedLaunchArguments.Explore(),
            CancellationToken.None));

        AssertEx.Equal(ProcessPlacementMode.Cpu, allocation.Placement);
        AssertEx.Equal(expected: 0, allocation.Footprint.GpuBytes);
        AssertEx.True(allocation.Footprint.RamBytes > 0);
    }

    [Test]
    [Arguments(8)]
    [Arguments(16)]
    [Arguments(32)]
    public async Task Resolve_SyntheticGpuBudget_SelectsDeclaredChatTier(int vramGb)
    {
        var resolver = BuildResolver(Profile(64 * Gb, vramGb * Gb, vramKnown: true), processBudget: vramGb * Gb);

        var allocation = AssertEx.NotNull(await resolver.ResolveAsync(Model,
            ModelRole.Chat,
            GpuVariant.Cuda,
            ResolvedLaunchArguments.Explore(),
            CancellationToken.None));

        AssertEx.Contains(LlamaServerLaunchPolicyOptions.ChatContextTiers, tier => tier == allocation.ProcessContextTokens);
        AssertEx.Equal(ProcessContextAllocationSource.HardwareTier, allocation.Source);
        AssertEx.True(allocation.Footprint.GpuBytes > 0);
        AssertEx.Equal(allocation.Placement == ProcessPlacementMode.GpuResident,
            allocation.Footprint.RamBytes == 0,
            "only placements with CPU-resident model data reserve RAM; a fully GPU-resident mmap does not.");
    }

    [Test]
    public async Task Resolve_NoTierFits_FloorsChatAtTheDefaultConversationWindow()
    {
        // 16 GiB VRAM / 32 GiB RAM (the target desktop) with a dense 70B at Q4_K_M. Usable budgets are 15.20 GiB GPU and
        // 27.20 GiB RAM, but the weights alone are 36.67 GiB — so the RAM side overflows at EVERY tier and the walk
        // exhausts. Dropping to 2048 there is the worst possible answer: the weights term that overflowed does not
        // shrink with the window (2048 saves 2.1 GiB of KV against a 9.5 GiB shortfall), while the reserved output floor
        // then claims half the window and the agent scaffold alone overflows the always-keep set, so every send fails
        // with a context-budget error. llama.cpp splits the layers and launches regardless, so the window must not
        // collapse with the weights.
        var resolver = BuildResolver(Profile(32 * Gb, 16 * Gb, vramKnown: true),
            processBudget: 16 * Gb,
            facts: SeventyBillionParameterFacts());

        var allocation = AssertEx.NotNull(await resolver.ResolveAsync(Model,
            ModelRole.Chat,
            GpuVariant.Cuda,
            ResolvedLaunchArguments.Explore(),
            CancellationToken.None));

        AssertEx.Equal(expected: 8192, allocation.ProcessContextTokens);
        AssertEx.Equal(ProcessContextAllocationSource.HardwareTier, allocation.Source);
        AssertEx.Equal(ProcessPlacementMode.Hybrid, allocation.Placement);
    }

    [Test]
    public async Task Resolve_NoTierFits_StillDegradesBelowTheFloor_WhenEvenTheKvCacheDoesNotFit()
    {
        // The floor is a floor, not a guarantee. A 3 GiB CPU-only host leaves 1.0 GiB usable; an 8B Q4_K_M needs 4.19 GiB
        // of weights, so nothing fits. The 8192-token KV cache alone costs 1.12 GiB — over budget — so the fallback keeps
        // walking down and lands on 4096 (0.56 GiB) rather than blindly allocating a window the host cannot hold.
        var resolver = BuildResolver(Profile(3 * Gb, vram: 0, vramKnown: false));

        var allocation = AssertEx.NotNull(await resolver.ResolveAsync(Model,
            ModelRole.Chat,
            GpuVariant.Cpu,
            ResolvedLaunchArguments.Explore(),
            CancellationToken.None));

        AssertEx.Equal(expected: 4096, allocation.ProcessContextTokens);
        AssertEx.Equal(ProcessPlacementMode.Cpu, allocation.Placement);
    }

    [Test]
    public async Task Resolve_NoTierFits_LeavesAuxiliaryRolesAtTheirConfiguredWindow()
    {
        // Embedding/reranker carry a single configured window rather than a tier ladder, and their requests are single
        // short forward passes — the chat floor must not inflate them.
        var resolver = BuildResolver(Profile(32 * Gb, 16 * Gb, vramKnown: true),
            processBudget: 16 * Gb,
            facts: SeventyBillionParameterFacts());

        var allocation = AssertEx.NotNull(await resolver.ResolveAsync(Model,
            ModelRole.Embedding,
            GpuVariant.Cuda,
            ResolvedLaunchArguments.Explore(),
            CancellationToken.None));

        AssertEx.Equal(expected: 2048, allocation.ProcessContextTokens);
    }

    [Test]
    public async Task Resolve_TrainCeilingSubtractsMarginAndAligns()
    {
        var resolver = BuildResolver(Profile(64 * Gb, 32 * Gb, vramKnown: true),
            processBudget: 32 * Gb,
            facts: Facts(contextLength: 10000));

        var allocation = AssertEx.NotNull(await resolver.ResolveAsync(Model,
            ModelRole.Chat,
            GpuVariant.Cuda,
            ResolvedLaunchArguments.Explore(),
            CancellationToken.None));

        AssertEx.Equal(expected: 9728, allocation.ProcessContextTokens);
        AssertEx.Equal(expected: 9744, allocation.ModelTrainContextTokens);
    }

    [Test]
    [Arguments(ModelRole.Embedding, 3072)]
    [Arguments(ModelRole.Reranker, 1536)]
    public async Task Resolve_AuxiliaryRoleUsesConfiguredContextTokens(ModelRole role, int expectedContextTokens)
    {
        var resolver = BuildResolver(Profile(64 * Gb, 32 * Gb, vramKnown: true),
            processBudget: 32 * Gb,
            options: new LlamaServerLaunchPolicyOptions
            {
                EmbeddingContextTokens = 3072,
                RerankerContextTokens = 1536
            });

        var allocation = AssertEx.NotNull(await resolver.ResolveAsync(Model,
            role,
            GpuVariant.Cuda,
            ResolvedLaunchArguments.Explore(),
            CancellationToken.None));

        AssertEx.Equal(expectedContextTokens, allocation.ProcessContextTokens);
    }

    [Test]
    public async Task Resolve_TrainCeilingUsesConfiguredSafetyMargin()
    {
        var resolver = BuildResolver(Profile(64 * Gb, 32 * Gb, vramKnown: true),
            processBudget: 32 * Gb,
            facts: Facts(contextLength: 10000),
            options: new LlamaServerLaunchPolicyOptions
            {
                ContextSafetyMarginTokens = 512
            });

        var allocation = AssertEx.NotNull(await resolver.ResolveAsync(Model,
            ModelRole.Chat,
            GpuVariant.Cuda,
            ResolvedLaunchArguments.Explore(),
            CancellationToken.None));

        AssertEx.Equal(expected: 9472, allocation.ProcessContextTokens);
        AssertEx.Equal(expected: 9488, allocation.ModelTrainContextTokens);
    }

    [Test]
    public async Task Resolve_AuxiliaryRoleContextPolicyChangesCacheIdentity()
    {
        var baseline = AssertEx.NotNull(await BuildResolver(Profile(64 * Gb, 32 * Gb, vramKnown: true),
                processBudget: 32 * Gb,
                options: new LlamaServerLaunchPolicyOptions
                {
                    EmbeddingContextTokens = 2048
                })
            .ResolveAsync(Model,
                ModelRole.Embedding,
                GpuVariant.Cuda,
                ResolvedLaunchArguments.Explore(),
                CancellationToken.None));
        var changed = AssertEx.NotNull(await BuildResolver(Profile(64 * Gb, 32 * Gb, vramKnown: true),
                processBudget: 32 * Gb,
                options: new LlamaServerLaunchPolicyOptions
                {
                    EmbeddingContextTokens = 4096
                })
            .ResolveAsync(Model,
                ModelRole.Embedding,
                GpuVariant.Cuda,
                ResolvedLaunchArguments.Explore(),
                CancellationToken.None));

        AssertEx.NotEqual(baseline.CacheKey, changed.CacheKey);
    }

    [Test]
    public async Task Resolve_PerLayerKvHeads_ReservesTheSameBytesAsTheEquivalentAttentionStack()
    {
        var profile = Profile(64 * Gb, 32 * Gb, vramKnown: true);
        var hybrid = Facts(blockCount: 24, attentionHeadCountKv: null, totalKvHeads: 48);
        var dense = Facts(blockCount: 6, attentionHeadCountKv: 8);
        var frozen = ResolvedLaunchArguments.Replay(ctxSize: 32768);

        var actual = AssertEx.NotNull(await Resolve(BuildResolver(profile, processBudget: 32 * Gb, facts: hybrid), frozen, "q8_0"));
        var expected = AssertEx.NotNull(await Resolve(BuildResolver(profile, processBudget: 32 * Gb, facts: dense), frozen, "q8_0"));

        AssertEx.Equal(expected.Footprint, actual.Footprint);
    }

    [Test]
    [Arguments(8)]
    [Arguments(12)]
    [Arguments(16)]
    [Arguments(32)]
    public async Task Swarm_CannotTradeBaseWindowPlacementOrUnmeasuredHeadroomForParallelism(int vramGb)
    {
        var budget = vramGb * Gb;
        var profile = Profile(64 * Gb, budget, vramKnown: true);
        var resolver = BuildResolver(profile, processBudget: budget);
        var standard = await ResolveChatAsync(resolver);
        using var demand = new LlamaServerSwarmScope(Model);
        var candidate = await ResolveChatAsync(resolver);
        AssertEx.Equal(standard.ProcessContextTokens, candidate.ProcessContextTokens);
        AssertEx.Equal(standard.Placement, candidate.Placement);
        AssertEx.True(candidate.ChatSlots >= standard.ChatSlots && candidate.ChatSlots <= 4);
        if (candidate.ChatSlots > 2)
        {
            AssertEx.True(candidate.Footprint.GpuBytes + new LlamaServerLaunchPolicyOptions().GpuReserveBytes(budget) <= budget);
        }

        AssertEx.False(CapacityService.HasSwarmHeadroom(profile with
        {
            AvailableVramBytes = null
        }, default, default, new LlamaServerLaunchPolicyOptions()));
        AssertEx.False(CapacityService.HasSwarmHeadroom(profile with
        {
            GpuProbeIndeterminate = true
        }, default, default, new LlamaServerLaunchPolicyOptions()));
        AssertEx.False(CapacityService.HasSwarmHeadroom(profile with
        {
            AvailableRamBytes = 0
        }, default, default, new LlamaServerLaunchPolicyOptions()));
    }

    [Test]
    public async Task Swarm_QuantizedExtrasPreserveFullPrecisionRetryAndLiveReserve()
    {
        const long budget = 32 * Gb;
        var profile = Profile(64 * Gb, budget, vramKnown: true) with
        {
            AvailableVramBytes = 30_000L * 1024 * 1024
        };
        var options = new LlamaServerLaunchPolicyOptions();
        var resolver = BuildResolver(profile, budget, Qwen38DenseFacts(), options);
        var ordinary = await ResolveChatAsync(resolver);
        using var demand = new LlamaServerSwarmScope(Model);
        var wide = await ResolveChatAsync(resolver);
        AssertEx.True(wide.RequiresQuantizedSwarmPool);
        AssertEx.Equal(65536, wide.ProcessContextTokens);
        AssertEx.True(wide.ChatSlots >= 3);
        var shared = wide;
        if (wide.ChatSlots == 4)
        {
            AssertEx.True(resolver.TryDownTierForAdmission(wide, out shared));
        }

        AssertEx.Equal(3, shared.ChatSlots);
        AssertEx.True(shared.Footprint.GpuBytes > ordinary.Footprint.GpuBytes + ChatSlotStateAllowanceBytes);
        AssertEx.True(CapacityService.HasSwarmHeadroom(profile, default, shared.Footprint, options));
        AssertEx.True(resolver.TryDownTierForAdmission(shared, out var retry));
        AssertEx.Equal(ordinary, retry);
        AssertEx.False(CapacityService.HasSwarmHeadroom(profile, new ResourceFootprint(long.MaxValue, 0), shared.Footprint, options));
        var unknown = await ResolveChatAsync(BuildResolver(profile, budget, Facts(blockCount: null)));
        AssertEx.True(unknown.ChatSlots <= 2);
    }

    [Test]
    public async Task Swarm_ZeroFreeMemoryAtDiscoveryDoesNotLatchOutLaterLiveHeadroom()
    {
        var live = Profile(96 * Gb, 80 * Gb, vramKnown: true);
        var busy = live with
        {
            AvailableVramBytes = 0,
            AvailableRamBytes = 0
        };
        var resolver = BuildResolver(busy, processBudget: 80 * Gb);
        using var demand = new LlamaServerSwarmScope(Model);

        var allocation = await ResolveChatAsync(resolver);

        AssertEx.Equal(4, allocation.ChatSlots);
        var options = new LlamaServerLaunchPolicyOptions();
        AssertEx.False(CapacityService.HasSwarmHeadroom(busy, default, allocation.Footprint, options));
        AssertEx.True(CapacityService.HasSwarmHeadroom(live, default, allocation.Footprint, options));
    }

    [Test]
    public async Task Swarm_DemandAddsOnlyAffordableSlotsWithoutChangingOtherLaunches()
    {
        var resolver = BuildResolver(Profile(96 * Gb, 80 * Gb, vramKnown: true), processBudget: 80 * Gb);
        var ordinary = await ResolveChatAsync(resolver);
        AssertEx.Equal(2, ordinary.ChatSlots);
        using (var demand = new LlamaServerSwarmScope(Model))
        {
            var wide = await ResolveChatAsync(resolver);
            AssertEx.Equal(4, wide.ChatSlots);
            AssertEx.Equal(ordinary.ProcessContextTokens, wide.ProcessContextTokens);
            AssertEx.Equal(ordinary.Placement, wide.Placement);
            AssertEx.True(wide.Footprint.GpuBytes >= ordinary.Footprint.GpuBytes + 2 * ChatSlotStateAllowanceBytes);
            AssertEx.True(resolver.TryDownTierForAdmission(wide, out var narrower));
            AssertEx.Equal(3, narrower.ChatSlots);
            AssertEx.True(resolver.TryDownTierForAdmission(narrower, out var standard));
            AssertEx.Equal(ordinary, standard);
            AssertEx.True(resolver.TryDownTierAfterOutOfMemory(wide, out var capped));
            AssertEx.Equal(narrower, capped);
            AssertEx.Equal(narrower, await ResolveChatAsync(resolver));
            var frozen = AssertEx.NotNull(await Resolve(resolver, ResolvedLaunchArguments.Replay(ctxSize: 16384), null));
            AssertEx.Equal(1, frozen.ChatSlots);
        }

        AssertEx.Equal(ordinary, await ResolveChatAsync(resolver));
    }

    [Test]
    public async Task Resolve_WithAQuantizedKvType_ReservesStrictlyFewerBytesAtTheSameWindow()
    {
        // A benchmark run frozen at q8_0/q4_0 holds a smaller KV cache than the fp16 figure,
        // and the two quantized sizes are themselves ordered. The window is identical in all three cases: only the KV
        // term moves.
        var resolver = BuildResolver(Profile(64 * Gb, 32 * Gb, vramKnown: true), processBudget: 32 * Gb);
        var frozen = ResolvedLaunchArguments.Replay(ctxSize: 32768);

        var fp16 = AssertEx.NotNull(await Resolve(resolver, frozen, kvCacheType: null));
        var q8 = AssertEx.NotNull(await Resolve(resolver, frozen, "q8_0"));
        var q4 = AssertEx.NotNull(await Resolve(resolver, frozen, "q4_0"));

        AssertEx.True(q8.Footprint.GpuBytes < fp16.Footprint.GpuBytes,
            $"q8_0 must reserve less than fp16 ({q8.Footprint.GpuBytes} vs {fp16.Footprint.GpuBytes}).");
        AssertEx.True(q4.Footprint.GpuBytes < q8.Footprint.GpuBytes,
            $"q4_0 must reserve less than q8_0 ({q4.Footprint.GpuBytes} vs {q8.Footprint.GpuBytes}).");
        AssertEx.Equal(fp16.ProcessContextTokens, q8.ProcessContextTokens);
        AssertEx.Equal(fp16.ProcessContextTokens, q4.ProcessContextTokens);
    }

    [Test]
    [Arguments(null)]
    [Arguments("f16")]
    [Arguments("not-a-cache-type")]
    public async Task Resolve_WithNoOrUnrecognizedKvType_IsTheAllocationEveryOtherCallerAlreadyGot(string? kvCacheType)
    {
        // The default has to stay byte-identical — same allocation AND the same cache entry — or every chat spawn on
        // the host quietly re-resolves against a second key. Anything the estimator cannot read is fp16, conservatively.
        var resolver = BuildResolver(Profile(64 * Gb, 32 * Gb, vramKnown: true), processBudget: 32 * Gb);
        var frozen = ResolvedLaunchArguments.Replay(ctxSize: 32768);

        var baseline = AssertEx.NotNull(await Resolve(resolver, frozen, kvCacheType: null));
        var candidate = AssertEx.NotNull(await Resolve(resolver, frozen, kvCacheType));

        AssertEx.Equal(baseline.CacheKey, candidate.CacheKey);
        AssertEx.Equal(baseline.Footprint, candidate.Footprint);
        AssertEx.Equal(baseline.ProcessContextTokens, candidate.ProcessContextTokens);
    }

    [Test]
    public async Task Resolve_HardwareTierWithAQuantizedKvType_KeepsTheFp16WindowAndOnlyShrinksTheBytes()
    {
        // The guard the whole option rests on: a quantized request may never reserve MORE than fp16. It could, if the
        // tier walk scored against the smaller estimate and so selected a LARGER window — so the tier is still chosen
        // against fp16 and only the resulting allocation is re-sized.
        var resolver = BuildResolver(Profile(64 * Gb, 16 * Gb, vramKnown: true), processBudget: 16 * Gb);

        var fp16 = AssertEx.NotNull(await Resolve(resolver, ResolvedLaunchArguments.Explore(), kvCacheType: null));
        var q4 = AssertEx.NotNull(await Resolve(resolver, ResolvedLaunchArguments.Explore(), "q4_0"));

        AssertEx.Equal(fp16.ProcessContextTokens, q4.ProcessContextTokens);
        AssertEx.True(q4.Footprint.GpuBytes < fp16.Footprint.GpuBytes);
        AssertEx.True(q4.Footprint.RamBytes <= fp16.Footprint.RamBytes);
    }

    [Test]
    public async Task Resolve_ChatRole_ReservesTheBackgroundSlotsHeadroomKvAndStateAllowance()
    {
        // The chat process also holds the background slot: its KV is the window plus the headroom, and its recurrent state and buffers ride a flat
        // allowance. A single-slot role at window + headroom books the same KV, so the difference is exactly the allowance.
        var resolver = BuildResolver(Profile(64 * Gb, 32 * Gb, vramKnown: true), processBudget: 32 * Gb);
        const int window = 32768;

        var chat = AssertEx.NotNull(await resolver.ResolveAsync(Model,
            ModelRole.Chat,
            GpuVariant.Cuda,
            ResolvedLaunchArguments.Explore(contextTokensOverride: window),
            CancellationToken.None));
        AssertEx.Equal(LlamaServerChatSlots.Count, chat.ChatSlots);
        var singleSlotAtWindow = AssertEx.NotNull(await resolver.ResolveAsync(Model,
            ModelRole.Embedding,
            GpuVariant.Cuda,
            ResolvedLaunchArguments.Replay(ctxSize: window),
            CancellationToken.None));
        var singleSlotAtPool = AssertEx.NotNull(await resolver.ResolveAsync(Model,
            ModelRole.Embedding,
            GpuVariant.Cuda,
            ResolvedLaunchArguments.Replay(ctxSize: window + LlamaServerChatSlots.BackgroundHeadroomTokens),
            CancellationToken.None));

        AssertEx.Equal(ProcessPlacementMode.GpuResident, chat.Placement);
        AssertEx.Equal(ProcessPlacementMode.GpuResident, singleSlotAtPool.Placement);
        AssertEx.Equal(window, chat.ProcessContextTokens);
        AssertEx.True(singleSlotAtPool.Footprint.GpuBytes > singleSlotAtWindow.Footprint.GpuBytes, "the headroom must add KV bytes.");
        AssertEx.Equal(ChatSlotStateAllowanceBytes, chat.Footprint.GpuBytes - singleSlotAtPool.Footprint.GpuBytes);
    }

    private static Task<ProcessContextAllocation?> Resolve(ProcessContextAllocationResolver resolver,
        ResolvedLaunchArguments resolved,
        string? kvCacheType) =>
        resolver.ResolveAsync(Model, ModelRole.Chat, GpuVariant.Cuda, resolved, kvCacheType, CancellationToken.None);

    [Test]
    public async Task Resolve_FrozenProfileWinsOverDeterministicOverride()
    {
        var resolver = BuildResolver(Profile(64 * Gb, 32 * Gb, vramKnown: true),
            processBudget: 32 * Gb,
            options: new LlamaServerLaunchPolicyOptions
            {
                DeterministicContextTokensOverride = 4096
            });

        var allocation = AssertEx.NotNull(await resolver.ResolveAsync(Model,
            ModelRole.Chat,
            GpuVariant.Cuda,
            ResolvedLaunchArguments.Replay(ctxSize: 8192),
            CancellationToken.None));

        AssertEx.Equal(expected: 8192, allocation.ProcessContextTokens);
        AssertEx.Equal(ProcessContextAllocationSource.FrozenProfile, allocation.Source);
    }

    [Test]
    public async Task Resolve_DeterministicOverrideWinsOverHardwareTier()
    {
        var resolver = BuildResolver(Profile(64 * Gb, 32 * Gb, vramKnown: true),
            processBudget: 32 * Gb,
            options: new LlamaServerLaunchPolicyOptions
            {
                DeterministicContextTokensOverride = 12288
            });

        var allocation = AssertEx.NotNull(await resolver.ResolveAsync(Model,
            ModelRole.Chat,
            GpuVariant.Cuda,
            ResolvedLaunchArguments.Explore(),
            CancellationToken.None));

        AssertEx.Equal(expected: 12288, allocation.ProcessContextTokens);
        AssertEx.Equal(ProcessContextAllocationSource.DeterministicOverride, allocation.Source);
    }

    [Test]
    public async Task Resolve_MoeProjectionAccountsForBothAxes()
    {
        var resolver = BuildResolver(Profile(64 * Gb, 8 * Gb, vramKnown: true),
            processBudget: 8 * Gb,
            facts: Facts(expertCount: 64, expertUsedCount: 8));

        var allocation = AssertEx.NotNull(await resolver.ResolveAsync(Model,
            ModelRole.Chat,
            GpuVariant.Cuda,
            ResolvedLaunchArguments.Explore(),
            CancellationToken.None));

        AssertEx.True(allocation.Footprint.GpuBytes > 0);
        AssertEx.True(allocation.Footprint.RamBytes > 0);
        AssertEx.True(allocation.Placement is ProcessPlacementMode.ExpertOffload or ProcessPlacementMode.Hybrid);
    }

    [Test]
    public async Task Resolve_MoeThatFitsResidentAtTheFloor_PrefersResidentOverExpertOffloadAtALargerTier()
    {
        // The measured case: the 22.13 GB Qwen3.6-35B-A3B on a 32 GB card (32,429,309,952 B probed free) with about 5 GB held elsewhere. Resident it fits
        // only at 16,384; expert offload fits at 65,536, which the old first-fit walk chose and which ran about 5x slower.
        var resolver = BuildResolver(Profile(RamOfTheMeasuredHost, 32 * Gb, vramKnown: true),
            processBudget: MeasuredProcessBudget - 5_000_000_000,
            facts: Qwen36MoeFacts());

        var allocation = AssertEx.NotNull(await Resolve(resolver, ResolvedLaunchArguments.Explore(), kvCacheType: null));

        AssertEx.Equal(expected: 16384, allocation.ProcessContextTokens);
        AssertEx.Equal(ProcessPlacementMode.GpuResident, allocation.Placement);
        AssertEx.Equal(expected: 0, allocation.Footprint.RamBytes);

        // Resident there only without the background slot: residency wins over slot 2.
        AssertEx.Equal(expected: 1, allocation.ChatSlots);
    }

    [Test]
    public async Task Resolve_Dense27BWithAmpleVram_KeepsTheLargestWindowWithTheBackgroundSlot()
    {
        var resolver = BuildResolver(Profile(RamOfTheMeasuredHost, 32 * Gb, vramKnown: true), processBudget: MeasuredProcessBudget, facts: Qwen38DenseFacts());

        var allocation = AssertEx.NotNull(await Resolve(resolver, ResolvedLaunchArguments.Explore(), kvCacheType: null));

        AssertEx.Equal(expected: 65536, allocation.ProcessContextTokens);
        AssertEx.Equal(LlamaServerChatSlots.Count, allocation.ChatSlots);
        AssertEx.Equal(ProcessPlacementMode.GpuResident, allocation.Placement);
    }

    [Test]
    public async Task Resolve_Dense27BWhereOnlyOneSlotFits_KeepsTheWindowAndDropsTheBackgroundSlot()
    {
        // A budget that holds 65,536 with one slot but not with two: the window is the outer loop, so 65,536 single-slot, never 32,768 two-slot.
        var resolver = BuildResolver(Profile(RamOfTheMeasuredHost, 32 * Gb, vramKnown: true), processBudget: 26_000_000_000, facts: Qwen38DenseFacts());

        var allocation = AssertEx.NotNull(await Resolve(resolver, ResolvedLaunchArguments.Explore(), kvCacheType: null));

        AssertEx.Equal(expected: 65536, allocation.ProcessContextTokens);
        AssertEx.Equal(expected: 1, allocation.ChatSlots);
        AssertEx.Equal(ProcessPlacementMode.GpuResident, allocation.Placement);
    }

    [Test]
    public async Task DownTierForAdmission_At23682MiBFree_DropsTheBackgroundSlotBeforeTheWindow()
    {
        // The voided live round: 23,682 MiB free at admission. Two slots at 65,536 book more than that; one slot at 65,536 does not, so the first
        // down-tier step keeps the window and only the second one steps it down.
        const long freeAtAdmission = 23_682L * 1024 * 1024;
        var resolver = BuildResolver(Profile(RamOfTheMeasuredHost, 32 * Gb, vramKnown: true), processBudget: MeasuredProcessBudget, facts: Qwen38DenseFacts());
        var twoSlots = AssertEx.NotNull(await Resolve(resolver, ResolvedLaunchArguments.Explore(), kvCacheType: null));
        AssertEx.True(twoSlots.Footprint.GpuBytes > freeAtAdmission, $"two slots must not fit 23,682 MiB ({twoSlots.Footprint.GpuBytes} B).");

        AssertEx.True(resolver.TryDownTierForAdmission(twoSlots, out var oneSlot));

        AssertEx.Equal(expected: 65536, oneSlot.ProcessContextTokens);
        AssertEx.Equal(expected: 1, oneSlot.ChatSlots);
        AssertEx.True(oneSlot.Footprint.GpuBytes <= freeAtAdmission, $"one slot must fit 23,682 MiB ({oneSlot.Footprint.GpuBytes} B).");

        AssertEx.True(resolver.TryDownTierForAdmission(oneSlot, out var nextTier));
        AssertEx.Equal(expected: 32768, nextTier.ProcessContextTokens);
    }

    [Test]
    public async Task Resolve_MoeOnTheFreeMeasuredCard_FitsResidentAtTheLargestTier()
    {
        // Same model, nothing else resident: charging only the 10 attention layers' KV, it fits resident at 65,536 (it did, with about 4 GB to spare).
        var resolver = BuildResolver(Profile(RamOfTheMeasuredHost, 32 * Gb, vramKnown: true),
            processBudget: MeasuredProcessBudget,
            facts: Qwen36MoeFacts());

        var allocation = AssertEx.NotNull(await Resolve(resolver, ResolvedLaunchArguments.Explore(), kvCacheType: null));

        AssertEx.Equal(expected: 65536, allocation.ProcessContextTokens);
        AssertEx.Equal(ProcessPlacementMode.GpuResident, allocation.Placement);
    }

    [Test]
    public async Task Resolve_MoeThatCannotFitResidentAtTheFloor_KeepsExpertOffloadAtTheLargestTier()
    {
        // A 16 GB card cannot hold the 22 GB of weights at any window: nothing to prefer, so the largest offload tier is kept, as before.
        var resolver = BuildResolver(Profile(RamOfTheMeasuredHost, 16 * Gb, vramKnown: true),
            processBudget: 16 * Gb,
            facts: Qwen36MoeFacts());

        var allocation = AssertEx.NotNull(await Resolve(resolver, ResolvedLaunchArguments.Explore(), kvCacheType: "q8_0"));

        AssertEx.Equal(expected: 65536, allocation.ProcessContextTokens);
        AssertEx.Equal(ProcessPlacementMode.ExpertOffload, allocation.Placement);
    }

    [Test]
    public async Task Resolve_DenseModelOfTheSameSize_IsUnchangedByTheResidentPreference()
    {
        // The preference is about expert offload only: a dense file of the same size on the same budget keeps the first-fit answer (layer split at 65,536).
        var moe = Qwen36MoeFacts();
        var resolver = BuildResolver(Profile(RamOfTheMeasuredHost, 32 * Gb, vramKnown: true),
            processBudget: MeasuredProcessBudget - 5_000_000_000,
            facts: new GgufModelFootprintFacts
            {
                Quant = moe.Quant,
                FileSizeBytes = moe.FileSizeBytes,
                ParamCount = moe.ParamCount,
                BlockCount = moe.BlockCount,
                AttentionHeadCount = moe.AttentionHeadCount,
                AttentionHeadCountKV = moe.AttentionHeadCountKV,
                EmbeddingLength = moe.EmbeddingLength,
                ContextLength = moe.ContextLength,
                AttentionKeyLength = moe.AttentionKeyLength,
                AttentionValueLength = moe.AttentionValueLength,
                FullAttentionInterval = moe.FullAttentionInterval,
                ContentIdentity = "sha256:dense"
            });

        var allocation = AssertEx.NotNull(await Resolve(resolver, ResolvedLaunchArguments.Explore(), kvCacheType: null));

        AssertEx.Equal(expected: 65536, allocation.ProcessContextTokens);
        AssertEx.Equal(ProcessPlacementMode.Hybrid, allocation.Placement);
    }

    [Test]
    public async Task Resolve_MoeWhoseOnlyResidentFitIsBelowTheFloor_KeepsExpertOffloadAtTheLargerTier()
    {
        // Resident fits only at 8,192 here; below the floor the larger offloaded window stays the better trade, so the old answer holds.
        var resolver = BuildResolver(Profile(RamOfTheMeasuredHost, 32 * Gb, vramKnown: true),
            processBudget: MeasuredProcessBudget - 5_200_000_000,
            facts: Qwen36MoeFacts());

        var allocation = AssertEx.NotNull(await Resolve(resolver, ResolvedLaunchArguments.Explore(), kvCacheType: null));

        AssertEx.Equal(expected: 65536, allocation.ProcessContextTokens);
        AssertEx.Equal(ProcessPlacementMode.ExpertOffload, allocation.Placement);
    }

    [Test]
    public async Task Resolve_GpuResident_DoesNotReserveMemoryMappedWeightsAsRam()
    {
        var resolver = BuildResolver(Profile(64 * Gb, 32 * Gb, vramKnown: true),
            processBudget: 32 * Gb,
            facts: Facts(fileSizeBytes: 12 * Gb, paramCount: 1_000_000_000));

        var allocation = AssertEx.NotNull(await resolver.ResolveAsync(Model,
            ModelRole.Chat,
            GpuVariant.Cuda,
            ResolvedLaunchArguments.Replay(ctxSize: 2048),
            CancellationToken.None));

        AssertEx.Equal(ProcessPlacementMode.GpuResident, allocation.Placement);
        AssertEx.True(allocation.Footprint.GpuBytes > 0);
        AssertEx.Equal(expected: 0, allocation.Footprint.RamBytes);
    }

    [Test]
    public async Task Resolve_FaultedCachedComputation_IsEvictedAndRetried()
    {
        var audit = Substitute.For<IRuntimeDeviceAudit>();
        var calls = 0;
        audit.GetEffectiveProfileAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>())
             .Returns(_ =>
             {
                 calls++;
                 return calls == 1
                     ? Task.FromException<HardwareProfile>(new InvalidOperationException("transient probe failure"))
                     : Task.FromResult(Profile(64 * Gb, 32 * Gb, vramKnown: true));
             });
        var resolver = BuildResolver(Profile(64 * Gb, 32 * Gb, vramKnown: true),
            processBudget: 32 * Gb,
            audit: audit);

        await AssertEx.ThrowsAsync<InvalidOperationException>(() => resolver.ResolveAsync(Model,
            ModelRole.Chat,
            GpuVariant.Cuda,
            ResolvedLaunchArguments.Explore(),
            CancellationToken.None));

        var allocation = await resolver.ResolveAsync(Model,
            ModelRole.Chat,
            GpuVariant.Cuda,
            ResolvedLaunchArguments.Explore(),
            CancellationToken.None);

        AssertEx.NotNull(allocation);
        AssertEx.Equal(2, calls);
    }

    [Test]
    public async Task Resolve_IndeterminateProfile_CpuAllocationForCudaKey_IsNotCached()
    {
        var resolver = BuildResolver(Profile(64 * Gb, 32 * Gb, vramKnown: true), processBudget: 32 * Gb, audit: TimedOutThenReadAudit());

        var transient = await ResolveChatAsync(resolver);
        var real = await ResolveChatAsync(resolver);

        AssertEx.Equal(ProcessPlacementMode.Cpu, transient.Placement);
        AssertEx.True(transient.IsTransient, "a CPU answer for a CUDA key priced from a timed-out probe is transient.");
        AssertEx.Equal(ProcessPlacementMode.GpuResident, real.Placement, "the next resolve must price the real reading, not the cached timeout.");
        AssertEx.False(real.IsTransient);
    }

    [Test]
    public async Task Resolve_IndeterminateProfile_SoleWaiterCancelled_NextCallerRecomputes()
    {
        // No RunContinuationsAsynchronously: the released computation runs to its end inside SetResult, so the next call sees its eviction.
        var timedOutRead = new TaskCompletionSource<HardwareProfile>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var audit = Substitute.For<IRuntimeDeviceAudit>();
        audit.GetEffectiveProfileAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>())
             .Returns(_ =>
             {
                 if (Interlocked.Increment(ref calls) > 1)
                 {
                     return Task.FromResult(Profile(64 * Gb, 32 * Gb, vramKnown: true));
                 }

                 entered.SetResult();
                 return timedOutRead.Task;
             });
        var resolver = BuildResolver(Profile(64 * Gb, 32 * Gb, vramKnown: true), processBudget: 32 * Gb, audit: audit);
        using var cts = new CancellationTokenSource();

        // Started on the pool, so the computation's continuation has no captured context to post to.
        var waiter = Task.Run(() => resolver.ResolveAsync(Model, ModelRole.Chat, GpuVariant.Cuda, ResolvedLaunchArguments.Explore(), cts.Token));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await cts.CancelAsync();
        await AssertEx.ThrowsAsync<OperationCanceledException>(() => waiter);
        await Task.Run(() => timedOutRead.SetResult(IndeterminateProfile()));

        var next = await ResolveChatAsync(resolver);

        AssertEx.Equal(ProcessPlacementMode.GpuResident, next.Placement, "the cancelled waiter's computation must not leave its CPU answer cached.");
        AssertEx.Equal(2, calls);
    }

    [Test]
    public async Task Resolve_IndeterminateProfile_OomOnTransientAfterADeterminateResolve_CommitsNoCap()
    {
        var resolver = BuildResolver(Profile(64 * Gb, 32 * Gb, vramKnown: true), processBudget: 32 * Gb, audit: TimedOutThenReadAudit());
        var transient = await ResolveChatAsync(resolver);
        var real = await ResolveChatAsync(resolver);

        // The determinate resolve stored the key's context, so only the allocation's own provenance can keep this launch from committing a cap.
        AssertEx.False(resolver.TryDownTierAfterOutOfMemory(transient, out var retry), "a transient launch is not retried smaller.");
        AssertEx.Equal(transient, retry);
        AssertEx.Equal(real, await ResolveChatAsync(resolver), "no out-of-memory cap may stick from the transient launch.");
        AssertEx.True(resolver.TryGetEffectiveCommittedAllocation(real, out var effective));
        AssertEx.Equal(real, effective);
    }

    [Test]
    public async Task Resolve_IndeterminateProfile_TransientAllocation_AdmissionDownTierAndLiveBudget_ReturnFalse()
    {
        var resolver = BuildResolver(Profile(64 * Gb, 32 * Gb, vramKnown: true),
            processBudget: 30 * Gb,
            facts: SeventyBillionParameterFacts(),
            audit: TimedOutThenReadAudit(),
            liveShareHybrid: true);
        var transient = await ResolveChatAsync(resolver);
        _ = await ResolveChatAsync(resolver);

        AssertEx.False(resolver.TryDownTierForAdmission(transient, out _), "an admission down-tier must not re-price a transient allocation.");
        AssertEx.False(resolver.TryPlaceWithinLiveBudget(transient, Live(20 * Gb), PlacementStage.AfterLadder, out _),
            "a live placement must not re-price a transient allocation.");
        AssertEx.True(resolver.TryCommitAdmissionAllocation(transient, out var committed));
        AssertEx.Equal(transient, committed, "a commit passes a transient allocation through.");
    }

    [Test]
    public async Task Resolve_DeterminateVramUnknownVulkan_IsCached()
    {
        // An AMD or Intel host answers with unknown VRAM by design: that is a reading, so its CPU allocation stays cached.
        var vulkan = Profile(64 * Gb, 32 * Gb, vramKnown: false) with
        {
            VramBytes = null,
            GpuVendor = GpuVendor.Amd
        };
        var audit = Substitute.For<IRuntimeDeviceAudit>();
        audit.GetEffectiveProfileAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(vulkan));
        var resolver = BuildResolver(vulkan, audit: audit);

        var first = AssertEx.NotNull(await resolver.ResolveAsync(Model, ModelRole.Chat, GpuVariant.Vulkan, ResolvedLaunchArguments.Explore(), CancellationToken.None));
        var second = AssertEx.NotNull(await resolver.ResolveAsync(Model, ModelRole.Chat, GpuVariant.Vulkan, ResolvedLaunchArguments.Explore(), CancellationToken.None));

        AssertEx.Equal(ProcessPlacementMode.Cpu, first.Placement);
        AssertEx.False(first.IsTransient);
        AssertEx.Equal(first, second);
        await audit.Received(1).GetEffectiveProfileAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    // The no-cache timeout shape on WSL2: no DRM vendor node, so the vendor is None and VRAM unknown.
    private static HardwareProfile IndeterminateProfile() =>
        Profile(64 * Gb, 32 * Gb, vramKnown: false) with
        {
            VramBytes = null,
            GpuVendor = GpuVendor.None,
            GpuProbeIndeterminate = true
        };

    private static IRuntimeDeviceAudit TimedOutThenReadAudit()
    {
        var audit = Substitute.For<IRuntimeDeviceAudit>();
        audit.GetEffectiveProfileAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>())
             .Returns(Task.FromResult(IndeterminateProfile()), Task.FromResult(Profile(64 * Gb, 32 * Gb, vramKnown: true)));
        return audit;
    }

    [Test]
    public async Task Resolve_UsesRegistryQuantLabelForWeightDensity()
    {
        const long paramCount = 1_000_000_000;
        var q6 = AssertEx.NotNull(await BuildResolver(Profile(64 * Gb, vram: 0, vramKnown: false),
                facts: Facts(quant: "Q6_K", paramCount: paramCount))
            .ResolveAsync(Model,
                ModelRole.Chat,
                GpuVariant.Cpu,
                ResolvedLaunchArguments.Replay(ctxSize: 2048),
                CancellationToken.None));
        var q4 = AssertEx.NotNull(await BuildResolver(Profile(64 * Gb, vram: 0, vramKnown: false),
                facts: Facts(quant: "Q4_K_M", paramCount: paramCount))
            .ResolveAsync(Model,
                ModelRole.Chat,
                GpuVariant.Cpu,
                ResolvedLaunchArguments.Replay(ctxSize: 2048),
                CancellationToken.None));

        AssertEx.True(q6.Footprint.RamBytes > q4.Footprint.RamBytes,
            "Q6_K must price above Q4_K_M for the same parameter count.");
        var expectedWeights = (long)(paramCount * MemoryFitEstimator.BytesPerWeight("Q6_K"));
        AssertEx.True(q6.Footprint.RamBytes > expectedWeights,
            "the production allocation must include weights, KV cache, safety margin, and runtime overhead.");
    }

    [Test]
    public async Task Resolve_FromHeaderFacts_ComputesWeightsPlusKv()
    {
        var profile = Profile(64 * Gb, vram: 0, vramKnown: false);
        var facts = Facts(quant: "Q4_K_M",
            fileSizeBytes: 2 * Gb,
            paramCount: 1_000_000_000,
            blockCount: 4,
            attentionHeadCount: 4,
            attentionHeadCountKv: 2,
            embeddingLength: 16);
        var resolver = BuildResolver(profile, facts: facts);

        var allocation = AssertEx.NotNull(await resolver.ResolveAsync(Model,
            ModelRole.Chat,
            GpuVariant.Cpu,
            ResolvedLaunchArguments.Replay(ctxSize: 2048),
            CancellationToken.None));

        var expected = new MemoryFitEstimator().Estimate("Q4_K_M",
            paramCount: 1_000_000_000,
            fileSizeBytes: 2 * Gb,
            blockCount: 4,
            attentionHeadCountKV: 2,
            embeddingLength: 16,
            attentionHeadCount: 4,
            // A chat process's pool also holds the background slot's headroom.
            ctxTarget: 2048,
            profile with
            {
                AvailableRamBytes = UsableRamBudget(profile.TotalRamBytes)
            },
            kvCacheQuantized: false,
            moeFacts: new MoeFacts
            {
                ActiveParamCount = null,
                ExpertCount = null,
                ExpertUsedCount = null
            },
            attention: new GgufAttentionShape
            {
                KeyLength = null,
                ValueLength = null,
                SlidingWindow = null,
                SlidingWindowPattern = null
            },
            nativeQuantFormat: false);

        AssertEx.Equal(expected.EstimatedBytes, allocation.Footprint.RamBytes);
    }

    [Test]
    public async Task Resolve_FromHeaderFacts_CarriesTheMlaLatentLengths()
    {
        // The admission path is the reason the MLA branch is clamped, so the two latent lengths must survive the
        // GgufModelFootprintFacts -> GgufAttentionShape hop. This geometry is chosen so the latent row (576) dominates
        // the derived head_dim term (embedding 16 / 4 heads = 4), which makes a dropped length visible as a byte
        // difference rather than being hidden by the clamp.
        var profile = Profile(64 * Gb, vram: 0, vramKnown: false);
        var facts = Facts(quant: "Q4_K_M",
            fileSizeBytes: 2 * Gb,
            paramCount: 1_000_000_000,
            blockCount: 4,
            attentionHeadCount: 4,
            attentionHeadCountKv: 2,
            embeddingLength: 16,
            attentionKeyLengthMla: 576,
            attentionValueLengthMla: 512);
        var resolver = BuildResolver(profile, facts: facts);

        var allocation = AssertEx.NotNull(await resolver.ResolveAsync(Model,
            ModelRole.Chat,
            GpuVariant.Cpu,
            ResolvedLaunchArguments.Replay(ctxSize: 2048),
            CancellationToken.None));

        var budgeted = profile with
        {
            AvailableRamBytes = UsableRamBudget(profile.TotalRamBytes)
        };
        var estimator = new MemoryFitEstimator();
        var expected = estimator.Estimate("Q4_K_M", paramCount: 1_000_000_000, fileSizeBytes: 2 * Gb, blockCount: 4,
            attentionHeadCountKV: 2, embeddingLength: 16, attentionHeadCount: 4, ctxTarget: 2048, budgeted,
            kvCacheQuantized: false,
            moeFacts: new MoeFacts
            {
                ActiveParamCount = null,
                ExpertCount = null,
                ExpertUsedCount = null
            },
            attention: new GgufAttentionShape
            {
                KeyLength = null,
                ValueLength = null,
                SlidingWindow = null,
                SlidingWindowPattern = null,
                KeyLengthMla = 576,
                ValueLengthMla = 512
            },
            nativeQuantFormat: false);
        var withoutMla = estimator.Estimate("Q4_K_M", paramCount: 1_000_000_000, fileSizeBytes: 2 * Gb, blockCount: 4,
            attentionHeadCountKV: 2, embeddingLength: 16, attentionHeadCount: 4, ctxTarget: 2048, budgeted,
            kvCacheQuantized: false,
            moeFacts: new MoeFacts
            {
                ActiveParamCount = null,
                ExpertCount = null,
                ExpertUsedCount = null
            },
            attention: new GgufAttentionShape
            {
                KeyLength = null,
                ValueLength = null,
                SlidingWindow = null,
                SlidingWindowPattern = null
            },
            nativeQuantFormat: false);

        AssertEx.Equal(expected.EstimatedBytes, allocation.Footprint.RamBytes);
        AssertEx.True(expected.EstimatedBytes > withoutMla.EstimatedBytes,
            "the latent row dominates this geometry, so dropping the MLA lengths on the way through would be visible.");
    }

    [Test]
    public async Task Resolve_FromFileSize_WhenParamCountMissing()
    {
        var resolver = BuildResolver(Profile(64 * Gb, vram: 0, vramKnown: false),
            facts: Facts(fileSizeBytes: 3 * Gb, paramCount: null));

        var allocation = AssertEx.NotNull(await resolver.ResolveAsync(Model,
            ModelRole.Chat,
            GpuVariant.Cpu,
            ResolvedLaunchArguments.Replay(ctxSize: 2048),
            CancellationToken.None));

        AssertEx.True(allocation.Footprint.RamBytes >= 3 * Gb,
            "the on-disk file size must remain the weights fallback when the GGUF parameter count is unavailable.");
    }

    [Test]
    public async Task Resolve_StripsDynamicQuantPrefixBeforeDensityMapping()
    {
        const long paramCount = 1_000_000_000;
        var dynamic = AssertEx.NotNull(await BuildResolver(Profile(64 * Gb, vram: 0, vramKnown: false),
                facts: Facts(quant: "UD-Q6_K", paramCount: paramCount))
            .ResolveAsync(Model,
                ModelRole.Chat,
                GpuVariant.Cpu,
                ResolvedLaunchArguments.Replay(ctxSize: 2048),
                CancellationToken.None));
        var plain = AssertEx.NotNull(await BuildResolver(Profile(64 * Gb, vram: 0, vramKnown: false),
                facts: Facts(quant: "Q6_K", paramCount: paramCount))
            .ResolveAsync(Model,
                ModelRole.Chat,
                GpuVariant.Cpu,
                ResolvedLaunchArguments.Replay(ctxSize: 2048),
                CancellationToken.None));

        AssertEx.Equal(plain.Footprint.RamBytes, dynamic.Footprint.RamBytes);
    }

    [Test]
    public async Task DownTier_IsAutomaticOnlyAndBoundedToTwo()
    {
        var resolver = BuildResolver(Profile(64 * Gb, 32 * Gb, vramKnown: true), processBudget: 32 * Gb);
        var automatic = AssertEx.NotNull(await resolver.ResolveAsync(Model,
            ModelRole.Chat,
            GpuVariant.Cuda,
            ResolvedLaunchArguments.Explore(),
            CancellationToken.None));

        AssertEx.Equal(LlamaServerChatSlots.Count, automatic.ChatSlots);

        // The background slot goes first at the same window, and it is no window step: two window steps still follow, as on a one-slot process.
        AssertEx.True(resolver.TryDownTierAfterOutOfMemory(automatic, out var oneSlot));
        AssertEx.Equal(automatic.ProcessContextTokens, oneSlot.ProcessContextTokens);
        AssertEx.Equal(expected: 1, oneSlot.ChatSlots);
        AssertEx.True(resolver.TryDownTierAfterOutOfMemory(oneSlot, out var first));
        AssertEx.True(resolver.TryDownTierAfterOutOfMemory(first, out var second));
        AssertEx.False(resolver.TryDownTierAfterOutOfMemory(second, out _));
        AssertEx.True(first.ProcessContextTokens < oneSlot.ProcessContextTokens && first.Footprint.GpuBytes < oneSlot.Footprint.GpuBytes,
            "the first lower context tier must recompute a smaller capacity footprint");
        AssertEx.True(second.Footprint.GpuBytes < first.Footprint.GpuBytes,
            "the second lower context tier must recompute its capacity footprint too");

        var cachedAdjusted = AssertEx.NotNull(await resolver.ResolveAsync(Model,
            ModelRole.Chat,
            GpuVariant.Cuda,
            ResolvedLaunchArguments.Explore(),
            CancellationToken.None));
        AssertEx.Equal(second, cachedAdjusted,
            "subsequent capacity admission and launch must consume the same recomputed OOM-adjusted allocation");

        var frozen = automatic with
        {
            Source = ProcessContextAllocationSource.FrozenProfile
        };
        AssertEx.False(resolver.TryDownTierAfterOutOfMemory(frozen, out _));
    }

    [Test]
    public async Task Resolve_FrozenProfile_ReplaysOneChatSlotEvenWhereTwoWouldFit()
    {
        // The profile's -ngl was fitted for whatever pool its explore measured, and it does not record that slot count: a replay at two slots
        // would grow the pool by the headroom at the same layer split. An overridden explore at the same window keeps both slots.
        var resolver = BuildResolver(Profile(64 * Gb, 32 * Gb, vramKnown: true), processBudget: 32 * Gb);
        var explored = AssertEx.NotNull(await resolver.ResolveAsync(Model,
            ModelRole.Chat,
            GpuVariant.Cuda,
            ResolvedLaunchArguments.Explore(contextTokensOverride: 32768),
            CancellationToken.None));
        AssertEx.Equal(LlamaServerChatSlots.Count, explored.ChatSlots);

        var frozen = AssertEx.NotNull(await resolver.ResolveAsync(Model,
            ModelRole.Chat,
            GpuVariant.Cuda,
            ResolvedLaunchArguments.Replay(ctxSize: 32768),
            CancellationToken.None));

        AssertEx.Equal(ProcessContextAllocationSource.FrozenProfile, frozen.Source);
        AssertEx.Equal(expected: 32768, frozen.ProcessContextTokens);
        AssertEx.Equal(expected: 1, frozen.ChatSlots);
    }

    [Test]
    public async Task OomDownTier_OfAnOverriddenTwoSlotWindow_DropsTheBackgroundSlotOnly()
    {
        var resolver = BuildResolver(Profile(64 * Gb, 32 * Gb, vramKnown: true), processBudget: 32 * Gb);
        var overridden = AssertEx.NotNull(await resolver.ResolveAsync(Model,
            ModelRole.Chat,
            GpuVariant.Cuda,
            ResolvedLaunchArguments.Explore(contextTokensOverride: 32768),
            CancellationToken.None));
        AssertEx.Equal(LlamaServerChatSlots.Count, overridden.ChatSlots);

        AssertEx.True(resolver.TryDownTierAfterOutOfMemory(overridden, out var oneSlot));

        AssertEx.Equal(ProcessContextAllocationSource.DeterministicOverride, oneSlot.Source);
        AssertEx.Equal(expected: 32768, oneSlot.ProcessContextTokens);
        AssertEx.Equal(expected: 1, oneSlot.ChatSlots);
        AssertEx.False(resolver.TryDownTierAfterOutOfMemory(oneSlot, out _), "an overridden window is honored exactly or it fails.");
    }

    [Test]
    public async Task AdmissionDownTier_IsNeverCached_SoTheNextResolveTiersBackUp_WithoutConsumingOomRetries()
    {
        var resolver = BuildResolver(Profile(64 * Gb, 32 * Gb, vramKnown: true), processBudget: 32 * Gb);
        var automatic = AssertEx.NotNull(await resolver.ResolveAsync(Model,
            ModelRole.Chat,
            GpuVariant.Cuda,
            ResolvedLaunchArguments.Explore(),
            CancellationToken.None));

        // The background slot goes first at the same window, then the window steps down.
        AssertEx.True(resolver.TryDownTierForAdmission(automatic, out var first));
        AssertEx.True(resolver.TryDownTierForAdmission(first, out var second));
        AssertEx.Equal(automatic.ProcessContextTokens, first.ProcessContextTokens);
        AssertEx.Equal(expected: 1, first.ChatSlots);
        AssertEx.True(first.Footprint.GpuBytes < automatic.Footprint.GpuBytes);
        AssertEx.True(second.ProcessContextTokens < automatic.ProcessContextTokens);

        var unchanged = AssertEx.NotNull(await resolver.ResolveAsync(Model,
            ModelRole.Chat,
            GpuVariant.Cuda,
            ResolvedLaunchArguments.Explore(),
            CancellationToken.None));
        AssertEx.Equal(automatic, unchanged, "candidate generation must not mutate shared launch state");

        AssertEx.True(resolver.TryCommitAdmissionAllocation(second, out var committedLow));
        AssertEx.Equal(second, committedLow);
        AssertEx.True(resolver.TryGetEffectiveCommittedAllocation(second, out var launched));
        AssertEx.Equal(second, launched, "the admitted window still reaches the launch it admitted");

        // The residents that forced the smaller window leave: the next spawn of the model resolves its full tier again.
        var tieredBackUp = AssertEx.NotNull(await resolver.ResolveAsync(Model,
            ModelRole.Chat,
            GpuVariant.Cuda,
            ResolvedLaunchArguments.Explore(),
            CancellationToken.None));
        AssertEx.Equal(automatic, tieredBackUp, "an admission down-tier must not pin the model's window for the process lifetime");
        AssertEx.True(resolver.TryCommitAdmissionAllocation(automatic, out var committedFull));
        AssertEx.Equal(automatic, committedFull, "a later full-tier admission is not coerced down to an earlier admission's window");

        // Both out-of-memory window steps are still available (the admitted lower tier kept its background slot, which goes first).
        AssertEx.Equal(LlamaServerChatSlots.Count, second.ChatSlots);
        AssertEx.True(resolver.TryDownTierAfterOutOfMemory(second, out var oneSlotOom));
        AssertEx.Equal(second.ProcessContextTokens, oneSlotOom.ProcessContextTokens);
        AssertEx.True(resolver.TryDownTierAfterOutOfMemory(oneSlotOom, out var firstOom));
        AssertEx.True(resolver.TryDownTierAfterOutOfMemory(firstOom, out var secondOom));
        AssertEx.False(resolver.TryDownTierAfterOutOfMemory(secondOom, out _));
    }

    [Test]
    public async Task AdmissionDownTier_NoFitWalkLeavesCachedAllocationUnchanged()
    {
        var resolver = BuildResolver(Profile(64 * Gb, 32 * Gb, vramKnown: true), processBudget: 32 * Gb);
        var automatic = AssertEx.NotNull(await resolver.ResolveAsync(Model,
            ModelRole.Chat,
            GpuVariant.Cuda,
            ResolvedLaunchArguments.Explore(),
            CancellationToken.None));
        var candidate = automatic;
        while (resolver.TryDownTierForAdmission(candidate, out var lower))
        {
            candidate = lower;
        }

        var unchanged = AssertEx.NotNull(await resolver.ResolveAsync(Model,
            ModelRole.Chat,
            GpuVariant.Cuda,
            ResolvedLaunchArguments.Explore(),
            CancellationToken.None));
        AssertEx.Equal(automatic, unchanged);
    }

    [Test]
    public async Task OomDownTier_StaleHigherCallerContinuesFromCommittedLowerAllocation()
    {
        var resolver = BuildResolver(Profile(64 * Gb, 32 * Gb, vramKnown: true), processBudget: 32 * Gb);
        var automatic = AssertEx.NotNull(await resolver.ResolveAsync(Model,
            ModelRole.Chat,
            GpuVariant.Cuda,
            ResolvedLaunchArguments.Explore(),
            CancellationToken.None));
        var candidate = automatic;
        while ((candidate.ProcessContextTokens > 8192 || candidate.ChatSlots > 1)
               && resolver.TryDownTierForAdmission(candidate, out var lower))
        {
            candidate = lower;
        }

        AssertEx.Equal(expected: 8192, candidate.ProcessContextTokens);
        AssertEx.True(resolver.TryCommitAdmissionAllocation(candidate, out _));

        // The admitted 8192 launch hits out-of-memory; a caller still holding the stale full-tier allocation continues below that sticky tier.
        AssertEx.True(resolver.TryDownTierAfterOutOfMemory(candidate, out var first));
        AssertEx.Equal(expected: 4096, first.ProcessContextTokens);
        AssertEx.True(resolver.TryDownTierAfterOutOfMemory(automatic, out var second));
        AssertEx.Equal(expected: 2048, second.ProcessContextTokens);
        AssertEx.False(resolver.TryDownTierAfterOutOfMemory(automatic, out _));
    }

    [Test]
    public async Task OomDownTier_StaysSticky_AndCapsLaterAdmissions()
    {
        var resolver = BuildResolver(Profile(64 * Gb, 32 * Gb, vramKnown: true), processBudget: 32 * Gb);
        var automatic = AssertEx.NotNull(await resolver.ResolveAsync(Model,
            ModelRole.Chat,
            GpuVariant.Cuda,
            ResolvedLaunchArguments.Explore(),
            CancellationToken.None));

        AssertEx.True(resolver.TryDownTierAfterOutOfMemory(automatic, out var oom));

        var resolved = AssertEx.NotNull(await resolver.ResolveAsync(Model,
            ModelRole.Chat,
            GpuVariant.Cuda,
            ResolvedLaunchArguments.Explore(),
            CancellationToken.None));
        AssertEx.Equal(oom, resolved, "an out-of-memory down-tier is a fact about this host and stays in force");
        AssertEx.True(resolver.TryCommitAdmissionAllocation(automatic, out var committed));
        AssertEx.Equal(oom, committed, "an admission must reserve the sticky out-of-memory window, never the larger one it proposed");
    }

    [Test]
    public async Task AdmissionDownTier_RejectsFrozenAndDeterministicAllocations()
    {
        var frozenResolver = BuildResolver(Profile(64 * Gb, 32 * Gb, vramKnown: true), processBudget: 32 * Gb);
        var frozen = AssertEx.NotNull(await frozenResolver.ResolveAsync(Model,
            ModelRole.Chat,
            GpuVariant.Cuda,
            ResolvedLaunchArguments.Replay(ctxSize: 65536),
            CancellationToken.None));

        // A frozen or deterministic window never changes; only the chat background slot may go first, and a frozen replay has none.
        AssertEx.Equal(expected: 1, frozen.ChatSlots);
        AssertEx.False(frozenResolver.TryDownTierForAdmission(frozen, out _));

        var deterministicResolver = BuildResolver(Profile(64 * Gb, 32 * Gb, vramKnown: true),
            processBudget: 32 * Gb,
            options: new LlamaServerLaunchPolicyOptions
            {
                DeterministicContextTokensOverride = 65536
            });
        var deterministic = AssertEx.NotNull(await deterministicResolver.ResolveAsync(Model,
            ModelRole.Chat,
            GpuVariant.Cuda,
            ResolvedLaunchArguments.Explore(),
            CancellationToken.None));
        AssertEx.True(deterministicResolver.TryDownTierForAdmission(deterministic, out var deterministicSingleSlot));
        AssertEx.Equal(expected: 65536, deterministicSingleSlot.ProcessContextTokens);
        AssertEx.False(deterministicResolver.TryDownTierForAdmission(deterministicSingleSlot, out _));

        var auxiliary = AssertEx.NotNull(await frozenResolver.ResolveAsync(Model,
            ModelRole.Embedding,
            GpuVariant.Cuda,
            ResolvedLaunchArguments.Explore(),
            CancellationToken.None));
        AssertEx.False(frozenResolver.TryDownTierForAdmission(auxiliary, out _));
    }

    [Test]
    public async Task ResolveCore_WhenNoOverride_KeepsHardwareTierAllocation()
    {
        // Null-is-byte-identical, part 1: an explore that names no context-tokens override must take the same
        // hardware-tier branch, with the same window, as every explore issued before the override existed.
        var resolver = BuildResolver(Profile(64 * Gb, 32 * Gb, vramKnown: true), processBudget: 32 * Gb);

        var allocation = AssertEx.NotNull(await resolver.ResolveAsync(Model,
            ModelRole.Chat,
            GpuVariant.Cuda,
            ResolvedLaunchArguments.Explore(contextTokensOverride: null),
            CancellationToken.None));

        AssertEx.Equal(ProcessContextAllocationSource.HardwareTier, allocation.Source);
        AssertEx.Equal(expected: 65536, allocation.ProcessContextTokens);
    }

    [Test]
    public async Task BuildCacheKey_WhenNoOverride_MatchesPreOverrideKey()
    {
        // Null-is-byte-identical, part 2. The literal below was CAPTURED from the unchanged BuildCacheKey before the
        // override term was added, on exactly this input. Comparing two post-change resolutions would only prove they
        // agree with each other; comparing against the pre-change hash proves the canonical string is unchanged —
        // which is also what proves no `ctxo:` segment was appended, since any extra segment changes the hash.
        const string PreOverrideCacheKey = "666c411c933d5d79f1e5cf39abfd6f3f65ee9bbb315561e9b42bc462835968fb";
        var resolver = BuildResolver(Profile(64 * Gb, 32 * Gb, vramKnown: true), processBudget: 32 * Gb);

        var allocation = AssertEx.NotNull(await resolver.ResolveAsync(Model,
            ModelRole.Chat,
            GpuVariant.Cuda,
            ResolvedLaunchArguments.Explore(),
            CancellationToken.None));

        AssertEx.Equal(PreOverrideCacheKey, allocation.CacheKey);
    }

    [Test]
    public async Task ResolveCore_WhenRequestOverride_UsesDeterministicSourceAndValue()
    {
        var resolver = BuildResolver(Profile(64 * Gb, 32 * Gb, vramKnown: true), processBudget: 32 * Gb);

        var allocation = AssertEx.NotNull(await resolver.ResolveAsync(Model,
            ModelRole.Chat,
            GpuVariant.Cuda,
            ResolvedLaunchArguments.Explore(contextTokensOverride: 32768),
            CancellationToken.None));

        AssertEx.Equal(ProcessContextAllocationSource.DeterministicOverride, allocation.Source);
        AssertEx.Equal(expected: 32768, allocation.ProcessContextTokens);

        // The window cannot be quietly reduced later — an overridden explore is honored exactly or it fails. Only the chat
        // background slot may go, at the same window.
        AssertEx.True(resolver.TryDownTierForAdmission(allocation, out var singleSlot));
        AssertEx.Equal(allocation.ProcessContextTokens, singleSlot.ProcessContextTokens);
        AssertEx.Equal(expected: 1, singleSlot.ChatSlots);
        AssertEx.False(resolver.TryDownTierForAdmission(singleSlot, out _),
            "an overridden window must not be down-tiered: the tier walk never ran for it.");
    }

    [Test]
    public async Task ResolveCore_WhenRequestOverrideExceedsTrainCeiling_CapsAndAligns()
    {
        // 10000 trained tokens minus the 256-token safety margin is a 9744 ceiling, floor-aligned to 9728. The clamp is
        // SILENT, which is why the operator round records the requested and the effective window separately.
        var resolver = BuildResolver(Profile(64 * Gb, 32 * Gb, vramKnown: true),
            processBudget: 32 * Gb,
            facts: Facts(contextLength: 10000));

        var allocation = AssertEx.NotNull(await resolver.ResolveAsync(Model,
            ModelRole.Chat,
            GpuVariant.Cuda,
            ResolvedLaunchArguments.Explore(contextTokensOverride: 65536),
            CancellationToken.None));

        AssertEx.Equal(ProcessContextAllocationSource.DeterministicOverride, allocation.Source);
        AssertEx.Equal(expected: 9728, allocation.ProcessContextTokens);
        AssertEx.Equal(expected: 9744, allocation.ModelTrainContextTokens);
    }

    [Test]
    public async Task ResolveCore_WhenRequestAndOptionsOverrideDiffer_RequestWins()
    {
        var resolver = BuildResolver(Profile(64 * Gb, 32 * Gb, vramKnown: true),
            processBudget: 32 * Gb,
            options: new LlamaServerLaunchPolicyOptions
            {
                DeterministicContextTokensOverride = 65536
            });

        var allocation = AssertEx.NotNull(await resolver.ResolveAsync(Model,
            ModelRole.Chat,
            GpuVariant.Cuda,
            ResolvedLaunchArguments.Explore(contextTokensOverride: 16384),
            CancellationToken.None));

        AssertEx.Equal(ProcessContextAllocationSource.DeterministicOverride, allocation.Source);
        AssertEx.Equal(expected: 16384, allocation.ProcessContextTokens);
    }

    [Test]
    public async Task BuildCacheKey_WhenOverridesDiffer_ProducesDifferentKeys()
    {
        // The override participates in the cache key rather than bypassing it, so two explores of the same model at
        // two windows can never collapse onto one cached allocation.
        var resolver = BuildResolver(Profile(64 * Gb, 32 * Gb, vramKnown: true), processBudget: 32 * Gb);

        var smaller = AssertEx.NotNull(await resolver.ResolveAsync(Model,
            ModelRole.Chat,
            GpuVariant.Cuda,
            ResolvedLaunchArguments.Explore(contextTokensOverride: 16384),
            CancellationToken.None));
        var larger = AssertEx.NotNull(await resolver.ResolveAsync(Model,
            ModelRole.Chat,
            GpuVariant.Cuda,
            ResolvedLaunchArguments.Explore(contextTokensOverride: 32768),
            CancellationToken.None));

        AssertEx.NotEqual(smaller.CacheKey, larger.CacheKey);
        AssertEx.Equal(expected: 16384, smaller.ProcessContextTokens);
        AssertEx.Equal(expected: 32768, larger.ProcessContextTokens);
    }

    [Test]
    [Arguments("nomic-embed-text-v1.5 F16", ModelRole.Embedding, 794)]
    [Arguments("bge-reranker-v2-m3 Q4_K_M", ModelRole.Reranker, 733)]
    public async Task Resolve_PooledRole_BooksAtLeastTheMeasuredVram(string model, ModelRole role, long measuredMib)
    {
        // Receipts: box-wide VRAM delta per llama-server on an RTX 5090 (retrieval eval). The facts are the real headers: no
        // parameter_count or head_count_kv, so weights = file size, KV = 0, and the fixed runtime overhead covers the compute buffer.
        var resolver = BuildResolver(Profile(64 * Gb, 32 * Gb, vramKnown: true),
            processBudget: 32 * Gb,
            facts: PooledReceiptFacts(model));

        var allocation = AssertEx.NotNull(await resolver.ResolveAsync(Model,
            role,
            GpuVariant.Cuda,
            ResolvedLaunchArguments.Explore(),
            CancellationToken.None));

        AssertEx.Equal(ProcessPlacementMode.GpuResident, allocation.Placement);
        AssertEx.True(allocation.Footprint.GpuBytes >= measuredMib * 1024 * 1024,
            $"{model} books {allocation.Footprint.GpuBytes / (1024 * 1024)} MiB, below the {measuredMib} MiB measured.");
    }

    [Test]
    public async Task TryPlaceWithinLiveBudget_NeverCaches()
    {
        var resolver = BuildResolver(Profile(64 * Gb, 32 * Gb, vramKnown: true),
            processBudget: 30 * Gb,
            facts: SeventyBillionParameterFacts(),
            liveShareHybrid: true);
        var stable = await ResolveChatAsync(resolver);

        AssertEx.True(resolver.TryPlaceWithinLiveBudget(stable, Live(20 * Gb), PlacementStage.AfterLadder, out var placed));
        AssertEx.True(resolver.TryCommitAdmissionAllocation(placed, out var committed));

        AssertEx.Equal(placed, committed);
        AssertEx.True(placed.Footprint.GpuBytes < stable.Footprint.GpuBytes, "the live share books less GPU than the stable budget.");
        AssertEx.Equal(stable, await ResolveChatAsync(resolver));
        AssertEx.True(resolver.TryGetEffectiveCommittedAllocation(stable, out var effective));
        AssertEx.Equal(stable, effective);
    }

    [Test]
    public async Task TryPlaceWithinLiveBudget_FrozenNonChatOrTinyShare_ReturnsFalse()
    {
        var resolver = BuildResolver(Profile(64 * Gb, 32 * Gb, vramKnown: true),
            processBudget: 30 * Gb,
            facts: SeventyBillionParameterFacts(),
            liveShareHybrid: true);
        var frozen = AssertEx.NotNull(await resolver.ResolveAsync(Model, ModelRole.Chat, GpuVariant.Cuda, ResolvedLaunchArguments.Replay(ctxSize: 8192, nGpuLayers: 40),
            CancellationToken.None));
        var embedding = AssertEx.NotNull(await resolver.ResolveAsync(Model, ModelRole.Embedding, GpuVariant.Cuda, ResolvedLaunchArguments.Explore(), CancellationToken.None));
        var chat = await ResolveChatAsync(resolver);

        AssertEx.False(resolver.TryPlaceWithinLiveBudget(frozen, Live(20 * Gb), PlacementStage.AfterLadder, out _));
        AssertEx.False(resolver.TryPlaceWithinLiveBudget(embedding, Live(20 * Gb), PlacementStage.AfterLadder, out _));

        // 1 GiB free leaves a share at the minimum reserve, which is no share at all.
        AssertEx.False(resolver.TryPlaceWithinLiveBudget(chat, Live(Gb), PlacementStage.AfterLadder, out var unchanged));
        AssertEx.Equal(chat, unchanged);

        // A dense model has no experts to offload, so the stage before the ladder never applies.
        AssertEx.False(resolver.TryPlaceWithinLiveBudget(chat, Live(20 * Gb), PlacementStage.BeforeLadder, out _));
    }

    [Test]
    public async Task OomDownTier_OfAnAdmittedExpertOffload_KeepsCpuMoe()
    {
        var resolver = BuildResolver(Profile(64 * Gb, 32 * Gb, vramKnown: true), processBudget: 32 * Gb, facts: Qwen36MoeFacts());
        var stable = await ResolveChatAsync(resolver);
        AssertEx.Equal(ProcessPlacementMode.GpuResident, stable.Placement);
        AssertEx.True(resolver.TryPlaceWithinLiveBudget(stable, Live(12 * Gb), PlacementStage.BeforeLadder, out var admitted));
        AssertEx.Equal(ProcessPlacementMode.ExpertOffload, admitted.Placement);

        AssertEx.True(resolver.TryDownTierAfterOutOfMemory(admitted, out var retry));

        AssertEx.Equal(ProcessPlacementMode.ExpertOffload, retry.Placement);
        AssertEx.True(LlamaServerAdmittedBooking.Fits(retry, admitted), "the retry never books more than the failed launch.");
        var plan = await ExplorePolicy().ResolveAsync(ModelRole.Chat, GpuVariant.Cuda, ResolvedLaunchArguments.Explore(), retry, CancellationToken.None);
        AssertEx.True(plan.CpuMoe, "the retry keeps the experts in system RAM, as the admission booked.");
    }

    [Test]
    public async Task OomDownTier_StoresTheStableCap_ReturnsTheRebuiltPlacement()
    {
        var resolver = BuildResolver(Profile(64 * Gb, 32 * Gb, vramKnown: true), processBudget: 32 * Gb, facts: Qwen36MoeFacts());
        var stable = await ResolveChatAsync(resolver);
        AssertEx.True(resolver.TryPlaceWithinLiveBudget(stable, Live(12 * Gb), PlacementStage.BeforeLadder, out var admitted));

        AssertEx.True(resolver.TryDownTierAfterOutOfMemory(admitted, out var retry));

        // What sticks is the window/slot cap at the stable budget: a pressure-time placement never outlives its admission.
        var cap = await ResolveChatAsync(resolver);
        AssertEx.Equal(retry.ProcessContextTokens, cap.ProcessContextTokens);
        AssertEx.Equal(retry.ChatSlots, cap.ChatSlots);
        AssertEx.Equal(ProcessPlacementMode.GpuResident, cap.Placement);
        AssertEx.Equal(32 * Gb, cap.GpuPlacementBudgetBytes);
        AssertEx.Equal(ProcessPlacementMode.ExpertOffload, retry.Placement);
        AssertEx.Equal(12 * Gb, retry.GpuPlacementBudgetBytes);
    }

    [Test]
    public async Task AdmittedExpertOffload_WithAnOomAdjustedEqualWindow_EmitsCpuMoe()
    {
        var resolver = BuildResolver(Profile(64 * Gb, 32 * Gb, vramKnown: true), processBudget: 32 * Gb, facts: Qwen36MoeFacts());
        var stable = await ResolveChatAsync(resolver);

        // An earlier resident launch hit an OOM: its slot drop sticks at the stable window.
        AssertEx.True(resolver.TryDownTierAfterOutOfMemory(stable, out var slotDrop));
        AssertEx.True(resolver.TryPlaceWithinLiveBudget(stable, Live(12 * Gb), PlacementStage.BeforeLadder, out var placed));
        AssertEx.True(resolver.TryCommitAdmissionAllocation(placed, out var admitted));
        AssertEx.Equal(slotDrop.ProcessContextTokens, admitted.ProcessContextTokens);
        AssertEx.Equal(slotDrop.ChatSlots, admitted.ChatSlots);

        AssertEx.True(resolver.TryGetEffectiveCommittedAllocation(admitted, out var effective));

        AssertEx.Equal(admitted, effective);
        var plan = await ExplorePolicy().ResolveAsync(ModelRole.Chat, GpuVariant.Cuda, ResolvedLaunchArguments.Explore(), effective, CancellationToken.None);
        AssertEx.True(plan.CpuMoe, "an equal out-of-memory window must not replace the admitted expert offload with a resident placement.");
    }

    [Test]
    public async Task Resolve_FrozenAllExpertOverride_IsPricedAsOffload()
    {
        // A profile frozen from a --cpu-moe explore: the 35B-A3B fits resident at the stable budget, so today's booking ignored the -ot.
        var resolver = BuildResolver(Profile(64 * Gb, 32 * Gb, vramKnown: true), processBudget: 32 * Gb, facts: Qwen36MoeFacts());
        var today = await ResolveReplayAsync(resolver, ResolvedLaunchArguments.Replay(ctxSize: 16384, nGpuLayers: -2));

        var offload = await ResolveReplayAsync(resolver, ResolvedLaunchArguments.Replay(ctxSize: 16384, nGpuLayers: -2, overrideTensor: AllExpertsOverride));

        AssertEx.Equal(ProcessPlacementMode.GpuResident, today.Placement);
        AssertEx.Equal(ProcessPlacementMode.ExpertOffload, offload.Placement);
        AssertEx.True(offload.Footprint.GpuBytes is > 0 && offload.Footprint.GpuBytes < today.Footprint.GpuBytes,
            $"the experts leave the GPU: {offload.Footprint.GpuBytes / Mib} MiB against {today.Footprint.GpuBytes / Mib} MiB resident.");
        AssertEx.True(offload.Footprint.RamBytes >= Qwen36MoeFacts().FileSizeBytes, "the memory-mapped file backs the experts in system RAM.");
    }

    [Test]
    public async Task Resolve_FrozenPartialExpertOverride_NeverBelowTodayOnEitherAxis()
    {
        var resolver = BuildResolver(Profile(64 * Gb, 32 * Gb, vramKnown: true), processBudget: 32 * Gb, facts: Qwen36MoeFacts());
        var today = await ResolveReplayAsync(resolver, ResolvedLaunchArguments.Replay(ctxSize: 16384, nGpuLayers: -2));

        var partial = await ResolveReplayAsync(resolver, ResolvedLaunchArguments.Replay(ctxSize: 16384, nGpuLayers: -2, overrideTensor: PartialExpertsOverride));

        AssertEx.Equal(today.Footprint.GpuBytes, partial.Footprint.GpuBytes);
        AssertEx.True(partial.Footprint.RamBytes > today.Footprint.RamBytes && partial.Footprint.RamBytes < Qwen36MoeFacts().FileSizeBytes,
            $"the pinned experts are booked in RAM, got {partial.Footprint.RamBytes / Mib} MiB.");
    }

    [Test]
    public async Task Resolve_FrozenPartialExpertOverride_OverAnExpertOffloadBooking_BooksTheStableHybridShare()
    {
        // At a 12 GiB budget the 35B-A3B books expert offload; a replay pinning only block 14 emits no --cpu-moe, so every
        // other block's experts load on the GPU.
        var resolver = BuildResolver(Profile(64 * Gb, 12 * Gb, vramKnown: true), processBudget: 12 * Gb, facts: Qwen36MoeFacts());
        var today = await ResolveReplayAsync(resolver, ResolvedLaunchArguments.Replay(ctxSize: 16384, nGpuLayers: -2));

        var partial = await ResolveReplayAsync(resolver, ResolvedLaunchArguments.Replay(ctxSize: 16384, nGpuLayers: -2, overrideTensor: PartialExpertsOverride));

        AssertEx.Equal(ProcessPlacementMode.ExpertOffload, today.Placement);
        AssertEx.Equal(ProcessPlacementMode.Hybrid, partial.Placement);
        AssertEx.True(partial.Footprint.GpuBytes >= UsableGpuBudget(12 * Gb) && partial.Footprint.GpuBytes > today.Footprint.GpuBytes,
            $"the unpinned experts take the stable Hybrid share, got {partial.Footprint.GpuBytes / Mib} MiB against {today.Footprint.GpuBytes / Mib} MiB offloaded.");
        AssertEx.True(partial.Footprint.RamBytes >= today.Footprint.RamBytes,
            $"RAM never drops below the expert-offload booking's expert bytes, got {partial.Footprint.RamBytes / Mib} MiB.");
    }

    [Test]
    [Arguments(32)]
    [Arguments(20)]
    [Arguments(0)]
    public async Task Resolve_FrozenPartialOrZeroGpuLayers_RamCoversWeightsAndKv(int gpuLayers)
    {
        // 32 is the block count: full offload is block count + 1 (the output layer counts), so -ngl 32 leaves block 0 on the CPU.
        // A dense 8B that fits resident: today's booking is its full estimate on the GPU and nothing in RAM.
        var resolver = BuildResolver(Profile(64 * Gb, 32 * Gb, vramKnown: true), processBudget: 32 * Gb);
        var today = await ResolveReplayAsync(resolver, ResolvedLaunchArguments.Replay(ctxSize: 8192, nGpuLayers: -2));

        var partial = await ResolveReplayAsync(resolver, ResolvedLaunchArguments.Replay(ctxSize: 8192, nGpuLayers: gpuLayers));

        AssertEx.Equal(ProcessPlacementMode.GpuResident, today.Placement);
        AssertEx.Equal(today.Footprint.GpuBytes, partial.Footprint.GpuBytes);
        AssertEx.Equal(today.Footprint.GpuBytes, partial.Footprint.RamBytes);
    }

    [Test]
    public async Task Resolve_FrozenAllExpertPlusPartialNgl_TreatedAsPartial()
    {
        var resolver = BuildResolver(Profile(64 * Gb, 32 * Gb, vramKnown: true), processBudget: 32 * Gb, facts: Qwen36MoeFacts());
        var today = await ResolveReplayAsync(resolver, ResolvedLaunchArguments.Replay(ctxSize: 16384, nGpuLayers: -2));

        var mixed = await ResolveReplayAsync(resolver, ResolvedLaunchArguments.Replay(ctxSize: 16384, nGpuLayers: 10, overrideTensor: AllExpertsOverride));

        AssertEx.Equal(today.Placement, mixed.Placement);
        AssertEx.Equal(today.Footprint.GpuBytes, mixed.Footprint.GpuBytes);
        AssertEx.Equal(today.Footprint.GpuBytes, mixed.Footprint.RamBytes);
    }

    [Test]
    public async Task Resolve_FrozenNullBlockCount_ExplicitNglIsPartial()
    {
        var resolver = BuildResolver(Profile(64 * Gb, 32 * Gb, vramKnown: true), processBudget: 32 * Gb, facts: Facts(blockCount: null));
        var today = await ResolveReplayAsync(resolver, ResolvedLaunchArguments.Replay(ctxSize: 8192, nGpuLayers: -2));

        var explicitLayers = await ResolveReplayAsync(resolver, ResolvedLaunchArguments.Replay(ctxSize: 8192, nGpuLayers: 99));

        AssertEx.Equal(today.Footprint.GpuBytes, explicitLayers.Footprint.GpuBytes);
        AssertEx.Equal(today.Footprint.GpuBytes, explicitLayers.Footprint.RamBytes);
    }

    [Test]
    [Arguments(-2)]
    [Arguments(33)]
    [Arguments(99)]
    public async Task Resolve_FrozenWithoutOverride_IsUnchanged(int gpuLayers)
    {
        var resolver = BuildResolver(Profile(64 * Gb, 32 * Gb, vramKnown: true), processBudget: 32 * Gb);
        var unset = await ResolveReplayAsync(resolver, ResolvedLaunchArguments.Replay(ctxSize: 8192));

        var full = await ResolveReplayAsync(resolver, ResolvedLaunchArguments.Replay(ctxSize: 8192, nGpuLayers: gpuLayers));

        AssertEx.Equal(ProcessPlacementMode.GpuResident, full.Placement);
        AssertEx.Equal(unset.Footprint, full.Footprint);
        AssertEx.Equal(expected: 0L, full.Footprint.RamBytes);
    }

    private static async Task<ProcessContextAllocation> ResolveReplayAsync(ProcessContextAllocationResolver resolver, ResolvedLaunchArguments replay) =>
        AssertEx.NotNull(await resolver.ResolveAsync(Model, ModelRole.Chat, GpuVariant.Cuda, replay, CancellationToken.None));

    private static async Task<ProcessContextAllocation> ResolveChatAsync(ProcessContextAllocationResolver resolver) =>
        AssertEx.NotNull(await resolver.ResolveAsync(Model, ModelRole.Chat, GpuVariant.Cuda, ResolvedLaunchArguments.Explore(), CancellationToken.None));

    [Test]
    public async Task ExpertCache_RequiresMeasuredHeadroomAndSurvivesSafeRetry()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows())
        {
            Skip.Test("Direct expert reads require a Linux or Windows GPU runtime.");
        }

        var resolver = BuildResolver(Profile(16 * Gb, 12 * Gb, vramKnown: true), processBudget: 12 * Gb, facts: Qwen36MoeFacts(17 * Gb));
        var stable = await ResolveChatAsync(resolver);
        var live = new LiveBudget
        {
            GlobalFreeGpuBytes = 12 * Gb,
            ReservedGpuBytes = Gb,
            AvailableRamBytes = 12 * Gb,
            ReservedRamBytes = 2 * Gb
        };
        AssertEx.True(resolver.TryPlaceWithinLiveBudget(stable, live, PlacementStage.AfterLadder, out var cached));
        AssertEx.True(cached.IsTransient && cached.RequiresMappedExperts);
        AssertEx.True(cached.MoeCacheMiB is > 0 && cached.Footprint.GpuBytes <= UsableGpuBudget(11 * Gb));
        AssertEx.True(cached.Footprint.RamBytes <= UsableRamBudget(10 * Gb));
        AssertEx.False(resolver.TryPlaceWithinLiveBudget(stable, Live(Gb), PlacementStage.AfterLadder, out _));
        AssertEx.Null((await ResolveChatAsync(resolver)).MoeCacheMiB);

        var args = ResolvedLaunchArguments.Explore();
        var plan = await ExplorePolicy().ResolveAsync(ModelRole.Chat, GpuVariant.Cuda, args, cached, CancellationToken.None);
        var spec = LlamaServerLaunchArgumentComposer.BuildLaunchSpec(new LlamaServerProcessSupervisor.ProcessKey(Model, ModelRole.Chat),
            "/opt/llama/llama-server", "/models/test.gguf", 8080, GpuVariant.Cuda, args, chatCacheReuse: 0, plan: plan.WithoutKvCacheQuantization());
        var projection = AssertEx.NotNull(LlamaServerLaunchProjection.FromArgumentsOrNull(spec.Arguments));
        AssertEx.True(projection.CpuMoe);
        AssertEx.Equal(cached.MoeCacheMiB, projection.MoeCacheMiB);
        AssertEx.Contains(spec.Arguments, "--load-mode");
        AssertEx.Contains(spec.Arguments, "mmap");
    }

    private static LiveBudget Live(long globalFree) =>
        new()
        {
            GlobalFreeGpuBytes = globalFree,
            ReservedGpuBytes = 0,
            AvailableRamBytes = 60 * Gb,
            ReservedRamBytes = 0
        };

    private static LlamaServerLaunchPolicy ExplorePolicy() =>
        new(new LlamaServerLaunchPolicyOptions(), new FakeLaunchFallbackStore());

    private static GgufModelFootprintFacts PooledReceiptFacts(string model) =>
        model switch
        {
            "nomic-embed-text-v1.5 F16" => Facts(quant: "F16",
                contextLength: 2048,
                fileSizeBytes: 274_290_560,
                paramCount: null,
                blockCount: 12,
                attentionHeadCount: 12,
                attentionHeadCountKv: null,
                embeddingLength: 768),
            "bge-reranker-v2-m3 Q4_K_M" => Facts(quant: "Q4_K_M",
                contextLength: 8192,
                fileSizeBytes: 438_376_864,
                paramCount: null,
                blockCount: 24,
                attentionHeadCount: 16,
                attentionHeadCountKv: null,
                embeddingLength: 1024),
            _ => throw new ArgumentOutOfRangeException(nameof(model), model, "No receipt facts for this model.")
        };

    private static ProcessContextAllocationResolver BuildResolver(HardwareProfile profile,
        long? processBudget = null,
        GgufModelFootprintFacts? facts = null,
        LlamaServerLaunchPolicyOptions? options = null,
        IRuntimeDeviceAudit? audit = null,
        bool liveShareHybrid = false)
    {
        var store = Substitute.For<IGgufModelStore>();
        store.ResolveModelFootprintFactsAsync(Model, Arg.Any<CancellationToken>())
             .Returns(Task.FromResult<GgufModelFootprintFacts?>(facts ?? Facts()));

        if (audit is null)
        {
            audit = Substitute.For<IRuntimeDeviceAudit>();
            audit.GetEffectiveProfileAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>())
                 .Returns(Task.FromResult(profile));
        }

        var probe = Substitute.For<IProcessVramBudgetProbe>();
        probe.GetProcessBudgetBytesOrNullAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
             .Returns(Task.FromResult(processBudget));

        return new ProcessContextAllocationResolver(store,
            audit,
            probe,
            new MemoryFitEstimator(),
            options ?? new LlamaServerLaunchPolicyOptions(),
            liveShareHybrid);
    }

    private static GgufModelFootprintFacts Facts(string quant = "Q4_K_M",
        long contextLength = 131072,
        long? expertCount = null,
        long? expertUsedCount = null,
        long fileSizeBytes = 5 * Gb,
        long? paramCount = 8_000_000_000,
        long? blockCount = 32,
        long? attentionHeadCount = 32,
        long? attentionHeadCountKv = 8,
        long? embeddingLength = 4096,
        long? attentionKeyLengthMla = null,
        long? attentionValueLengthMla = null,
        long? totalKvHeads = null) =>
        new()
        {
            Quant = quant,
            FileSizeBytes = fileSizeBytes,
            ParamCount = paramCount,
            BlockCount = blockCount,
            AttentionHeadCount = attentionHeadCount,
            AttentionHeadCountKV = attentionHeadCountKv,
            TotalKvHeads = totalKvHeads,
            EmbeddingLength = embeddingLength,
            ContextLength = contextLength,
            ContentIdentity = "sha256:model",
            Architecture = expertCount is > 0 ? "qwen3moe" : "llama",
            ExpertCount = expertCount,
            ExpertUsedCount = expertUsedCount,
            AttentionKeyLengthMla = attentionKeyLengthMla,
            AttentionValueLengthMla = attentionValueLengthMla
        };

    // A dense 70B at Q4_K_M: 39.4 GB of weights (36.67 GiB) over 80 layers with GQA (8 kv-heads, head_dim 128). Nothing
    // this size fits a 16 GiB / 32 GiB desktop, which is exactly the point — it exercises the exhausted-tier-walk path.
    private static GgufModelFootprintFacts SeventyBillionParameterFacts() =>
        Facts(paramCount: 70_000_000_000,
            fileSizeBytes: (long)(70_000_000_000 * MemoryFitEstimator.BytesPerWeight("Q4_K_M")),
            blockCount: 80,
            attentionHeadCount: 64,
            attentionHeadCountKv: 8,
            embeddingLength: 8192);

    // Qwen3.8-27B UD-Q4_K_M-like: weights = file size, 65 blocks (64 + MTP) of which every 4th is attention. With these the resolver books
    // 24,093 MiB at 65,536 two-slot and 21,656 MiB at 32,768 two-slot, the figures the live admission logged.
    private static GgufModelFootprintFacts Qwen38DenseFacts() =>
        new()
        {
            Quant = "UD-Q4_K_M",
            FileSizeBytes = 16_464_440_224,
            ParamCount = null,
            BlockCount = 65,
            AttentionHeadCount = 24,
            AttentionHeadCountKV = 4,
            EmbeddingLength = 5120,
            ContextLength = 262144,
            AttentionKeyLength = 256,
            AttentionValueLength = 256,
            FullAttentionInterval = 4,
            ContentIdentity = "sha256:qwen38-27b",
            Architecture = "qwen35"
        };

    // The real unsloth Qwen3.6-35B-A3B UD-Q4_K_M header: no general.parameter_count (weights = file size), 40 blocks of which every 4th is attention.
    private static GgufModelFootprintFacts Qwen36MoeFacts(long? expertBytes = null) =>
        new()
        {
            Quant = "UD-Q4_K_M",
            FileSizeBytes = 22_134_528_992,
            ParamCount = null,
            BlockCount = 40,
            AttentionHeadCount = 16,
            AttentionHeadCountKV = 2,
            EmbeddingLength = 2048,
            ContextLength = 262144,
            AttentionKeyLength = 256,
            AttentionValueLength = 256,
            FullAttentionInterval = 4,
            ExpertWeightBytes = expertBytes,
            ContentIdentity = "sha256:qwen36-35b-a3b",
            Architecture = "qwen35moe",
            ExpertCount = 256,
            ExpertUsedCount = 8
        };

    private static long UsableGpuBudget(long total) =>
        Math.Max(0, total - Math.Max(LlamaServerLaunchPolicyOptions.MinimumGpuReserveBytes,
            (long)(total * new LlamaServerLaunchPolicyOptions().GpuReserveFraction)));

    private static long UsableRamBudget(long total) =>
        Math.Max(0, total - Math.Max(LlamaServerLaunchPolicyOptions.MinimumRamReserveBytes,
            (long)(total * LlamaServerLaunchPolicyOptions.DefaultRamReserveFraction)));

    private static HardwareProfile Profile(long ram, long vram, bool vramKnown) =>
        new()
        {
            TotalRamBytes = ram,
            AvailableRamBytes = ram,
            VramBytes = vram,
            AvailableVramBytes = vramKnown ? vram : null,
            VramKnown = vramKnown,
            GpuVendor = vramKnown ? GpuVendor.Nvidia : GpuVendor.Unknown,
            GpuAccelAvailable = vramKnown,
            CpuCores = 16,
            FreeDiskBytes = 500 * Gb
        };
}
