namespace XE_Local_AI_Engine.Tests.ModelFit.Catalog;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using XE_Local_AI_Engine.Client.Services.ModelFit.Catalog;
using XE_Local_AI_Engine.Client.Services.ModelFit.Catalog.Implementation;
using XE_Local_AI_Engine.Client.Services.ModelFit.Fit;
using XE_Local_AI_Engine.Providers.Abstractions.Capabilities;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     <see cref="CatalogRecommendationService" />: use-case + arch-tag filtering, the Recommended/CanRun split, the
///     tier → fit-class → quant → recency → id ranking order, and the MoE expert-offload path.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class CatalogRecommendationServiceTests
{
    private const long Gb = 1024L * 1024 * 1024;

    [Test]
    public async Task BuildRecommendationsAsync_FiltersByUseCase()
    {
        var entries = new[]
        {
            Entry("chat-model", useCases: ["chat"], tier: "S"),
            Entry("coding-model", useCases: ["coding"], tier: "S")
        };
        var discovery = DiscoveryReturning(entries, paramCountB: 1);
        var service = BuildService(entries, discovery, installedTag: "b9692");

        var result = await service.BuildRecommendationsAsync("coding", "Q4_K_M", ctxTarget: 8192, GpuProfile(64 * Gb), Empty, CancellationToken.None);

        var allIds = result.Recommended.Concat(result.CanRun).Select(c => c.Entry.Id).ToList();
        AssertEx.True(allIds.Contains("coding-model"));
        AssertEx.False(allIds.Contains("chat-model"), "a chat-only entry must not appear for the coding use-case.");
    }

    [Test]
    public async Task BuildRecommendationsAsync_ExcludesEntry_WhenArchGateFails()
    {
        var entries = new[]
        {
            Entry("too-new", useCases: ["general"], tier: "S", minLlamaCppTag: "b9999")
        };
        var discovery = DiscoveryReturning(entries, paramCountB: 1);
        var service = BuildService(entries, discovery, installedTag: "b9000");

        var result = await service.BuildRecommendationsAsync(useCase: null, "Q4_K_M", ctxTarget: 8192, GpuProfile(64 * Gb), Empty, CancellationToken.None);

        AssertEx.Empty(result.Recommended);
        AssertEx.Empty(result.CanRun);
    }

    [Test]
    public async Task BuildRecommendationsAsync_SplitsRecommendedVsCanRun()
    {
        // A roomy 64GB budget: a 1B model fits with headroom at Q4_K_M (Recommended); a huge 60B model fits only at a
        // sub-Q4 quant (CanRun).
        var entries = new[]
        {
            Entry("small", useCases: ["general"], tier: "A"),
            Entry("huge", useCases: ["general"], tier: "A")
        };
        var discovery = Substitute.For<IHuggingFaceGgufDiscovery>();
        discovery.InspectRepoAsync("org/small-GGUF", Arg.Any<CancellationToken>())
                 .Returns(Task.FromResult(Detail("org/small-GGUF", File("Q4_K_M", paramCountB: 1))));
        discovery.InspectRepoAsync("org/huge-GGUF", Arg.Any<CancellationToken>())
                 .Returns(Task.FromResult(Detail("org/huge-GGUF", File("Q3_K_M", paramCountB: 60))));

        var service = BuildService(entries, discovery, installedTag: "b9692");

        var result = await service.BuildRecommendationsAsync(useCase: null, "Q4_K_M", ctxTarget: 8192, GpuProfile(64 * Gb), Empty, CancellationToken.None);

        AssertEx.ContainsSingle(result.Recommended, c => c.Entry.Id == "small");
        AssertEx.ContainsSingle(result.CanRun, c => c.Entry.Id == "huge");
    }

    [Test]
    public async Task BuildRecommendationsAsync_OrdersByTierThenQuantThenRecencyThenId()
    {
        // Two S-tier entries with identical fit-class and quant: the newer releaseDate must rank first even though its
        // id ("zzz") loses the ordinal id tie-break — proving the recency step outranks the id tie-break. A B-tier
        // entry with an otherwise-better fit must still rank LAST — proving tier dominates.
        var entries = new[]
        {
            Entry("b-tier", useCases: ["general"], tier: "B", releaseDate: "2026-06-01"),
            Entry("aaa", useCases: ["general"], tier: "S", releaseDate: "2020-01-01"),
            Entry("zzz", useCases: ["general"], tier: "S", releaseDate: "2026-01-01")
        };
        var discovery = DiscoveryReturning(entries, paramCountB: 1);
        var service = BuildService(entries, discovery, installedTag: "b9692");

        var result = await service.BuildRecommendationsAsync(useCase: null, "Q4_K_M", ctxTarget: 8192, GpuProfile(64 * Gb), Empty, CancellationToken.None);

        var ids = result.Recommended.Select(c => c.Entry.Id).ToList();
        AssertEx.Equal("zzz", ids[0]);
        AssertEx.Equal("aaa", ids[1]);
        AssertEx.Equal("b-tier", ids[2]);
    }

    [Test]
    public async Task BuildRecommendationsAsync_MoeEntry_ResolvesToExpertOffload_WhenResidentDoesNotFit()
    {
        // A 30B-A3B MoE model that does NOT fit resident in a 16GB budget but DOES fit with experts offloaded to RAM.
        var entries = new[]
        {
            Entry("moe-model", useCases: ["general"], tier: "S", totalParamsB: 30, activeParamsB: 3, moe: true)
        };
        var discovery = Substitute.For<IHuggingFaceGgufDiscovery>();
        discovery.InspectRepoAsync("org/moe-model-GGUF", Arg.Any<CancellationToken>())
                 .Returns(Task.FromResult(Detail("org/moe-model-GGUF", File("Q4_K_M", paramCountB: 30))));

        var service = BuildService(entries, discovery, installedTag: "b9692");

        var result = await service.BuildRecommendationsAsync(useCase: null,
            "Q4_K_M",
            ctxTarget: 8192,
            GpuProfile(16 * Gb),
            Empty,
            CancellationToken.None);

        var all = result.Recommended.Concat(result.CanRun).ToList();
        AssertEx.ContainsSingle(all, c => c.Entry.Id == "moe-model");
        var candidate = all.Single(c => c.Entry.Id == "moe-model");
        AssertEx.Equal(MoeFitVerdict.FitsWithExpertOffload, candidate.Estimate.MoeVerdict);
        AssertEx.True(candidate.Estimate.ExpertsOffloaded);
    }

    [Test]
    public async Task BuildRecommendationsAsync_MarksInstalledFromInstalledKeys()
    {
        var entries = new[]
        {
            Entry("installed-model", useCases: ["general"], tier: "S")
        };
        var discovery = DiscoveryReturning(entries, paramCountB: 1);
        var service = BuildService(entries, discovery, installedTag: "b9692");
        var installed = new HashSet<string>(StringComparer.Ordinal)
        {
            "org/installed-model-GGUF:Q4_K_M"
        };

        var result = await service.BuildRecommendationsAsync(useCase: null, "Q4_K_M", ctxTarget: 8192, GpuProfile(64 * Gb), installed, CancellationToken.None);

        AssertEx.True(result.Recommended.Single(c => c.Entry.Id == "installed-model").IsInstalled);
    }

    [Test]
    public async Task BuildRecommendationsAsync_CarriesTheRepoGatedFlag()
    {
        var entries = new[]
        {
            Entry("gated-model", useCases: ["general"], tier: "S"),
            Entry("open-model", useCases: ["general"], tier: "S")
        };
        var discovery = Substitute.For<IHuggingFaceGgufDiscovery>();
        discovery.InspectRepoAsync("org/gated-model-GGUF", Arg.Any<CancellationToken>())
                 .Returns(Task.FromResult(new GgufRepoDetail
                 {
                     RepoId = "org/gated-model-GGUF",
                     IsGated = true,
                     License = "gemma",
                     Files = [File("Q4_K_M", paramCountB: 1)]
                 }));
        discovery.InspectRepoAsync("org/open-model-GGUF", Arg.Any<CancellationToken>())
                 .Returns(Task.FromResult(Detail("org/open-model-GGUF", File("Q4_K_M", paramCountB: 1))));
        var service = BuildService(entries, discovery, installedTag: "b9692");

        var result = await service.BuildRecommendationsAsync(useCase: null, "Q4_K_M", ctxTarget: 8192, GpuProfile(64 * Gb), Empty, CancellationToken.None);

        var all = result.Recommended.Concat(result.CanRun).ToList();
        AssertEx.True(all.Single(c => c.Entry.Id == "gated-model").IsGated);
        AssertEx.False(all.Single(c => c.Entry.Id == "open-model").IsGated);
    }

    [Test]
    public async Task BuildRecommendationsAsync_CompleteMetadata_ProducesQ8KvQuantAdvisoryBelowFp16()
    {
        // Complete header metadata + a model that fits at fp16: the advisory is present, computed at Q8_0, needs flash
        // attention, and its estimate is strictly below the fp16 estimate (the quantized KV cache is the only difference).
        var entries = new[]
        {
            Entry("fits-model", useCases: ["general"], tier: "S")
        };
        var discovery = DiscoveryReturning(entries, paramCountB: 1);
        var service = BuildService(entries, discovery, installedTag: "b9692");

        var result = await service.BuildRecommendationsAsync(useCase: null, "Q4_K_M", ctxTarget: 8192, GpuProfile(64 * Gb), Empty, CancellationToken.None);

        var candidate = result.Recommended.Single(c => c.Entry.Id == "fits-model");
        var advisory = AssertEx.NotNull(candidate.KvQuantAdvisory);
        AssertEx.Equal(KvCacheQuant.Q8_0, advisory.Quant);
        AssertEx.True(advisory.RequiresFlashAttention, "a quantized KV cache always requires flash attention.");
        AssertEx.True(advisory.Fits, "the advisory should still fit when the fp16 estimate fits with headroom.");
        AssertEx.True(advisory.EstimatedBytes < candidate.Estimate.EstimatedBytes,
            "the Q8_0 KV cache must lower the estimate below the fp16 estimate.");
    }

    [Test]
    public async Task BuildRecommendationsAsync_IncompleteMetadata_OmitsKvQuantAdvisory()
    {
        // A file whose header lacks BlockCount (so the KV term is 0): the candidate still surfaces (param-count drives the
        // weights term and it fits), but the KV-quant advisory is suppressed because the "savings" would be nil/misleading.
        var entries = new[]
        {
            Entry("no-blocks-model", useCases: ["general"], tier: "S")
        };
        var discovery = Substitute.For<IHuggingFaceGgufDiscovery>();
        discovery.InspectRepoAsync("org/no-blocks-model-GGUF", Arg.Any<CancellationToken>())
                 .Returns(Task.FromResult(Detail("org/no-blocks-model-GGUF", File("Q4_K_M", paramCountB: 1, blockCount: null))));
        var service = BuildService(entries, discovery, installedTag: "b9692");

        var result = await service.BuildRecommendationsAsync(useCase: null, "Q4_K_M", ctxTarget: 8192, GpuProfile(64 * Gb), Empty, CancellationToken.None);

        var candidate = result.Recommended.Concat(result.CanRun).Single(c => c.Entry.Id == "no-blocks-model");
        AssertEx.Null(candidate.KvQuantAdvisory, "an incomplete-metadata file must not carry a KV-quant advisory.");
    }

    [Test]
    public async Task BuildRecommendationsAsync_DoesNotFitAtFp16_ProducesNoCandidate_EvenIfQ8WouldFit()
    {
        // A large-KV dense model that overflows a 4.5GB budget at fp16 (~5.8GB) but would fit with a Q8_0 KV cache
        // (~3.6GB). Membership is fp16-only, so the candidate must still be excluded — the advisory never rescues it.
        var entries = new[]
        {
            Entry("big-kv-model", useCases: ["general"], tier: "S")
        };
        var discovery = Substitute.For<IHuggingFaceGgufDiscovery>();
        discovery.InspectRepoAsync("org/big-kv-model-GGUF", Arg.Any<CancellationToken>())
                 .Returns(Task.FromResult(Detail("org/big-kv-model-GGUF",
                     File("Q4_K_M", paramCountB: 1, blockCount: 32, attentionHeadCount: 32, attentionHeadCountKV: 8, embeddingLength: 4096))));
        var service = BuildService(entries, discovery, installedTag: "b9692");

        var result = await service.BuildRecommendationsAsync(useCase: null, "Q4_K_M", ctxTarget: 32768, GpuProfile((long)(4.5 * Gb)), Empty, CancellationToken.None);

        AssertEx.Empty(result.Recommended);
        AssertEx.Empty(result.CanRun);
    }

    [Test]
    public async Task Ranking_KvBytesTiebreak_OnlyAppliesWithinEqualTierFitAndQuant()
    {
        // Two S-tier entries, same fit class and same quant, so the KV-bytes clause is the first step that can separate
        // them. "cheap-kv" is given the OLDER release date and the later id, i.e. it loses BOTH steps below the
        // tiebreak — so it can only rank first through its smaller KV term. The B-tier entry has the smallest KV term
        // of the three and must still rank LAST, proving the clause cannot reorder rows that differ above it.
        var entries = new[]
        {
            Entry("b-tier", useCases: ["general"], tier: "B", releaseDate: "2026-06-01"),
            Entry("aaa-expensive-kv", useCases: ["general"], tier: "S", releaseDate: "2026-06-01"),
            Entry("zzz-cheap-kv", useCases: ["general"], tier: "S", releaseDate: "2020-01-01")
        };
        var discovery = Substitute.For<IHuggingFaceGgufDiscovery>();
        discovery.InspectRepoAsync("org/b-tier-GGUF", Arg.Any<CancellationToken>())
                 .Returns(Task.FromResult(Detail("org/b-tier-GGUF", File("Q4_K_M", paramCountB: 1, attentionHeadCountKV: 1))));
        discovery.InspectRepoAsync("org/aaa-expensive-kv-GGUF", Arg.Any<CancellationToken>())
                 .Returns(Task.FromResult(Detail("org/aaa-expensive-kv-GGUF", File("Q4_K_M", paramCountB: 1, attentionHeadCountKV: 4))));
        discovery.InspectRepoAsync("org/zzz-cheap-kv-GGUF", Arg.Any<CancellationToken>())
                 .Returns(Task.FromResult(Detail("org/zzz-cheap-kv-GGUF", File("Q4_K_M", paramCountB: 1, attentionHeadCountKV: 2))));
        var service = BuildService(entries, discovery, installedTag: "b9692");

        var result = await service.BuildRecommendationsAsync(useCase: null, "Q4_K_M", ctxTarget: 8192, GpuProfile(64 * Gb), Empty, CancellationToken.None);

        var ids = result.Recommended.Select(c => c.Entry.Id).ToList();
        AssertEx.Equal("zzz-cheap-kv", ids[0]);
        AssertEx.Equal("aaa-expensive-kv", ids[1]);
        AssertEx.Equal("b-tier", ids[2]);

        var cheap = result.Recommended.Single(c => c.Entry.Id == "zzz-cheap-kv");
        var expensive = result.Recommended.Single(c => c.Entry.Id == "aaa-expensive-kv");
        AssertEx.True(cheap.KvBytesPerTokenAtCtx < expensive.KvBytesPerTokenAtCtx,
            "the tiebreak is only meaningful if the two candidates really do carry different KV costs per token.");
    }

    [Test]
    public async Task BuildRecommendationsAsync_CompleteMetadata_CarriesKvBytesPerTokenAndTheArchTag()
    {
        // The default helper geometry is 4 layers × 2 KV heads over 4 query heads, i.e. GQA. At Q8_0 (1 byte/element)
        // one token costs layers · kv_heads · (key_dim + value_dim) = 4 · 2 · (4 + 4) = 64 bytes, with head_dim derived
        // as embedding_length / n_heads = 16 / 4. Pinning the arithmetic keeps the figure honest, not merely present.
        var entries = new[]
        {
            Entry("fits-model", useCases: ["general"], tier: "S")
        };
        var discovery = DiscoveryReturning(entries, paramCountB: 1);
        var service = BuildService(entries, discovery, installedTag: "b9692");

        var result = await service.BuildRecommendationsAsync(useCase: null, "Q4_K_M", ctxTarget: 8192, GpuProfile(64 * Gb), Empty, CancellationToken.None);

        var candidate = result.Recommended.Single(c => c.Entry.Id == "fits-model");
        AssertEx.Equal(expected: 64L, candidate.KvBytesPerTokenAtCtx!.Value);
        AssertEx.Equal(AttentionArchTag.Gqa, candidate.AttentionArchTag);
    }

    [Test]
    public async Task PerLayerKvHeads_PriceBothTheRecommendationAndTheQuantizedAdvisory()
    {
        var entry = Entry("hybrid", useCases: ["general"], tier: "S");
        var file = File("Q4_K_M", paramCountB: 1, attentionHeadCountKV: null, totalKvHeads: 3);

        var result = await RecommendSingleFileAsync(entry, file);

        var candidate = result.Recommended.Single();
        AssertEx.Equal(24L, candidate.KvBytesPerTokenAtCtx);
        var advisory = AssertEx.NotNull(candidate.KvQuantAdvisory);
        AssertEx.True(advisory.EstimatedBytes < candidate.Estimate.EstimatedBytes);
    }

    [Test]
    public async Task BuildRecommendationsAsync_IncompleteMetadata_OmitsKvBytesPerTokenButStillTags()
    {
        // No BlockCount ⇒ the KV term cannot be sized ⇒ null, so the candidate sorts LAST on the tiebreak rather than
        // winning it with a zero. The arch tag is still decidable from the head counts alone.
        var entries = new[]
        {
            Entry("no-blocks-model", useCases: ["general"], tier: "S")
        };
        var discovery = Substitute.For<IHuggingFaceGgufDiscovery>();
        discovery.InspectRepoAsync("org/no-blocks-model-GGUF", Arg.Any<CancellationToken>())
                 .Returns(Task.FromResult(Detail("org/no-blocks-model-GGUF", File("Q4_K_M", paramCountB: 1, blockCount: null))));
        var service = BuildService(entries, discovery, installedTag: "b9692");

        var result = await service.BuildRecommendationsAsync(useCase: null, "Q4_K_M", ctxTarget: 8192, GpuProfile(64 * Gb), Empty, CancellationToken.None);

        var candidate = result.Recommended.Concat(result.CanRun).Single(c => c.Entry.Id == "no-blocks-model");
        AssertEx.Null(candidate.KvBytesPerTokenAtCtx, "an unsizeable KV term must be null, never zero.");
        AssertEx.Equal(AttentionArchTag.Gqa, candidate.AttentionArchTag);
    }

    [Test]
    public async Task BuildRecommendationsAsync_FailedOrTimedOutInspections_AreNamedInOneWarning_ButANonFittingEntryIsNot()
    {
        var entries = new[]
        {
            Entry("broken", useCases: ["general"], tier: "S", displayName: "Zeta Broken"),
            Entry("timed-out", useCases: ["general"], tier: "S", displayName: "Alpha Timed Out"),
            Entry("too-big", useCases: ["general"], tier: "S"),
            Entry("fine", useCases: ["general"], tier: "S")
        };
        var discovery = Substitute.For<IHuggingFaceGgufDiscovery>();
        discovery.InspectRepoAsync("org/broken-GGUF", Arg.Any<CancellationToken>())
                 .Returns(Task.FromException<GgufRepoDetail>(new HttpRequestException("hub unreachable")));
        // The per-repo timeout surfaces as a cancellation the caller did not request.
        discovery.InspectRepoAsync("org/timed-out-GGUF", Arg.Any<CancellationToken>())
                 .Returns(Task.FromException<GgufRepoDetail>(new OperationCanceledException()));
        discovery.InspectRepoAsync("org/too-big-GGUF", Arg.Any<CancellationToken>())
                 .Returns(Task.FromResult(Detail("org/too-big-GGUF", File("Q4_K_M", paramCountB: 2000))));
        discovery.InspectRepoAsync("org/fine-GGUF", Arg.Any<CancellationToken>())
                 .Returns(Task.FromResult(Detail("org/fine-GGUF", File("Q4_K_M", paramCountB: 1))));
        var logger = new RecordingLogger<CatalogRecommendationService>();
        var service = BuildService(entries, discovery, installedTag: "b9692", logger);

        var result = await service.BuildRecommendationsAsync(useCase: null, "Q4_K_M", ctxTarget: 8192, GpuProfile(64 * Gb), Empty, CancellationToken.None);

        AssertEx.Equal("fine", result.Recommended.Concat(result.CanRun).Single().Entry.Id);
        var warnings = logger.Entries.Where(entry => entry.Level == LogLevel.Warning).ToList();
        AssertEx.Equal(1, warnings.Count);
        AssertEx.True(warnings[0].Message.Contains("broken, timed-out", StringComparison.Ordinal), warnings[0].Message);
        AssertEx.False(warnings[0].Message.Contains("too-big", StringComparison.Ordinal), "an entry that only failed to fit is not a skip.");
        // The result names the skipped entries by display name, ordinally, so the advisor page can show them.
        AssertEx.Equal("Alpha Timed Out|Zeta Broken", string.Join('|', result.SkippedEntryNames));
    }

    [Test]
    public async Task BuildRecommendationsAsync_NonFittingEntryAlone_LogsNoWarning()
    {
        var entries = new[]
        {
            Entry("too-big", useCases: ["general"], tier: "S")
        };
        var logger = new RecordingLogger<CatalogRecommendationService>();
        var service = BuildService(entries, DiscoveryReturning(entries, paramCountB: 2000), installedTag: "b9692", logger);

        var result = await service.BuildRecommendationsAsync(useCase: null, "Q4_K_M", ctxTarget: 8192, GpuProfile(64 * Gb), Empty, CancellationToken.None);

        AssertEx.Empty(result.Recommended.Concat(result.CanRun));
        AssertEx.False(logger.Entries.Any(entry => entry.Level == LogLevel.Warning), "a model that does not fit is not an inspection failure.");
        AssertEx.Empty(result.SkippedEntryNames);
    }


    [Test]
    public async Task BuildRecommendationsAsync_UnslothQ4KXlWithHeadroom_IsRecommended()
    {
        var entry = Entry("xl-model", useCases: ["general"], tier: "A");
        var result = await RecommendSingleFileAsync(entry, File("UD-Q4_K_XL", paramCountB: 1));

        AssertEx.ContainsSingle(result.Recommended, c => c.Entry.Id == "xl-model");
        AssertEx.Empty(result.CanRun);
    }

    [Test]
    public async Task BuildRecommendationsAsync_Q4KMCeiling_PrefersUnslothQ4KXlOverTheRepoQ3KXl()
    {
        // The Flint shape: no Q4_K_M, UD-Q3_K_XL and UD-Q4_K_XL both fit. The Q4_K_M ceiling must admit the Q4 _XL sibling
        // instead of walking down to the Q3 file, which would keep the repo under Can run on a roomy machine.
        var entry = Entry("flint-shape", useCases: ["general"], tier: "S");
        var discovery = Substitute.For<IHuggingFaceGgufDiscovery>();
        discovery.InspectRepoAsync(entry.GgufRepo, Arg.Any<CancellationToken>())
                 .Returns(Task.FromResult(Detail(entry.GgufRepo,
                     File("UD-Q3_K_XL", paramCountB: 1),
                     File("UD-Q4_K_XL", paramCountB: 1),
                     File("UD-Q5_K_XL", paramCountB: 1))));
        var service = BuildService([entry], discovery, installedTag: "b9692");

        var result = await service.BuildRecommendationsAsync(useCase: null, "Q4_K_M", ctxTarget: 8192, GpuProfile(64 * Gb), Empty, CancellationToken.None);

        AssertEx.ContainsSingle(result.Recommended, c => c.Entry.Id == "flint-shape");
        AssertEx.Equal("UD-Q4_K_XL", result.Recommended[0].File.Quant);
        AssertEx.Empty(result.CanRun);
    }

    [Test]
    public async Task BuildRecommendationsAsync_QuantizationAwareQ4_0WithHeadroom_IsRecommended()
    {
        var entry = Entry("gemma-4-it-qat-q4_0", useCases: ["general"], tier: "A");
        var result = await RecommendSingleFileAsync(entry, File("Q4_0", paramCountB: 1));

        AssertEx.ContainsSingle(result.Recommended, c => c.Entry.Id == "gemma-4-it-qat-q4_0");
        AssertEx.Empty(result.CanRun);
    }

    [Test]
    public async Task BuildRecommendationsAsync_PlainQ4_0Requant_IsCanRun()
    {
        var entry = Entry("plain-model", useCases: ["general"], tier: "A");
        var result = await RecommendSingleFileAsync(entry, File("Q4_0", paramCountB: 1));

        AssertEx.ContainsSingle(result.CanRun, c => c.Entry.Id == "plain-model");
        AssertEx.Empty(result.Recommended);
    }

    private static Task<CatalogRecommendationResult> RecommendSingleFileAsync(ModelCatalogEntry entry, GgufRepoFile file)
    {
        var discovery = Substitute.For<IHuggingFaceGgufDiscovery>();
        discovery.InspectRepoAsync(entry.GgufRepo, Arg.Any<CancellationToken>())
                 .Returns(Task.FromResult(Detail(entry.GgufRepo, file)));
        var service = BuildService([entry], discovery, installedTag: "b9692");
        return service.BuildRecommendationsAsync(useCase: null, "Q4_K_M", ctxTarget: 8192, GpuProfile(64 * Gb), Empty, CancellationToken.None);
    }

    private static IReadOnlySet<string> Empty { get; } = new HashSet<string>(StringComparer.Ordinal);

    private static ModelCatalogEntry Entry(string id,
        string[] useCases,
        string tier,
        double totalParamsB = 7,
        double? activeParamsB = null,
        bool moe = false,
        string minLlamaCppTag = "b9692",
        string releaseDate = "2026-01-01",
        string? displayName = null)
    {
        return new ModelCatalogEntry(id,
            Family: id,
            DisplayName: displayName ?? id,
            Publisher: "Test",
            GgufRepo: $"org/{id}-GGUF",
            License: "mit",
            tier,
            useCases,
            totalParamsB,
            activeParamsB,
            moe,
            ContextLength: 8192,
            minLlamaCppTag,
            releaseDate,
            Notes: null);
    }

    private static CatalogRecommendationService BuildService(IReadOnlyList<ModelCatalogEntry> entries,
        IHuggingFaceGgufDiscovery discovery,
        string installedTag,
        ILogger<CatalogRecommendationService>? logger = null)
    {
        var document = new ModelCatalogDocument(SchemaVersion: 1, "test", UpdatedAt: null, entries);
        var snapshot = new ModelCatalogSnapshot
        {
            Document = document,
            Source = ModelCatalogSource.Bundled,
            FetchedAtUtc = null,
            SourceUrl = null
        };
        var catalogProvider = Substitute.For<IModelCatalogProvider>();
        catalogProvider.GetCatalogAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(snapshot));

        var updateState = Substitute.For<ILlamaCppUpdateState>();
        updateState.Current.Returns(new LlamaCppUpdateSnapshot
        {
            InstalledTag = installedTag,
            RecommendedTag = null,
            UpstreamLatestTag = null,
            UpdateAvailable = false,
            IsOffline = false,
            CheckedAtUtc = null
        });

        return new CatalogRecommendationService(catalogProvider, discovery, new MemoryFitEstimator(), updateState, logger ?? NullLogger<CatalogRecommendationService>.Instance);
    }

    private static IHuggingFaceGgufDiscovery DiscoveryReturning(IReadOnlyList<ModelCatalogEntry> entries, double paramCountB)
    {
        var discovery = Substitute.For<IHuggingFaceGgufDiscovery>();
        foreach (var entry in entries)
        {
            discovery.InspectRepoAsync(entry.GgufRepo, Arg.Any<CancellationToken>())
                     .Returns(Task.FromResult(Detail(entry.GgufRepo, File("Q4_K_M", paramCountB))));
        }

        return discovery;
    }

    private static GgufRepoDetail Detail(string repoId, params GgufRepoFile[] files)
    {
        return new GgufRepoDetail
        {
            RepoId = repoId,
            IsGated = false,
            License = "mit",
            Files = files
        };
    }

    private static GgufRepoFile File(string quant,
        double paramCountB,
        long? blockCount = 4,
        long? attentionHeadCount = 4,
        long? attentionHeadCountKV = 2,
        long? embeddingLength = 16,
        long? totalKvHeads = null)
    {
        // Default: a small, fits-anywhere geometry (4 layers, 2 kv-heads, embedding 16 over 4 heads) so only param-count
        // drives weights. Callers override the geometry to force a large KV term or to null a header field (insufficient
        // metadata), which drives the KV-quant-advisory tests.
        var paramCount = (long)(paramCountB * 1_000_000_000d);
        return new GgufRepoFile
        {
            FileName = $"model.{quant}.gguf",
            Quant = quant,
            SizeBytes = 1 * Gb,
            Sha256 = null,
            Revision = "main",
            Architecture = "llama",
            QuantType = quant,
            ParamCount = paramCount,
            BlockCount = blockCount,
            AttentionHeadCount = attentionHeadCount,
            AttentionHeadCountKV = attentionHeadCountKV,
            TotalKvHeads = totalKvHeads,
            EmbeddingLength = embeddingLength,
            ContextLength = 8192
        };
    }

    private static HardwareProfile GpuProfile(long vramBytes)
    {
        return new HardwareProfile
        {
            TotalRamBytes = 64 * Gb,
            AvailableRamBytes = 48 * Gb,
            VramBytes = vramBytes,
            VramKnown = true,
            GpuVendor = GpuVendor.Nvidia,
            GpuAccelAvailable = true,
            CpuCores = 16,
            FreeDiskBytes = 500 * Gb
        };
    }
}
