namespace XE_Local_AI_Engine.Tests.Runtimes.Llama;

using System.Net;
using NSubstitute;
using XE_Local_AI_Engine.Client.Persistence;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Inference;
using XE_Local_AI_Engine.Client.Services.Runtimes.Llama;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Providers.LlamaServer.Implementation;
using XE_Local_AI_Engine.Providers.LlamaServer.Options;
using XE_Local_AI_Engine.Tests.Providers.LlamaServer;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     The llama load test over a real supervisor (I2): a pass needs the snapshot's first candidate ready with a matching
///     argv, and the badge reads verified exactly while the stored key equals the current launch's key.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class LlamaCppLoadTestTests
{
    private const string Model = LlamaLoadTestRig.Model;

    private static readonly ResolvedLaunchArguments FrozenReplay = ResolvedLaunchArguments.Replay(ctxSize: 8192,
        nGpuLayers: 32,
        kvTypeK: LlamaServerKvCacheTypes.Q8_0,
        kvTypeV: LlamaServerKvCacheTypes.Q8_0,
        flashAttn: true);

    [Test]
    public async Task Verify_StoresTheSnapshotKey_AndTheBadgeReadsVerified()
    {
        using var rig = new LlamaLoadTestRig();
        var key = (await rig.LoadTest.CaptureAsync(Model, ModelRole.Chat, CancellationToken.None)).Key;

        var result = await rig.LoadTest.RunAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(RuntimeActionOutcome.Completed, result.Outcome);
        var entry = AssertEx.NotNull(await rig.Store.GetAsync(Model, CancellationToken.None));
        AssertEx.Equal(key, entry.Key);
        AssertEx.Equal(GpuVariant.Cpu, entry.Variant);
        AssertEx.NotNull(entry.LaunchProjectionIdentity);
        AssertEx.True(await rig.IsVerifiedAsync());
        AssertEx.Equal(1, rig.Launcher.LaunchCount);
        AssertEx.Equal(1, rig.Chat.Requests.Count);
        AssertEx.Null(rig.Chat.Requests[0]["reasoning_budget_tokens"]);
    }

    [Test]
    public async Task Verify_ThenSwitchingTheActiveProfile_ClearsTheBadge()
    {
        var evaluator = Substitute.For<IInferenceInvalidationEvaluator>();
        _ = FrozenProfileResolver(evaluator, out var frozen);
        var frozenRow = await frozen.GetByKeyAsync(string.Empty, Model, 0, InferenceBackends.Cuda, CancellationToken.None);
        InferenceProfileRecord? row = null;
        var profiles = Substitute.For<IInferenceProfileStore>();
        profiles.GetByKeyAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromResult(row));
        var launchOptions = LlamaCppLaunchOptionsTesting.Create(LlamaCppLaunchOptionsTesting.StoreWith(threads: null, threadsBatch: null), profiles);
        using var rig = new LlamaLoadTestRig(GpuVariant.Cuda, LlamaLoadTestRig.RealResolver(launchOptions, profiles, evaluator), launchOptions: launchOptions);
        await PassAsync(rig);

        row = frozenRow;

        AssertEx.False(await rig.IsVerifiedAsync(), "a newly frozen profile is a different launch than the one that passed.");
    }

    [Test]
    public async Task Verify_ThenFreeVramPressure_KeepsTheBadge()
    {
        // A resident model makes serving bypass the frozen profile for one launch; the badge reads the launch inputs.
        var evaluator = Substitute.For<IInferenceInvalidationEvaluator>();
        using var rig = new LlamaLoadTestRig(GpuVariant.Cuda, FrozenProfileResolver(evaluator, out _));
        await PassAsync(rig);

        evaluator.EvaluateAsync(Arg.Any<InferenceProfileRecord>(), Arg.Any<ModelThreadValues>(), Arg.Any<CancellationToken>())
                 .Returns(Task.FromResult(InferenceProfileValidity.UnderPressure));

        AssertEx.True(await rig.IsVerifiedAsync(), "transient free-VRAM pressure is not a launch-input change.");
        AssertEx.True((await rig.Resolver.ResolveAsync(Model, ModelRole.Chat, GpuVariant.Cuda, CancellationToken.None)).ExploreMode,
            "the serving launch keeps its per-launch bypass.");
    }

    [Test]
    public async Task TheBadgeRead_NeverDemotesADriftedFrozenProfile()
    {
        var evaluator = Substitute.For<IInferenceInvalidationEvaluator>();
        using var rig = new LlamaLoadTestRig(GpuVariant.Cuda, FrozenProfileResolver(evaluator, out var profiles));
        await PassAsync(rig);

        evaluator.ClearReceivedCalls();

        // A replaced GGUF is what drifts a frozen profile.
        await File.WriteAllTextAsync(rig.ModelPath, "model-revision-two");

        AssertEx.False(await rig.IsVerifiedAsync(), "a drifted profile is not the launch that passed.");
        AssertEx.Empty(evaluator.ReceivedCalls(), "the badge read never judges the profile.");
        await profiles.DidNotReceive().MarkStaleAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Verify_ThenReplacingTheExecutableAtTheSameTag_ClearsTheBadge()
    {
        using var rig = new LlamaLoadTestRig();
        await PassAsync(rig);

        await File.WriteAllTextAsync(rig.BinaryPath, "binary-revision-2");

        AssertEx.False(await rig.IsVerifiedAsync(), "a BYO executable replaced in place is not the executable that passed.");
    }

    [Test]
    public async Task PrimaryCandidateFailsReadiness_SafeRetrySucceeds_StoresNoBadge()
    {
        using var rig = new LlamaLoadTestRig(GpuVariant.Cuda, healthProbe: new FirstAttemptNotReadyHealthProbe());

        var result = await rig.LoadTest.RunAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(RuntimeActionOutcome.Failed, result.Outcome);
        AssertEx.Equal(2, rig.Launcher.LaunchCount);
        var entry = AssertEx.NotNull(await rig.Store.GetAsync(Model, CancellationToken.None));
        AssertEx.Null(entry.Key);
        AssertEx.Equal(LlamaCppLoadTest.FallbackLaunch, entry.LastFailure);
        AssertEx.False(await rig.IsVerifiedAsync());
    }

    [Test]
    public async Task OutOfMemoryDownTier_StoresNoBadge()
    {
        using var rig = new LlamaLoadTestRig(GpuVariant.Cuda,
            policyOptions: new LlamaServerLaunchPolicyOptions
            {
                EnableGpuKvCacheQuantization = false
            },
            healthProbe: new FirstAttemptNotReadyHealthProbe(),
            allocationResolver: new OneDownTierAllocationResolver());
        rig.Launcher.StartupLines = ["0.27.495.305 E ggml_backend_cuda_buffer_type_alloc_buffer: allocating 2343750.00 MiB on device 0: cudaMalloc failed: out of memory"];

        var result = await rig.LoadTest.RunAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(RuntimeActionOutcome.Failed, result.Outcome);
        AssertEx.Equal(2, rig.Launcher.LaunchCount);
        AssertEx.Equal(LlamaCppLoadTest.FallbackLaunch, (await rig.Store.GetAsync(Model, CancellationToken.None))?.LastFailure);
        AssertEx.False(await rig.IsVerifiedAsync());
    }

    [Test]
    public async Task BinaryManagerServingAnotherVariantAtSpawnThanAtKeyTime_StoresNoBadge()
    {
        var binaries = new SwitchableBinaryManager(GpuVariant.Cuda);
        var resolver = new SwitchableResolver(ResolvedLaunchArguments.Explore())
        {
            // The snapshot resolves once, after reading the served variant: everything after it sees another build.
            OnResolve = () => binaries.Served = GpuVariant.Vulkan
        };
        using var rig = new LlamaLoadTestRig(GpuVariant.Cuda, resolver, binaryManager: binaries);
        binaries.Path = rig.BinaryPath;

        var result = await rig.LoadTest.RunAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(RuntimeActionOutcome.Failed, result.Outcome);
        AssertEx.Equal(0, rig.Launcher.LaunchCount);
        AssertEx.Equal(LlamaServerProcessSupervisor.VerificationVariantChangedMessage, (await rig.Store.GetAsync(Model, CancellationToken.None))?.LastFailure);
    }

    [Test]
    public async Task ALaunchThatChangesDuringTheProbe_RecordsLaunchChanged()
    {
        var resolver = new SwitchableResolver(ResolvedLaunchArguments.Explore());
        using var rig = new LlamaLoadTestRig(GpuVariant.Cuda, resolver);
        rig.Chat.Respond = _ =>
        {
            resolver.Current = FrozenReplay;
            return LlamaLoadTestRig.StubChatHandler.Answer("""{"choices":[{"message":{"content":"ready"}}]}""");
        };

        var result = await rig.LoadTest.RunAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(LlamaCppLoadTest.LaunchChanged, result.Message);
        AssertEx.Null((await rig.Store.GetAsync(Model, CancellationToken.None))?.Key);
    }

    [Test]
    public async Task AnEmbeddingModel_VerifiesByOneVectorOfItsDimension()
    {
        using var rig = new LlamaLoadTestRig(role: GgufRole.Embedding);
        rig.ModelStore.ResolveModelFootprintFactsAsync(Model, Arg.Any<CancellationToken>())
           .Returns(Task.FromResult<GgufModelFootprintFacts?>(Facts(embeddingLength: 4)));
        rig.NativeClient.PostEmbeddingsAsync(Arg.Any<Uri>(), Model, Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
           .Returns(Task.FromResult<IReadOnlyList<IReadOnlyList<double>>>([[0.1, 0.2, 0.3, 0.4]]));

        var result = await rig.LoadTest.RunAsync(Model, ModelRole.Embedding, CancellationToken.None);

        AssertEx.Equal(RuntimeActionOutcome.Completed, result.Outcome);
        AssertEx.Empty(rig.Chat.Requests);
        AssertEx.True(rig.Launcher.Launches.Single().Arguments.Contains("--embeddings"));
        AssertEx.True(await rig.IsVerifiedAsync());
    }

    [Test]
    public async Task AnEmbeddingVectorOfTheWrongDimension_FailsTheProbe()
    {
        using var rig = new LlamaLoadTestRig(role: GgufRole.Embedding);
        rig.ModelStore.ResolveModelFootprintFactsAsync(Model, Arg.Any<CancellationToken>())
           .Returns(Task.FromResult<GgufModelFootprintFacts?>(Facts(embeddingLength: 8)));
        rig.NativeClient.PostEmbeddingsAsync(Arg.Any<Uri>(), Model, Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
           .Returns(Task.FromResult<IReadOnlyList<IReadOnlyList<double>>>([[0.1, 0.2, 0.3, 0.4]]));

        var result = await rig.LoadTest.RunAsync(Model, ModelRole.Embedding, CancellationToken.None);

        AssertEx.Equal(RuntimeActionOutcome.Failed, result.Outcome);
        AssertEx.True(result.Message!.StartsWith("Embedding:", StringComparison.Ordinal), result.Message);
    }

    [Test]
    public async Task AReranker_VerifiesByOneFiniteScorePerDocument()
    {
        using var rig = new LlamaLoadTestRig();
        rig.NativeClient.PostRerankAsync(Arg.Any<Uri>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
           .Returns(Task.FromResult<IReadOnlyList<double>>([0.9, -1.2]));

        var result = await rig.LoadTest.RunAsync(Model, ModelRole.Reranker, CancellationToken.None);

        AssertEx.Equal(RuntimeActionOutcome.Completed, result.Outcome, result.Message);
        AssertEx.Empty(rig.Chat.Requests);
        AssertEx.True(rig.Launcher.Launches.Single().Arguments.Contains("--rerank"));
    }

    [Test]
    public async Task ARerankScoreThatIsNotFinite_FailsTheProbe()
    {
        using var rig = new LlamaLoadTestRig();
        rig.NativeClient.PostRerankAsync(Arg.Any<Uri>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
           .Returns(Task.FromResult<IReadOnlyList<double>>([double.NaN, 0.1]));

        var result = await rig.LoadTest.RunAsync(Model, ModelRole.Reranker, CancellationToken.None);

        AssertEx.Equal(RuntimeActionOutcome.Failed, result.Outcome);
        AssertEx.True(result.Message!.StartsWith("Reranking:", StringComparison.Ordinal), result.Message);
    }

    [Test]
    [Arguments("""{"results":[{"index":0},{"index":1}]}""", false)]
    [Arguments("""{"results":[{"relevance_score":0.5},{"relevance_score":0.1}]}""", false)]
    [Arguments("""{"results":[{"index":1,"relevance_score":0},{"index":0,"relevance_score":0.0}]}""", true)]
    public async Task TheRealRerankReader_FailsAReplyWithoutScoresOrIndices_AndKeepsARealZero(string reply, bool passes)
    {
        using var rig = new LlamaLoadTestRig();
        using var tokenizeClient = new HttpClient(rig.Chat, disposeHandler: false);
        var reader = new LlamaServerNativeClient(rig.HttpClients, tokenizeClient);
        rig.NativeClient.PostRerankAsync(Arg.Any<Uri>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
           .Returns(call => reader.PostRerankAsync(call.ArgAt<Uri>(0), call.ArgAt<string>(1), call.ArgAt<IReadOnlyList<string>>(2), call.ArgAt<CancellationToken>(3)));
        rig.Chat.Respond = _ => LlamaLoadTestRig.StubChatHandler.Answer(reply);

        var result = await rig.LoadTest.RunAsync(Model, ModelRole.Reranker, CancellationToken.None);

        AssertEx.Equal(passes ? RuntimeActionOutcome.Completed : RuntimeActionOutcome.Failed, result.Outcome, result.Message);
        AssertEx.True(passes ? result.Message is null : result.Message!.StartsWith("Reranking:", StringComparison.Ordinal), result.Message);
    }

    [Test]
    public async Task AVisionModel_VerifiesWithItsProjector()
    {
        using var rig = new LlamaLoadTestRig(withProjector: true);

        var result = await rig.LoadTest.RunAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(RuntimeActionOutcome.Completed, result.Outcome, result.Message);
        var arguments = rig.Launcher.Launches.Single().Arguments.ToList();
        AssertEx.Equal(rig.ProjectorPath, arguments[arguments.IndexOf("--mmproj") + 1]);
        AssertEx.True(await rig.IsVerifiedAsync());
    }

    [Test]
    public async Task AProbeLaunchWhoseProjectorIsNotTheSnapshots_StoresNoBadge()
    {
        using var rig = new LlamaLoadTestRig(withProjector: true);
        // The snapshot sees no companion while the spawn still loads one: the probe did not test the snapshot's launch.
        rig.ModelStore.ResolveProjectorFilePathAsync(Model, Arg.Any<CancellationToken>()).Returns(Task.FromResult<string?>(null));

        var result = await rig.LoadTest.RunAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Contains(rig.Launcher.Launches.Single().Arguments, "--mmproj");
        AssertEx.Equal(LlamaCppLoadTest.LaunchChanged, result.Message);
        AssertEx.Null((await rig.Store.GetAsync(Model, CancellationToken.None))?.Key);
    }

    [Test]
    public async Task AModelDeletedDuringVerify_KeepsNoRowFromIt()
    {
        using var rig = new LlamaLoadTestRig();
        rig.Chat.Respond = _ =>
        {
            // The delete commits while the probe runs: the registry entry and the file go, then its cleanup removes the row.
            rig.Registry.FindAsync(Model, Arg.Any<CancellationToken>()).Returns(Task.FromResult<GgufModelRegistryEntry?>(null));
            File.Delete(rig.ModelPath);
            rig.Store.RemoveAsync(Model, CancellationToken.None).GetAwaiter().GetResult();
            return LlamaLoadTestRig.StubChatHandler.Answer("""{"choices":[{"message":{"content":"ready"}}]}""");
        };

        var result = await rig.LoadTest.RunAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(LlamaCppLoadTest.LaunchChanged, result.Message);
        AssertEx.Null(await rig.Store.GetAsync(Model, CancellationToken.None), "a later install of the same name must not show this run's failure.");
    }

    [Test]
    public async Task AModelReplacedDuringVerify_KeepsNoPassFromIt()
    {
        using var rig = new LlamaLoadTestRig();
        var installed = AssertEx.NotNull(await rig.Registry.FindAsync(Model, CancellationToken.None));
        rig.Chat.Respond = _ =>
        {
            // Deleted and installed again under the same name, from identical bytes: only the installation differs.
            rig.Registry.FindAsync(Model, Arg.Any<CancellationToken>())
               .Returns(Task.FromResult<GgufModelRegistryEntry?>(installed with
               {
                   DownloadedAtUtc = installed.DownloadedAtUtc.AddDays(1)
               }));
            return LlamaLoadTestRig.StubChatHandler.Answer("""{"choices":[{"message":{"content":"ready"}}]}""");
        };

        var result = await rig.LoadTest.RunAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(RuntimeActionOutcome.Failed, result.Outcome, "a pass the owner check dropped is not reported as passed.");
        AssertEx.Equal(LlamaCppLoadTest.LaunchChanged, result.Message);
        AssertEx.Null(await rig.Store.GetAsync(Model, CancellationToken.None), "the pass belongs to the replaced installation.");
    }

    [Test]
    public async Task AModelReplacedAfterStartAcceptedIt_IsNotAdoptedByTheWorker()
    {
        using var rig = new LlamaLoadTestRig();
        var accepted = AssertEx.NotNull(await rig.Registry.FindAsync(Model, CancellationToken.None));
        // Start's own lookup sees the accepted chat model; every later lookup sees its replacement, an embedding model, as a
        // delete and re-install between the accepted Start and the worker's first step would leave it.
        var lookups = 0;
        rig.Registry.FindAsync(Model, Arg.Any<CancellationToken>())
           .Returns(_ => Task.FromResult<GgufModelRegistryEntry?>(Interlocked.Increment(ref lookups) == 1
               ? accepted
               : accepted with
               {
                   DownloadedAtUtc = accepted.DownloadedAtUtc.AddDays(1),
                   Role = GgufRole.Embedding
               }));

        AssertEx.Equal(RuntimeActionOutcome.Started, (await rig.LoadTest.StartAsync(Model, CancellationToken.None)).Outcome);
        await AssertEx.EventuallyAsync(() => rig.LoadTest.Verifying.Count == 0, TimeSpan.FromSeconds(30), "the worker did not finish.");

        AssertEx.True(Volatile.Read(ref lookups) > 1, "the worker ran and met the replacement.");
        AssertEx.Equal(0, rig.Launcher.LaunchCount, "the worker launches no replacement in the old installation's role.");
        AssertEx.Null(await rig.Store.GetAsync(Model, CancellationToken.None), "the run belongs to the installation Start accepted, not to its replacement.");
    }

    /// <summary>
    ///     A weight replaced in place after Start accepted it keeps its registry row; Start's live identity of the file tells the
    ///     replacement, which the worker neither launches nor adopts.
    /// </summary>
    [Test]
    public async Task AWeightReplacedInPlaceAfterStartAcceptedIt_IsNeitherLaunchedNorAdopted()
    {
        using var rig = new LlamaLoadTestRig();
        var accepted = AssertEx.NotNull(await rig.Registry.FindAsync(Model, CancellationToken.None));
        var lookups = 0;
        rig.Registry.FindAsync(Model, Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            if (Interlocked.Increment(ref lookups) == 2)
            {
                // The worker's first lookup: other bytes, another length and a later write time, under the same row.
                await File.WriteAllTextAsync(rig.ModelPath, "model-revision-two-replaced-in-place");
                File.SetLastWriteTimeUtc(rig.ModelPath, File.GetLastWriteTimeUtc(rig.ModelPath).AddMinutes(1));
            }

            return (GgufModelRegistryEntry?)accepted;
        });

        AssertEx.Equal(RuntimeActionOutcome.Started, (await rig.LoadTest.StartAsync(Model, CancellationToken.None)).Outcome);
        await AssertEx.EventuallyAsync(() => rig.LoadTest.Verifying.Count == 0, TimeSpan.FromSeconds(30), "the worker did not finish.");

        AssertEx.True(Volatile.Read(ref lookups) > 1, "the worker ran and met the replacement.");
        AssertEx.Equal(0, rig.Launcher.LaunchCount, "the replacement is not launched for the run Start accepted.");
        AssertEx.Null(await rig.Store.GetAsync(Model, CancellationToken.None), "the run belongs to the bytes Start accepted.");
    }

    /// <summary>A header that could not be read lists no capabilities at all: tool support is unknown, so the chat probe grants nothing.</summary>
    [Test]
    public async Task AChatModelWhoseCapabilitiesWereNotRead_IsNotVerified()
    {
        using var rig = new LlamaLoadTestRig();
        rig.Installed = rig.Installed with
        {
            Capabilities = []
        };

        var result = await rig.LoadTest.RunAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(RuntimeActionOutcome.Failed, result.Outcome);
        AssertEx.Equal("Chat: the model's capabilities could not be read. Verify again.", result.Message);
        AssertEx.Empty(rig.Chat.Requests, "no chat probe runs on capabilities nobody read.");
        AssertEx.False(await rig.IsVerifiedAsync());
    }

    /// <summary>
    ///     Re-Verify after the listing learned the model offers tools (a template that changed under the same name): the tool call
    ///     is probed this time, and a model that returns no call loses the pass the text-only probe granted.
    /// </summary>
    [Test]
    public async Task ReVerify_AfterTheListingGainsTools_ProbesTheToolCall_AndRevokesOnAFailedCall()
    {
        using var rig = new LlamaLoadTestRig();
        AssertEx.Equal(RuntimeActionOutcome.Completed, (await rig.LoadTest.RunAsync(Model, ModelRole.Chat, CancellationToken.None)).Outcome);
        AssertEx.True(await rig.IsVerifiedAsync(), "the text-only probe passed.");
        AssertEx.Equal(1, rig.Chat.Requests.Count);

        rig.Installed = rig.Installed with
        {
            IsToolCapable = true,
            Capabilities = ["completion", "tools"]
        };
        var result = await rig.LoadTest.RunAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(RuntimeActionOutcome.Failed, result.Outcome);
        AssertEx.Equal("Tool call: the model returned no parsed call to the offered tool.", result.Message);
        AssertEx.NotNull(rig.Chat.Requests[^1]["tools"], "the re-Verify offered the tool.");
        AssertEx.False(await rig.IsVerifiedAsync(), "a failed tool probe revokes the pass.");
    }

    [Test]
    public async Task ARerankerNamedGguf_IsVerifiedInTheRerankerRole()
    {
        const string reranker = "org/bge-reranker-v2-m3-GGUF:Q8_0";
        using var rig = new LlamaLoadTestRig();
        rig.Registry.FindAsync(reranker, Arg.Any<CancellationToken>())
           .Returns(Task.FromResult<GgufModelRegistryEntry?>(new GgufModelRegistryEntry
           {
               ModelName = reranker,
               RepoId = "org/bge-reranker-v2-m3-GGUF",
               FileName = "reranker.gguf",
               Quant = "Q8_0",
               LocalPath = rig.ModelPath,
               SizeBytes = 1,
               SourceRevision = "revision",
               DownloadedAtUtc = DateTimeOffset.UnixEpoch,
               Role = GgufRole.Embedding
           }));

        AssertEx.Equal(ModelRole.Reranker, LlamaCppLoadTest.RoleOf(reranker, await rig.Registry.FindAsync(reranker, CancellationToken.None)));
        AssertEx.Equal(ModelRole.Chat, LlamaCppLoadTest.RoleOf(Model, await rig.Registry.FindAsync(Model, CancellationToken.None)));
    }

    [Test]
    public async Task AToolCapableReasoningModel_ProbesTheToolCallAndTheThinkingSwitch()
    {
        using var rig = new LlamaLoadTestRig();
        rig.Installed = rig.Installed with
        {
            IsToolCapable = true,
            IsReasoningCapable = true
        };
        rig.Chat.Respond = request =>
        {
            if (request["tools"] is not null)
            {
                return LlamaLoadTestRig.StubChatHandler.Answer("""{"choices":[{"message":{"tool_calls":[{"function":{"name":"get_weather","arguments":"{\"city\":\"Paris\"}"}}]}}]}""");
            }

            var thinking = request["chat_template_kwargs"]?["enable_thinking"]?.GetValue<bool>() == true && (int)request["max_tokens"]! == 512;
            return LlamaLoadTestRig.StubChatHandler.Answer(thinking
                ? """{"choices":[{"message":{"content":"1591","reasoning_content":"37 times 43"}}]}"""
                : """{"choices":[{"message":{"content":"ready"}}]}""");
        };

        var result = await rig.LoadTest.RunAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(RuntimeActionOutcome.Completed, result.Outcome);
        AssertEx.Equal(4, rig.Chat.Requests.Count);
        AssertEx.Equal("required", rig.Chat.Requests[1]["tool_choice"]?.GetValue<string>());
        foreach (var request in rig.Chat.Requests.Take(3))
        {
            AssertEx.Equal(false, request["chat_template_kwargs"]?["enable_thinking"]?.GetValue<bool>());
            AssertEx.Equal(0, request["reasoning_budget_tokens"]?.GetValue<int>());
        }

        AssertEx.Equal(true, rig.Chat.Requests[3]["chat_template_kwargs"]?["enable_thinking"]?.GetValue<bool>());
        AssertEx.Null(rig.Chat.Requests[3]["reasoning_budget_tokens"]);
    }

    [Test]
    public async Task Verify_ReasoningDespiteTheOffSwitch_FailsTheProbe()
    {
        using var rig = new LlamaLoadTestRig();
        rig.Installed = rig.Installed with
        {
            IsReasoningCapable = true
        };
        rig.Chat.Respond = _ => LlamaLoadTestRig.StubChatHandler.Answer("""{"choices":[{"message":{"content":"ready","reasoning_content":"still on"}}]}""");

        var result = await rig.LoadTest.RunAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(RuntimeActionOutcome.Failed, result.Outcome);
        AssertEx.Equal("Thinking switch: the model reasoned although thinking was switched off.", result.Message);
        AssertEx.False(await rig.IsVerifiedAsync());
    }

    [Test]
    public async Task HostStopMidVerify_RecordsNothing()
    {
        using var rig = new LlamaLoadTestRig();
        using var shutdown = new CancellationTokenSource();
        rig.Chat.Respond = _ =>
        {
            shutdown.Cancel();
            throw new OperationCanceledException(shutdown.Token);
        };

        await AssertEx.ThrowsAsync<OperationCanceledException>(() => rig.LoadTest.RunAsync(Model, ModelRole.Chat, shutdown.Token));

        AssertEx.Null(await rig.Store.GetAsync(Model, CancellationToken.None));
    }

    [Test]
    public async Task AFailedVerify_LeavesTheModelUsable()
    {
        using var rig = new LlamaLoadTestRig();
        rig.Chat.Respond = _ => LlamaLoadTestRig.StubChatHandler.Answer("{}", HttpStatusCode.InternalServerError);

        var result = await rig.LoadTest.RunAsync(Model, ModelRole.Chat, CancellationToken.None);
        var endpoint = await rig.Supervisor.EnsureRunningAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal("Chat: the server answered 500.", result.Message);
        AssertEx.Equal(Model, endpoint.ModelName);
        AssertEx.Equal(2, rig.Launcher.LaunchCount);
    }

    [Test]
    public async Task AnUnexpectedProbeError_RecordsASanitizedFailure()
    {
        // A resilience timeout reached here once and the badge showed unverified with no reason.
        using var rig = new LlamaLoadTestRig();
        await PassAsync(rig);
        rig.Chat.Respond = _ => throw new InvalidOperationException("boom at /secret/models/model.gguf");

        var result = await rig.LoadTest.RunAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(RuntimeActionOutcome.Failed, result.Outcome);
        AssertEx.Equal(LlamaCppLoadTest.Unexpected, result.Message);
        var status = await rig.Facet.GetAsync(Model, CancellationToken.None);
        AssertEx.Equal(LlamaCppLoadTest.Unexpected, status.LastFailure);
        AssertEx.False(status.Verified, "a verify that did not finish revokes the pass, like every other failure arm.");
    }

    [Test]
    public async Task ALeasedModel_RefusesVerifyWithoutADrain()
    {
        using var rig = new LlamaLoadTestRig();
        await rig.Supervisor.EnsureRunningAsync(Model, ModelRole.Chat, CancellationToken.None);
        using var lease = rig.Supervisor.TryAcquireInferenceLease(Model, ModelRole.Chat).Lease;
        AssertEx.NotNull(lease);

        var result = await rig.LoadTest.StartAsync(Model, CancellationToken.None);

        AssertEx.Equal(RuntimeActionOutcome.Busy, result.Outcome);
        AssertEx.Equal(LlamaCppLoadTest.InUse, result.Message);
        AssertEx.Equal(1, rig.Supervisor.ListRunningProcesses().Count);
        AssertEx.Equal(1, rig.Launcher.LaunchCount);
        AssertEx.Empty(rig.LoadTest.Verifying);
    }

    [Test]
    public async Task ALaunchAdmissionInFlight_AnswersBusyAndKeepsThePass()
    {
        // Seen live: a companion server's admission right after host start made the verify launch conflict and wiped the pass.
        var admissions = new ProcessLaunchAdmissionRegistry();
        using var rig = new LlamaLoadTestRig(launchAdmissions: admissions);
        await PassAsync(rig);
        var key = AssertEx.NotNull(AssertEx.NotNull(await rig.Store.GetAsync(Model, CancellationToken.None)).Key);
        AssertEx.True(admissions.TryAcquire(CompanionAdmission(), out var companion));
        using var held = companion;

        var result = await rig.LoadTest.RunAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(RuntimeActionOutcome.Busy, result.Outcome, result.Message);
        AssertEx.Equal(LlamaCppLoadTest.LaunchBusy, result.Message);
        var entry = AssertEx.NotNull(await rig.Store.GetAsync(Model, CancellationToken.None));
        AssertEx.Equal(key, entry.Key);
        AssertEx.Equal(LlamaCppLoadTest.LaunchBusy, entry.LastFailure);
        AssertEx.True(await rig.IsVerifiedAsync(), "a launch that never ran keeps the stored pass.");
    }

    [Test]
    public async Task AStartWhoseWeightCannotBeStatted_LeavesNoVerificationInFlight()
    {
        using var rig = new LlamaLoadTestRig();
        var entry = AssertEx.NotNull(await rig.Registry.FindAsync(Model, CancellationToken.None));
        rig.Registry.FindAsync(Model, Arg.Any<CancellationToken>()).Returns(Task.FromResult<GgufModelRegistryEntry?>(entry with
        {
            LocalPath = "malformed\0path"
        }));

        _ = await AssertEx.ThrowsAsync<ArgumentException>(() => rig.LoadTest.StartAsync(Model, CancellationToken.None));

        AssertEx.Empty(rig.LoadTest.Verifying);
        rig.Registry.FindAsync(Model, Arg.Any<CancellationToken>()).Returns(Task.FromResult<GgufModelRegistryEntry?>(entry));
        AssertEx.Equal(RuntimeActionOutcome.Started, (await rig.LoadTest.StartAsync(Model, CancellationToken.None)).Outcome, "the model verifies again without a restart.");
        await AssertEx.EventuallyAsync(() => rig.LoadTest.Verifying.Count == 0, TimeSpan.FromSeconds(30), "the worker did not finish.");
    }

    [Test]
    public async Task StartingAnUnknownOrDraftModel_IsRefusedAsNotFound()
    {
        using var rig = new LlamaLoadTestRig(role: GgufRole.Draft);

        AssertEx.Equal(RuntimeActionOutcome.NotFound, (await rig.LoadTest.StartAsync(Model, CancellationToken.None)).Outcome);
        AssertEx.Equal(RuntimeActionOutcome.NotFound, (await rig.LoadTest.StartAsync("other/Model-GGUF:Q8_0", CancellationToken.None)).Outcome);
        AssertEx.Equal(0, rig.Launcher.LaunchCount);
    }

    [Test]
    public async Task AnotherModelsSafeRetryVerdict_ClearsTheBadge()
    {
        var fallbacks = new FakeLaunchFallbackStore();
        using var rig = new LlamaLoadTestRig(GpuVariant.Cuda, fallbackStore: fallbacks);
        await PassAsync(rig);
        AssertEx.Contains(rig.Launcher.Launches.Single().Arguments, "-ctk");

        // What RecordSafeRetryVerdictAsync leaves behind when ANOTHER model's quantized-KV launch fell back on this backend.
        fallbacks.Disable(GpuVariant.Cuda);

        AssertEx.False(await rig.IsVerifiedAsync(), "the next explore launch drops quantized KV and flash attention, which is not the launch that passed.");
    }

    [Test]
    public async Task AVerdictRecordedBetweenTheSnapshotAndTheSpawn_StoresNoBadge()
    {
        var fallbacks = new DisableAfterFirstReadFallbackStore();
        using var rig = new LlamaLoadTestRig(GpuVariant.Cuda, fallbackStore: fallbacks);

        var result = await rig.LoadTest.RunAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(RuntimeActionOutcome.Failed, result.Outcome);
        AssertEx.False(rig.Launcher.Launches.Single().Arguments.Contains("-ctk"), "the spawn read the verdict the snapshot did not see.");
        AssertEx.Null((await rig.Store.GetAsync(Model, CancellationToken.None))?.Key);
    }

    [Test]
    public async Task OptionReadsChangingAroundTheProbe_LaunchTheSnapshotsValue_AndEachCaptureReadsOnce()
    {
        var options = Substitute.For<IModelLaunchOptionsStore>();
        options.GetAsync(Model, Arg.Any<CancellationToken>())
               .Returns(Record(2), Record(3), Record(2));
        var launchOptions = LlamaCppLaunchOptionsTesting.Create(options);
        using var rig = new LlamaLoadTestRig(resolver: LlamaLoadTestRig.RealResolver(launchOptions), launchOptions: launchOptions);

        var result = await rig.LoadTest.RunAsync(Model, ModelRole.Chat, CancellationToken.None);

        var arguments = rig.Launcher.Launches.Single().Arguments.ToList();
        AssertEx.Equal("2", arguments[arguments.IndexOf("-t") + 1]);
        // The snapshot's capture, its stamp, and the end check's capture and stamp each read once.
        await options.Received(4).GetAsync(Model, Arg.Any<CancellationToken>());
        AssertEx.Equal(LlamaCppLoadTest.LaunchChanged, result.Message);
    }

    [Test]
    public async Task Verify_UnderFreeVramPressure_AnswersBusyWithoutSpawning_AndKeepsThePass()
    {
        // Serving would auto-fit around the resident tenant now; the tuned launch the badge certifies would only meet that pressure.
        var evaluator = Substitute.For<IInferenceInvalidationEvaluator>();
        using var rig = new LlamaLoadTestRig(GpuVariant.Cuda, FrozenProfileResolver(evaluator, out _));
        await PassAsync(rig);
        evaluator.EvaluateAsync(Arg.Any<InferenceProfileRecord>(), Arg.Any<ModelThreadValues>(), Arg.Any<CancellationToken>())
                 .Returns(Task.FromResult(InferenceProfileValidity.UnderPressure));

        var result = await rig.LoadTest.RunAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(RuntimeActionOutcome.Busy, result.Outcome);
        AssertEx.Equal(LlamaCppLoadTest.NotEnoughVram, result.Message);
        AssertEx.Equal(1, rig.Launcher.LaunchCount, "nothing spawns under pressure.");
        AssertEx.True(await rig.IsVerifiedAsync(), "the pass of the tuned launch stands.");
    }

    [Test]
    public async Task AnOutOfMemoryDownTier_AfterAPass_KeepsThePassOfTheSameLaunch()
    {
        var health = new FailNextAttemptsHealthProbe();
        using var rig = new LlamaLoadTestRig(GpuVariant.Cuda,
            policyOptions: new LlamaServerLaunchPolicyOptions
            {
                EnableGpuKvCacheQuantization = false
            },
            healthProbe: health,
            allocationResolver: new OneDownTierAllocationResolver());
        await PassAsync(rig);
        health.FailNextAttempts(1);
        rig.Launcher.StartupLines = ["0.27.495.305 E ggml_backend_cuda_buffer_type_alloc_buffer: allocating 2343750.00 MiB on device 0: cudaMalloc failed: out of memory"];

        var result = await rig.LoadTest.RunAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(RuntimeActionOutcome.Failed, result.Outcome);
        AssertEx.Equal(LlamaCppLoadTest.FallbackLaunch, result.Message);
        AssertEx.Equal(3, rig.Launcher.LaunchCount);
        var entry = AssertEx.NotNull(await rig.Store.GetAsync(Model, CancellationToken.None));
        AssertEx.NotNull(entry.Key, "a fallback launch is no evidence against the pass of the same launch.");
        AssertEx.Equal(LlamaCppLoadTest.FallbackLaunch, entry.LastFailure);
        AssertEx.True(await rig.IsVerifiedAsync());
    }

    [Test]
    public async Task ASpawnThatFailsWithoutPressure_AfterAPass_RevokesThePass()
    {
        // A driver change or a damaged file leaves every launch input equal: only the failure itself can revoke the badge.
        var health = new FailNextAttemptsHealthProbe();
        using var rig = new LlamaLoadTestRig(healthProbe: health);
        await PassAsync(rig);
        health.FailNextAttempts(int.MaxValue);

        var result = await rig.LoadTest.RunAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(RuntimeActionOutcome.Failed, result.Outcome);
        var entry = AssertEx.NotNull(await rig.Store.GetAsync(Model, CancellationToken.None));
        AssertEx.Null(entry.Key, "a launch that no longer starts, with no memory pressure to explain it, is not verified.");
        AssertEx.False(await rig.IsVerifiedAsync());
    }

    [Test]
    public async Task ASafeRetryWithoutPressure_AfterAPass_RevokesThePass()
    {
        var health = new FailNextAttemptsHealthProbe();
        using var rig = new LlamaLoadTestRig(GpuVariant.Cuda, healthProbe: health);
        await PassAsync(rig);
        health.FailNextAttempts(1);

        var result = await rig.LoadTest.RunAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(LlamaCppLoadTest.FallbackLaunch, result.Message);
        AssertEx.Null(AssertEx.NotNull(await rig.Store.GetAsync(Model, CancellationToken.None)).Key, "only the tuned launch is certified, and it no longer starts.");
        AssertEx.False(await rig.IsVerifiedAsync());
    }

    [Test]
    public async Task ASpawnThatFailsUnderPressure_AfterAPass_KeepsThePass()
    {
        // The pressure appears during the spawn: the check before it passed, the check after the failure explains it.
        var evaluator = Substitute.For<IInferenceInvalidationEvaluator>();
        var pressure = false;
        var health = new FailNextAttemptsHealthProbe
        {
            OnFailedAttempt = () => pressure = true
        };
        using var rig = new LlamaLoadTestRig(GpuVariant.Cuda, FrozenProfileResolver(evaluator, out _), healthProbe: health);
        evaluator.EvaluateAsync(Arg.Any<InferenceProfileRecord>(), Arg.Any<ModelThreadValues>(), Arg.Any<CancellationToken>())
                 .Returns(_ => Task.FromResult(pressure ? InferenceProfileValidity.UnderPressure : InferenceProfileValidity.Valid));
        await PassAsync(rig);
        var key = AssertEx.NotNull(AssertEx.NotNull(await rig.Store.GetAsync(Model, CancellationToken.None)).Key);
        health.FailNextAttempts(int.MaxValue);

        var result = await rig.LoadTest.RunAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(RuntimeActionOutcome.Failed, result.Outcome);
        AssertEx.True(rig.Launcher.LaunchCount > 1, "the verify spawned before the pressure appeared.");
        AssertEx.Equal(key, AssertEx.NotNull(await rig.Store.GetAsync(Model, CancellationToken.None)).Key);
        AssertEx.True(await rig.IsVerifiedAsync(), "a launch that met free-VRAM pressure keeps the pass of the tuned launch.");
    }

    [Test]
    public async Task AFrozenProfileWithABlankTensorSplit_PassesLikeOneWithout()
    {
        // The launch omits a blank -ts, so the argv carries none: the match must read the blank as absent, or no verify could ever pass.
        var evaluator = Substitute.For<IInferenceInvalidationEvaluator>();
        using var rig = new LlamaLoadTestRig(GpuVariant.Cuda, FrozenProfileResolver(evaluator, out _, tensorSplit: string.Empty));

        await PassAsync(rig);

        AssertEx.False(rig.Launcher.Launches.Single().Arguments.Contains("-ts"));
    }

    /// <summary>The production resolver over one frozen row equal to <see cref="FrozenReplay" />, judged by <paramref name="evaluator" /> (every axis holds until a test says otherwise).</summary>
    private static IInferenceProfileResolver FrozenProfileResolver(IInferenceInvalidationEvaluator evaluator,
        out IInferenceProfileStore profiles,
        string? tensorSplit = null)
    {
        evaluator.EvaluateAsync(Arg.Any<InferenceProfileRecord>(), Arg.Any<ModelThreadValues>(), Arg.Any<CancellationToken>())
                 .Returns(Task.FromResult(InferenceProfileValidity.Valid));
        evaluator.EvaluateIgnoringPressureAsync(Arg.Any<InferenceProfileRecord>(), Arg.Any<ModelThreadValues>(), Arg.Any<CancellationToken>())
                 .Returns(Task.FromResult(InferenceProfileValidity.Valid));
        profiles = Substitute.For<IInferenceProfileStore>();
        profiles.GetByKeyAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<InferenceProfileRecord?>(new InferenceProfileRecord
                {
                    Id = Guid.NewGuid(),
                    MachineKey = "machine",
                    ModelName = Model,
                    Role = (int)ModelRole.Chat,
                    Backend = InferenceBackends.Cuda,
                    LlamacppBuild = "b9692",
                    Quant = "Q4_K_M",
                    CtxSize = 8192,
                    NGpuLayers = 32,
                    TensorSplit = tensorSplit,
                    OverrideTensor = null,
                    KvTypeK = LlamaServerKvCacheTypes.Q8_0,
                    KvTypeV = LlamaServerKvCacheTypes.Q8_0,
                    FlashAttn = true,
                    NParams = 7_000_000_000,
                    IsMoe = false,
                    ExpertCount = null,
                    GlobalFreeVramAtFreezeBytes = null,
                    Status = InferenceProfileStatus.Frozen,
                    BenchmarkSnapshotId = Guid.NewGuid(),
                    CreatedAtUtc = 0,
                    UpdatedAtUtc = 0,
                    LaunchPolicyFingerprintVersion = 1,
                    LaunchPolicyFingerprint = "fingerprint"
                }));
        return LlamaLoadTestRig.RealResolver(LlamaCppLaunchOptionsTesting.WithoutValues(), profiles, evaluator);
    }

    private static ProcessLaunchAdmission CompanionAdmission() =>
        new()
        {
            ModelName = "org/Embedding-GGUF:Q8_0",
            Role = ModelRole.Embedding,
            Variant = GpuVariant.Cpu,
            ResolvedArguments = ResolvedLaunchArguments.Explore(),
            Allocation = new ProcessContextAllocation
            {
                ProcessContextTokens = 8192,
                ModelTrainContextTokens = 8192,
                Source = ProcessContextAllocationSource.HardwareTier,
                Placement = ProcessPlacementMode.Cpu,
                Footprint = ResourceFootprint.Zero,
                ContentIdentity = "embedding:0",
                CacheKey = "cache:embedding"
            }
        };

    private static async Task PassAsync(LlamaLoadTestRig rig)
    {
        var result = await rig.LoadTest.RunAsync(Model, ModelRole.Chat, CancellationToken.None);
        AssertEx.Equal(RuntimeActionOutcome.Completed, result.Outcome, result.Message);
        AssertEx.True(await rig.IsVerifiedAsync(), "the badge must read verified right after a pass.");
    }

    private static Task<ModelLaunchOptionsRecord?> Record(int threads) =>
        Task.FromResult<ModelLaunchOptionsRecord?>(new()
        {
            ModelName = Model,
            Threads = threads,
            ThreadsBatch = null,
            UpdatedAtUtc = 1
        });

    private static GgufModelFootprintFacts Facts(long embeddingLength) =>
        new()
        {
            Quant = "Q4_K_M",
            FileSizeBytes = 16,
            ParamCount = null,
            BlockCount = null,
            AttentionHeadCount = null,
            AttentionHeadCountKV = null,
            EmbeddingLength = embeddingLength,
            ContextLength = null
        };

    /// <summary>The serving profile resolver with a switchable answer, as an operator freezing or invalidating a profile switches it.</summary>
    private sealed class SwitchableResolver : IInferenceProfileResolver
    {
        public SwitchableResolver(ResolvedLaunchArguments current)
        {
            Current = current;
        }

        public ResolvedLaunchArguments Current { get; set; }

        public Action? OnResolve { get; init; }

        public Task<ResolvedLaunchArguments> ResolveAsync(string modelName, ModelRole role, GpuVariant backend, CancellationToken ct)
        {
            var resolved = Current;
            OnResolve?.Invoke();
            return Task.FromResult(resolved);
        }
    }

    private sealed class SwitchableBinaryManager : ILlamaCppBinaryManager
    {
        public SwitchableBinaryManager(GpuVariant served)
        {
            Served = served;
        }

        public GpuVariant Served { get; set; }

        public string Path { get; set; } = string.Empty;

        public Task<LlamaBinary> EnsureBinaryAsync(GpuVariant variant, CancellationToken ct) =>
            Task.FromResult(new LlamaBinary
            {
                ServerExecutablePath = Path,
                Version = "b9692",
                Variant = Served,
                IsPinnedFallback = true
            });

        public async Task<LlamaBinary?> FindInstalledBinaryAsync(GpuVariant variant, CancellationToken ct) =>
            await EnsureBinaryAsync(variant, ct);

        public Task<string?> FindSelectedServerPathAsync(GpuVariant variant, CancellationToken ct) =>
            Task.FromResult<string?>(Path);

        public Task<LlamaBinary> InstallTagAsync(string tag, string assetName, string digestSha256, long expectedSize, GpuVariant variant, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<InstalledRuntimeState> AdoptCudaSourceBuildAsync(string buildBinDir, string tag, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task RemoveSourceBuildAsync(CancellationToken ct) =>
            Task.CompletedTask;
    }

    /// <summary>Not ready for the attempts <see cref="FailNextAttempts" /> names, ready otherwise.</summary>
    private sealed class FailNextAttemptsHealthProbe : ILlamaServerHealthProbe
    {
        private int _failNext;

        /// <summary>Runs on each attempt this probe fails.</summary>
        public Action? OnFailedAttempt { get; init; }

        public void FailNextAttempts(int count) =>
            Volatile.Write(ref _failNext, count);

        public Task<bool> WaitForReadyAsync(Uri baseAddress, TimeSpan readinessTimeout, CancellationToken ct)
        {
            var ready = Interlocked.Decrement(ref _failNext) < 0;
            if (!ready)
            {
                OnFailedAttempt?.Invoke();
            }

            return Task.FromResult(ready);
        }

        public Task<bool> CheckResponsiveAsync(Uri baseAddress, CancellationToken ct) =>
            Task.FromResult(true);

        public Task<int?> ReadEffectiveContextTokensOrNullAsync(Uri baseAddress, CancellationToken ct) =>
            Task.FromResult<int?>(null);
    }

    /// <summary>Not ready on the first attempt, ready afterwards: the first candidate fails and a fallback reaches readiness.</summary>
    private sealed class FirstAttemptNotReadyHealthProbe : ILlamaServerHealthProbe
    {
        private int _attempts;

        public Task<bool> WaitForReadyAsync(Uri baseAddress, TimeSpan readinessTimeout, CancellationToken ct) =>
            Task.FromResult(Interlocked.Increment(ref _attempts) > 1);

        public Task<bool> CheckResponsiveAsync(Uri baseAddress, CancellationToken ct) =>
            Task.FromResult(true);

        public Task<int?> ReadEffectiveContextTokensOrNullAsync(Uri baseAddress, CancellationToken ct) =>
            Task.FromResult<int?>(null);
    }

    /// <summary>Allocates a fixed window and allows exactly one down-tier after an out-of-memory failure.</summary>
    private sealed class OneDownTierAllocationResolver : IProcessContextAllocationResolver
    {
        private ProcessContextAllocation _effective = new()
        {
            ProcessContextTokens = 16384,
            ModelTrainContextTokens = 131072,
            Source = ProcessContextAllocationSource.HardwareTier,
            Placement = ProcessPlacementMode.GpuResident,
            Footprint = ResourceFootprint.Zero,
            ContentIdentity = $"{Model}:0",
            CacheKey = "cache"
        };

        private int _downTiered;

        public Task<ProcessContextAllocation?> ResolveAsync(string modelName, ModelRole role, GpuVariant variant, ResolvedLaunchArguments resolved, CancellationToken ct) =>
            Task.FromResult<ProcessContextAllocation?>(_effective);

        public bool TryDownTierForAdmission(ProcessContextAllocation current, out ProcessContextAllocation downTiered)
        {
            downTiered = current;
            return false;
        }

        public bool TryCommitAdmissionAllocation(ProcessContextAllocation candidate, out ProcessContextAllocation committed)
        {
            committed = candidate;
            return true;
        }

        public bool TryGetEffectiveCommittedAllocation(ProcessContextAllocation admitted, out ProcessContextAllocation effective)
        {
            effective = _effective;
            return true;
        }

        public bool TryDownTierAfterOutOfMemory(ProcessContextAllocation current, out ProcessContextAllocation downTiered)
        {
            if (Interlocked.Exchange(ref _downTiered, value: 1) != 0)
            {
                downTiered = _effective;
                return false;
            }

            _effective = current with
            {
                ProcessContextTokens = 8192
            };
            downTiered = _effective;
            return true;
        }
    }

    /// <summary>Answers "not disabled" to the first read (the snapshot's) and records the verdict right after it, as a racing safe retry would.</summary>
    private sealed class DisableAfterFirstReadFallbackStore : ILlamaServerLaunchFallbackStore
    {
        private int _reads;

        public Task<bool> IsOptimizedConfigDisabledAsync(GpuVariant variant, string kvCacheType, CancellationToken ct) =>
            Task.FromResult(Interlocked.Increment(ref _reads) > 1);

        public Task DisableOptimizedConfigAsync(GpuVariant variant, string kvCacheType, CancellationToken ct) =>
            Task.CompletedTask;
    }
}
