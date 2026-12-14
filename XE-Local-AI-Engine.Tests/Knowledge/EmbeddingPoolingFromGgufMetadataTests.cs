namespace XE_Local_AI_Engine.Tests.Knowledge;

using Microsoft.Extensions.Options;
using NSubstitute;
using XE_Local_AI_Engine.Client.Services.Knowledge;
using XE_Local_AI_Engine.Client.Services.Knowledge.Implementation;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.HuggingFace.Implementation;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Implementation;
using XE_Local_AI_Engine.Providers.LlamaServer.Options;
using XE_Local_AI_Engine.Tests.Providers.HuggingFace;
using XE_Local_AI_Engine.Tests.Providers.LlamaServer;
using XE_Local_AI_Engine.Tests.Testing;
using Infra = XE_Local_AI_Engine.Tests.Providers.HuggingFace.GgufStoreTestInfrastructure;
using OS = TUnit.Core.Enums.OS;

/// <summary>
///     One installed GGUF's <c>&lt;arch&gt;.pooling_type</c> drives both the launched <c>--pooling</c> and the stored vector
///     identity; the name table decides only when the header declares nothing usable.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class EmbeddingPoolingFromGgufMetadataTests
{
    private const string Architecture = "bert";
    private const string DisagreementLogPrefix = "Embedding model {ModelName}: its GGUF declares";
    private const string UnreadModel = "acme/arctic-embed-GGUF:Q8_0";

    private const string UnreadMessage =
        "The embedding model's file could not be read, so its pooling is unknown. Check that no other program holds the file open, then try again.";

    private const string TruncatedMessage =
        "The embedding model's GGUF header is larger than the node reads before it declares a pooling type, so its pooling is unknown and it is not launched. Use a file that writes its pooling type ahead of the large metadata arrays.";

    [Test]
    // An unrecognised name that declares cls or last used to launch mean: the header now wins over the plain fallback.
    [Arguments("acme/arctic-embed-GGUF", 2L, "cls", "prompt-none+pool-cls:v1+")]
    [Arguments("acme/sfr-embed-GGUF", 3L, "last", "prompt-none+pool-last:v1+")]
    // No pooling key: the name table decides, and the identity is today's byte for byte.
    [Arguments("acme/plain-embed-GGUF", null, "mean", "prompt-none+pool-mean:v1+")]
    // A header that agrees with a recognised name keeps that profile's identity, nomic's untagged one included.
    [Arguments("nomic-ai/nomic-embed-text-v1.5-GGUF", 1L, "mean", "")]
    [Arguments("CompendiumLabs/bge-m3-gguf", 2L, "cls", "prompt-none+pool-cls:v1+")]
    // A pooling llama-server cannot serve on /v1/embeddings (none, rank) is not a usable declaration: the name table decides.
    [Arguments("CompendiumLabs/bge-m3-gguf", 0L, "cls", "prompt-none+pool-cls:v1+")]
    public async Task TheDeclaredPooling_DrivesTheLaunchAndTheVectorIdentity(string repoId, long? poolingType, string expectedPooling, string expectedTagPrefix)
    {
        await using var fixture = await InstalledEmbedder.CreateAsync(repoId, poolingType);

        AssertEx.Equal(expectedPooling, await fixture.LaunchedPoolingAsync());
        AssertEx.Equal($"{fixture.ModelName}@{fixture.Resolution.RevisionFingerprint}::{expectedTagPrefix}native:v1:4", fixture.VectorIdentity());
        AssertEx.False(fixture.DisagreementLogged, "a header that agrees with the profile, or declares nothing usable, is no disagreement.");
    }

    [Test]
    public async Task ARecognisedNameWhoseHeaderDisagrees_LaunchesAndIdentifiesByTheHeader_AndSaysSo()
    {
        // bge-m3's table row says cls; this file declares mean.
        await using var fixture = await InstalledEmbedder.CreateAsync("CompendiumLabs/bge-m3-gguf", poolingType: 1);

        AssertEx.Equal("mean", await fixture.LaunchedPoolingAsync());
        AssertEx.Equal($"{fixture.ModelName}@{fixture.Resolution.RevisionFingerprint}::prompt-none+pool-mean:v1+native:v1:4", fixture.VectorIdentity());
        AssertEx.True(fixture.DisagreementLogged, "the metadata overriding a recognised name's table entry is logged.");
    }

    [Test]
    [Arguments(2L, false)]
    [Arguments(1L, true)]
    [Arguments(null, true)]
    public async Task ACollectionEmbeddedUnderTodaysIdentity_IsReusedOnlyWhileItsEffectivePoolingIsUnchanged(long? poolingType, bool reused)
    {
        await using var fixture = await InstalledEmbedder.CreateAsync("acme/arctic-embed-GGUF", poolingType);

        // What a collection of this model embedded before the header was read carries: the plain profile's mean identity.
        var stored = $"{fixture.ModelName}@{fixture.Resolution.RevisionFingerprint}::prompt-none+pool-mean:v1+native:v1:4";

        AssertEx.Equal(reused,
            KnowledgeEmbeddingVectorPolicy.MatchesCurrentPolicy(stored, storedWidth: 4, fixture.Resolution, KnowledgeEmbeddingVectorMode.Native),
            reused ? "unchanged pooling must not re-embed the collection." : "vectors pooled differently must be refused for reuse.");
    }

    [Test]
    public async Task AMalformedHeader_DeclaresNothing_SoTheTableDecidesAndNothingRetries()
    {
        // A file that opens but is not a parseable GGUF reads as "no metadata", never as unread: retrying could not change it.
        await using var fixture = await InstalledEmbedder.CreateAsync("CompendiumLabs/bge-m3-gguf", poolingType: null, fileBytes: "not a gguf header"u8.ToArray());

        AssertEx.Equal("cls", await fixture.LaunchedPoolingAsync());
        AssertEx.True(fixture.Resolution.IsConfident);
    }

    [Test]
    [ExcludeOn(OS.Windows)]
    public async Task AnUnreadableHeader_RefusesTheEmbeddingSpawnClearly_AndTheResolutionIsNotConfident()
    {
        SkipWhenPrivileged();

        // Unread is unknown, not "declares nothing": launching the table pooling here could store vectors under the wrong identity for good.
        await using var fixture = await InstalledEmbedder.CreateAsync("acme/arctic-embed-GGUF", poolingType: 2, unreadable: true);

        AssertEx.False(fixture.Resolution.IsConfident, "an unread header is no vector identity.");
        var outcome = await fixture.LaunchAsync(ModelRole.Embedding);
        AssertEx.Null(outcome.Spec, "an embedding process must not launch on a guessed pooling.");
        AssertEx.Equal(UnreadMessage, outcome.Failure?.Message);
    }

    [Test]
    [ExcludeOn(OS.Windows)]
    public async Task AnUnreadableHeader_LeavesAChatSpawnUnchanged()
    {
        SkipWhenPrivileged();

        await using var fixture = await InstalledEmbedder.CreateAsync("acme/arctic-embed-GGUF", poolingType: 2, unreadable: true);

        var outcome = await fixture.LaunchAsync(ModelRole.Chat);
        AssertEx.Null(outcome.Failure);
        AssertEx.NotNull(outcome.Spec, "a chat spawn never reads the embedding pooling.");
    }

    [Test]
    public async Task AHeaderThatTurnsReadable_IsReadAgainByTheNextSpawnAttempt()
    {
        var unread = Descriptor(poolingType: null) with
        {
            HeaderUnread = true
        };
        var store = new FakeModelStore
        {
            Listing = call => [call == 1 ? unread : Descriptor(poolingType: 2)]
        };
        var launcher = new FakeProcessLauncher();
        await using (var supervisor = SupervisorFactory.Create(launcher, modelStore: store))
        {
            await supervisor.EnsureRunningAsync(UnreadModel, ModelRole.Embedding, CancellationToken.None);
        }

        AssertEx.True(launcher.Launches.TryDequeue(out var spec));
        AssertEx.Equal("cls", spec!.Arguments[spec.Arguments.ToList().IndexOf("--pooling") + 1]);
        AssertEx.Equal(2, store.ListCalls, "the failed read is retried, then the declared pooling launches.");
        AssertEx.False(launcher.Launches.TryDequeue(out _), "one launch, after the header was read.");
    }

    [Test]
    public async Task AHeaderThatStaysUnread_FailsAfterTheBoundedRestartLoop_WithTheReason()
    {
        var store = new FakeModelStore
        {
            Listing = _ =>
            [
                Descriptor(poolingType: 2) with
                {
                    HeaderUnread = true
                }
            ]
        };
        var launcher = new FakeProcessLauncher();
        LlamaRuntimeException? failure = null;
        await using (var supervisor = SupervisorFactory.Create(launcher, modelStore: store))
        {
            try
            {
                await supervisor.EnsureRunningAsync(UnreadModel, ModelRole.Embedding, CancellationToken.None);
            }
            catch (LlamaRuntimeException exception)
            {
                failure = exception;
            }
        }

        AssertEx.Equal(UnreadMessage, failure?.Message, "the operator sees why, not the generic start failure.");
        AssertEx.Equal(3, store.ListCalls, "one read per attempt, bounded by MaxRestartAttempts (3 in the factory).");
        AssertEx.False(launcher.Launches.TryDequeue(out _), "nothing launches on a guessed pooling.");
    }

    [Test]
    public async Task AFileReplacedUnderAWarmEmbedder_IsRelaunchedWithTheNewPooling_BeforeItServesAgain()
    {
        // The same registry row, a new file: what the knowledge base now stamps (mean) must be what the process pools.
        await using var fixture = await InstalledEmbedder.CreateAsync("acme/arctic-embed-GGUF", poolingType: 2);
        var launcher = new FakeProcessLauncher();
        await using var supervisor = SupervisorFactory.Create(launcher, modelStore: fixture.Store);

        await supervisor.EnsureRunningAsync(fixture.ModelName, ModelRole.Embedding, CancellationToken.None);
        AssertEx.True(launcher.Launches.TryDequeue(out var warm));
        AssertEx.Equal("cls", Pooling(warm!));

        await fixture.ReplaceFileAsync(poolingType: 1);
        var relaunched = await supervisor.EnsureRunningAsync(fixture.ModelName, ModelRole.Embedding, CancellationToken.None);

        AssertEx.True(launcher.Launches.TryDequeue(out var replacement), "the warm process must not serve the replaced file's identity.");
        AssertEx.Equal("mean", Pooling(replacement!));
        AssertEx.Equal(1, launcher.Handles.Count(static handle => handle.WasTreeKilled), "the old process is torn down, the new one kept.");

        var reused = await supervisor.EnsureRunningAsync(fixture.ModelName, ModelRole.Embedding, CancellationToken.None);
        AssertEx.False(launcher.Launches.TryDequeue(out _), "a process launched with the current pooling is reused.");
        AssertEx.Equal(relaunched.BaseAddress, reused.BaseAddress);
    }

    [Test]
    public async Task AFileReplacedUnderABusyEmbedder_LetsTheInFlightRequestFinish_ThenTheNextRequestGetsTheNewPooling()
    {
        await using var fixture = await InstalledEmbedder.CreateAsync("acme/arctic-embed-GGUF", poolingType: 2);
        var launcher = new FakeProcessLauncher();
        await using var supervisor = SupervisorFactory.Create(launcher, modelStore: fixture.Store);

        await supervisor.EnsureRunningAsync(fixture.ModelName, ModelRole.Embedding, CancellationToken.None);
        AssertEx.True(launcher.Launches.TryDequeue(out _));
        var old = launcher.Handles.Single();
        var oldProcess = AssertEx.NotNull(supervisor.GetRegisteredProcess(fixture.ModelName, ModelRole.Embedding));
        var inFlight = AssertEx.NotNull(supervisor.TryAcquireInferenceLease(fixture.ModelName, ModelRole.Embedding).Lease);

        await fixture.ReplaceFileAsync(poolingType: 1);
        var next = supervisor.EnsureRunningAsync(fixture.ModelName, ModelRole.Embedding, CancellationToken.None);

        // The replacement is detected once the old process is either draining or (the defect) already killed.
        await AssertEx.EventuallyAsync(() => oldProcess.IsEvicting || old.WasTreeKilled, TestBudgets.Contended, "the replacement was never detected.");
        AssertEx.False(old.WasTreeKilled, "the in-flight request's process is not killed under it.");
        await AssertEx.StaysIncompleteAsync(next, "the replacement waits for the request still running on the old process.");
        AssertEx.False(inFlight.WasEjected);
        AssertEx.True(supervisor.TryAcquireInferenceLease(fixture.ModelName, ModelRole.Embedding).ProcessEvicting, "no new request starts on the old pooling.");

        inFlight.Dispose();
        await next;

        AssertEx.True(launcher.Launches.TryDequeue(out var replacement), "the next request gets a process launched for the new file.");
        AssertEx.Equal("mean", Pooling(replacement!));
        AssertEx.True(old.WasTreeKilled, "the drained process is torn down once its request finished.");
    }

    [Test]
    public async Task AReplacementWhoseOldProcessStaysBusyPastTheDrainWindow_IsRefused_AndTheBusyProcessKeepsServing()
    {
        await using var fixture = await InstalledEmbedder.CreateAsync("acme/arctic-embed-GGUF", poolingType: 2);
        var launcher = new FakeProcessLauncher();
        var options = new LlamaServerSupervisorOptions
        {
            IdleTimeToLive = TimeSpan.FromHours(1),
            MaxLoadedProcesses = 3,
            MaxRestartAttempts = 3,
            EjectDrainTimeout = TimeSpan.FromMilliseconds(50)
        };
        await using var supervisor = SupervisorFactory.Create(launcher, modelStore: fixture.Store, options: options);

        await supervisor.EnsureRunningAsync(fixture.ModelName, ModelRole.Embedding, CancellationToken.None);
        AssertEx.True(launcher.Launches.TryDequeue(out _));
        using var inFlight = AssertEx.NotNull(supervisor.TryAcquireInferenceLease(fixture.ModelName, ModelRole.Embedding).Lease);

        await fixture.ReplaceFileAsync(poolingType: 1);
        await AssertEx.ThrowsAsync<LlamaRuntimeException>(() => supervisor.EnsureRunningAsync(fixture.ModelName, ModelRole.Embedding, CancellationToken.None));

        AssertEx.False(launcher.Handles.Single().WasTreeKilled, "a request outlasting the drain window is never killed.");
        AssertEx.False(launcher.Launches.TryDequeue(out _), "nothing launches beside the busy process under the same key.");
        AssertEx.False(AssertEx.NotNull(supervisor.GetRegisteredProcess(fixture.ModelName, ModelRole.Embedding)).IsEvicting, "the drain's claim is given back.");
    }

    [Test]
    public async Task APoolingKeyPastTheHeaderReadLimit_RefusesTheEmbeddingSpawnOnce_WithThatReason_AndTheResolutionIsNotConfident()
    {
        // bge-m3's table says cls; this file declares mean, but only after a vocabulary larger than the (lowered) read limit.
        var tokens = Enumerable.Range(0, 80_000).Select(static index => $"token_{index}").ToArray();
        var bytes = new GgufHeaderBytesBuilder().WithString("general.architecture", Architecture)
                                                .WithUint32($"{Architecture}.context_length", value: 512)
                                                .WithStringArray("tokenizer.ggml.tokens", tokens)
                                                .WithUint32($"{Architecture}.pooling_type", value: 1)
                                                .Build();
        const long readCap = 1024 * 1024;
        AssertEx.True(bytes.Length > readCap, "the pooling key must sit past the read limit.");
        await using var fixture = await InstalledEmbedder.CreateAsync("CompendiumLabs/bge-m3-gguf", poolingType: null, fileBytes: bytes, localHeaderReadCapBytes: readCap);

        AssertEx.False(fixture.Resolution.IsConfident, "a pooling key the read never reached is no vector identity.");
        var outcome = await fixture.LaunchAsync(ModelRole.Embedding);
        AssertEx.Null(outcome.Spec, "the table's cls must not stand in for a declaration the read never reached.");
        AssertEx.Equal(TruncatedMessage, outcome.Failure?.Message);
    }

    [Test]
    public async Task ATruncatedHeaderWithoutAPoolingKey_IsNotRetried()
    {
        var store = new FakeModelStore
        {
            Listing = _ =>
            [
                Descriptor(poolingType: null) with
                {
                    HeaderTruncated = true
                }
            ]
        };
        var launcher = new FakeProcessLauncher();
        LlamaRuntimeException? failure = null;
        await using (var supervisor = SupervisorFactory.Create(launcher, modelStore: store))
        {
            try
            {
                await supervisor.EnsureRunningAsync(UnreadModel, ModelRole.Embedding, CancellationToken.None);
            }
            catch (LlamaRuntimeException exception)
            {
                failure = exception;
            }
        }

        AssertEx.Equal(TruncatedMessage, failure?.Message, "not the held-open retry message: rereading the same bytes cannot change it.");
        AssertEx.Equal(1, store.ListCalls, "a deterministic refusal burns no restart attempts.");
        AssertEx.False(launcher.Launches.TryDequeue(out _));
    }

    private static string Pooling(LlamaServerLaunchSpec spec) =>
        spec.Arguments[spec.Arguments.ToList().IndexOf("--pooling") + 1];

    private static LocalModelDescriptor Descriptor(long? poolingType) =>
        new()
        {
            ModelName = UnreadModel,
            ProviderName = RuntimeIds.LlamaCpp,
            IsAvailable = true,
            SizeBytes = null,
            ModifiedAt = null,
            MaxContextTokens = null,
            PoolingType = poolingType
        };

    private static void SkipWhenPrivileged()
    {
        if (Environment.IsPrivilegedProcess)
        {
            Skip.Test("BLOCKED: a privileged process reads the file whatever mode this test denies the read with.");
        }
    }

    /// <summary>What one spawn attempt produced: the launched spec, or the failure that refused it.</summary>
    private sealed class LaunchOutcome
    {
        public required LlamaServerLaunchSpec? Spec { get; init; }

        public required Exception? Failure { get; init; }
    }

    /// <summary>One embedding GGUF installed in a real store, with the supervisor and the knowledge base each reading it their own way.</summary>
    private sealed class InstalledEmbedder : IAsyncDisposable
    {
        private readonly TempDirectory _dir;
        private readonly GgufModelRegistry _registry;
        private readonly HuggingFaceGgufStore _store;
        private readonly string _localPath;
        private bool _disagreementLogged;

        private InstalledEmbedder(TempDirectory dir,
            GgufModelRegistry registry,
            HuggingFaceGgufStore store,
            string modelName,
            EmbeddingModelResolution resolution,
            string localPath)
        {
            _localPath = localPath;
            _dir = dir;
            _registry = registry;
            _store = store;
            ModelName = modelName;
            Resolution = resolution;
        }

        public string ModelName { get; }

        public EmbeddingModelResolution Resolution { get; }

        public bool DisagreementLogged => Volatile.Read(ref _disagreementLogged);

        public HuggingFaceGgufStore Store => _store;

        public static async Task<InstalledEmbedder> CreateAsync(string repoId,
            long? poolingType,
            byte[]? fileBytes = null,
            bool unreadable = false,
            long localHeaderReadCapBytes = GgufHeaderReader.DefaultLocalReadCapBytes)
        {
            var dir = new TempDirectory("xe-embedding-pooling");
            var options = Infra.Options(dir.Path);
            var registry = Infra.Registry(options);

            var modelName = GgufModelName.Format(repoId, "Q8_0");
            var localPath = dir.FilePath("embedder.gguf");
            var bytes = fileBytes ?? Header(poolingType);
            await File.WriteAllBytesAsync(localPath, bytes);
            if (unreadable && !OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(localPath, UnixFileMode.None);
            }

            await registry.UpsertAsync(new GgufModelRegistryEntry
                {
                    ModelName = modelName,
                    RepoId = repoId,
                    FileName = "embedder.gguf",
                    Quant = "Q8_0",
                    LocalPath = localPath,
                    SizeBytes = bytes.Length,
                    Sha256 = null,
                    SourceRevision = Infra.Revision,
                    DownloadedAtUtc = DateTimeOffset.UnixEpoch
                },
                CancellationToken.None);

#pragma warning disable CA2000 // The download client retains this client; its throwing in-memory handler owns no sockets.
            var http = new HttpClient(new GgufStoreTestInfrastructure.ScriptedHandler(static (_, _) => throw new InvalidOperationException("Nothing here may download.")));
#pragma warning restore CA2000
            var store = Infra.Store(Infra.DownloadClient(http, Infra.NoTokenStore(), Infra.AbundantSpace(), options), Infra.DiscoveryWith(), registry, options,
                localHeaderReadCapBytes);

            // The knowledge base's view: the engine's llama.cpp listing of the store's descriptor, resolved as the pinned embedder.
            var routingId = RuntimeModelId.Format(RuntimeIds.LlamaCpp, modelName);
            var listed = (await store.ListInstalledModelsAsync(CancellationToken.None)).Single() with
            {
                // The shape LlamaCppServing.ListOfferableAsync gives every installed GGUF.
                ModelName = routingId,
                ProviderName = EngineRuntimeModelProvider.Name,
                RuntimeId = RuntimeIds.LlamaCpp,
                ArtifactKey = modelName,
                ServesEmbeddings = true
            };
            var provider = Substitute.For<ILocalModelProvider>();
            provider.ListModelsAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<LocalModelDescriptor>>([listed]));
            var resolver = new EmbeddingModelResolver(Options.Create(new KnowledgeBaseOptions()),
                new FakeNodeSettingsStore(new StoredNodeSettings
                {
                    KnowledgeEmbeddingModelName = routingId
                }));
            var resolution = await resolver.ResolveAsync(provider, CancellationToken.None);
            AssertEx.Equal(!unreadable && localHeaderReadCapBytes == GgufHeaderReader.DefaultLocalReadCapBytes,
                resolution.IsConfident,
                "a readable embedder resolves confidently; an unread one, or one cut by a lowered read limit, never does.");

            return new InstalledEmbedder(dir, registry, store, modelName, resolution, localPath);
        }

        /// <summary>Replaces the file under the unchanged registry row, as a re-download or a manual copy would.</summary>
        public async Task ReplaceFileAsync(long? poolingType)
        {
            var previous = File.GetLastWriteTimeUtc(_localPath);
            await File.WriteAllBytesAsync(_localPath, Header(poolingType));

            // The same length (one uint32 changed), so only the write time tells the store's header cache the file is new.
            File.SetLastWriteTimeUtc(_localPath, previous.AddMinutes(1));
        }

        /// <summary>Spawns the embedding process through the supervisor over the same store and returns its <c>--pooling</c> value.</summary>
        public async Task<string> LaunchedPoolingAsync()
        {
            var outcome = await LaunchAsync(ModelRole.Embedding);
            AssertEx.Null(outcome.Failure);
            AssertEx.NotNull(outcome.Spec, "the embedding process must have been launched.");
            var arguments = outcome.Spec!.Arguments;
            var flag = arguments.ToList().IndexOf("--pooling");
            AssertEx.True(flag >= 0, "an embedding launch always carries --pooling.");
            return arguments[flag + 1];
        }

        /// <summary>Spawns <paramref name="role" /> over the same store; returns the launched spec or the spawn's failure.</summary>
        public async Task<LaunchOutcome> LaunchAsync(ModelRole role)
        {
            var launcher = new FakeProcessLauncher();
            var logger = new OnInformationLogger<LlamaServerProcessSupervisor>(DisagreementLogPrefix, () => Volatile.Write(ref _disagreementLogged, value: true));
            Exception? failure = null;
            await using (var supervisor = SupervisorFactory.Create(launcher, modelStore: _store, logger: logger))
            {
                try
                {
                    await supervisor.EnsureRunningAsync(ModelName, role, CancellationToken.None);
                }
                catch (LlamaRuntimeException exception)
                {
                    failure = exception;
                }
            }

            return new LaunchOutcome
            {
                Spec = launcher.Launches.TryDequeue(out var spec) ? spec : null,
                Failure = failure
            };
        }

        /// <summary>The identity a native vector from this embedder is stored under.</summary>
        public string VectorIdentity()
        {
            return KnowledgeEmbeddingVectorPolicy.Transform(Resolution, new float[]
            {
                0.1f,
                0.2f,
                0.3f,
                0.4f
            }, KnowledgeEmbeddingVectorMode.Native).Identity;
        }

        private static byte[] Header(long? poolingType)
        {
            var header = new GgufHeaderBytesBuilder().WithString("general.architecture", Architecture)
                                                     .WithUint32($"{Architecture}.context_length", value: 512);
            if (poolingType is { } declared)
            {
                header.WithUint32($"{Architecture}.pooling_type", (uint)declared);
            }

            return header.Build();
        }

        public ValueTask DisposeAsync()
        {
            if (!OperatingSystem.IsWindows() && File.Exists(_localPath))
            {
                File.SetUnixFileMode(_localPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            _registry.Dispose();
            _dir.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
