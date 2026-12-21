namespace XE_Local_AI_Engine.Tests.Strata;

using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using XE_Local_AI_Engine.Client.Services.Models;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Client.Services.Strata;
using XE_Local_AI_Engine.Client.Services.Strata.Serving;
using XE_Local_AI_Engine.Client.Services.Strata.Store;
using XE_Local_AI_Engine.Providers.Abstractions.Capabilities;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.OpenAICompat;
using XE_Local_AI_Engine.Providers.StableDiffusionCpp.Implementation;
using XE_Local_AI_Engine.Providers.Strata.Contracts;
using XE_Local_AI_Engine.Providers.WhisperCpp.Implementation;
using XE_Local_AI_Engine.Tests.Capacity;
using XE_Local_AI_Engine.Tests.Providers.HuggingFace;
using XE_Local_AI_Engine.Tests.Providers.Strata;
using XE_Local_AI_Engine.Tests.Testing;
using OS = TUnit.Core.Enums.OS;

[Category(TestCategories.Unit)]
[RunOn(OS.Linux)]
public sealed class StrataOperationsTests
{
    private static readonly StrataRecipe Recipe = StrataRecipe.Qwen36;

    [Test]
    public async Task Confirmation_BindsTheEnvironmentBytesAndSource_EvenWithAnIdenticalMtime()
    {
        await using var node = new Node();
        await node.InstallAsync();
        var entry = await node.OfferAsync();
        AssertEx.Equal(Recipe.SourceSha256, entry.SourceSha256);
        AssertEx.False(entry.Prepared);
        AssertEx.Null(entry.RemovalConfirmation);
        AssertEx.Equal(RuntimeActionOutcome.Refused, (await node.AddAsync(entry, entry.DerivedBytes + 1)).Outcome);
        await node.Runtime.InstallAsync(2, "0.2.36");
        AssertEx.Equal(RuntimeActionOutcome.Refused, (await node.AddAsync(entry)).Outcome);
        var latest = await node.OfferAsync();
        var stamp = File.GetLastWriteTimeUtc(node.Weight);
        await File.WriteAllTextAsync(node.Weight, "replaced");
        File.SetLastWriteTimeUtc(node.Weight, stamp);
        AssertEx.Equal(RuntimeActionOutcome.Refused, (await node.AddAsync(latest)).Outcome);
        AssertEx.Null(await node.Files.RegistrationAsync(Recipe, CancellationToken.None));
    }

    [Test]
    public async Task LowDiskAndRam_RefuseBeforeMarkingOrLaunching()
    {
        await using var node = new Node();
        await node.InstallAsync();
        var entry = await node.OfferAsync();
        node.Runtime.Space.GetAvailableFreeBytes(node.Files.StorageDirectory).Returns(entry.RequiredFreeBytes - 1);
        AssertEx.Equal(RuntimeActionOutcome.InsufficientDisk, (await node.AddAsync(entry)).Outcome);
        node.Runtime.Space.GetAvailableFreeBytes(node.Files.StorageDirectory).Returns(entry.RequiredFreeBytes);
        node.Ram = Recipe.PreparationRamBytes - 1;
        AssertEx.Equal(RuntimeActionOutcome.Busy, (await node.AddAsync(entry)).Outcome);
        AssertEx.Null(await node.Files.RegistrationAsync(Recipe, CancellationToken.None));
        AssertEx.Null(await node.Files.PublishedAsync(Recipe, CancellationToken.None));
    }

    [Test]
    public async Task CancelDuringPreparation_RetainsOwnershipUntilStopCanProveExit()
    {
        await using var node = new Node(new ImmediateTimerTimeProvider(DateTimeOffset.UnixEpoch));
        await node.InstallAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        node.Session.PrepareAsync(Arg.Any<Action<string>>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            call.Arg<Action<string>>()("Tokenizer");
            entered.SetResult();
            await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
        });
        node.Session.StopAsync().Returns(false, false, false, true);

        var entry = await node.OfferAsync();
        AssertEx.Equal(RuntimeActionOutcome.Started, (await node.AddAsync(entry)).Outcome);
        await entered.Task.WaitAsync(TestBudgets.Contended);
        AssertEx.Equal("Tokenizer", node.Server.Status.Phase);
        AssertEx.Equal(RuntimeArtifactState.Downloading, (await node.Artifacts.ListAsync(CancellationToken.None)).Models.Single().State);
        AssertEx.Equal(RuntimeActionOutcome.Busy, (await node.Runtime.Service.RemoveAsync(CancellationToken.None)).Outcome);
        _ = await AssertEx.ThrowsAsync<ModelOperationNotSupportedByProviderException>(() => node.Files.RemoveRegistrationAsync(Recipe, CancellationToken.None));

        AssertEx.Equal(RuntimeActionOutcome.Failed, (await node.Artifacts.CancelDownloadAsync(Recipe.ArtifactKey, CancellationToken.None)).Outcome);
        AssertEx.Equal("StopUnverified", node.Server.Status.Phase);
        _ = await node.Session.Received(3).StopAsync();
        AssertEx.NotNull(await node.Files.PublishedAsync(Recipe, CancellationToken.None));
        _ = await AssertEx.ThrowsAsync<ModelOperationNotSupportedByProviderException>(() => node.Files.RemoveRegistrationAsync(Recipe, CancellationToken.None));
        AssertEx.Equal(RuntimeActionOutcome.Completed, (await node.Server.StopAsync(force: true, CancellationToken.None)).Outcome);
        AssertEx.Equal("Stopped", node.Server.Status.Phase);
        AssertEx.Null(await node.Files.PublishedAsync(Recipe, CancellationToken.None));
        AssertEx.Equal(RuntimeArtifactState.Interrupted, (await node.Artifacts.ListAsync(CancellationToken.None)).Models.Single().State);
        AssertEx.Equal("original", await File.ReadAllTextAsync(node.Weight));
        AssertEx.True(await node.Files.RemoveRegistrationAsync(Recipe, CancellationToken.None));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RevokedDuringPreparation_SyncsToolsAfterExitEvenWithoutALocalNotification(bool local)
    {
        await using var node = new Node();
        await node.InstallAsync();
        if (local)
        {
            await node.Server.StartAsync(CancellationToken.None);
            node.Tools.ClearReceivedCalls();
        }

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        node.Session.PrepareAsync(Arg.Any<Action<string>>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
        });
        node.Session.StopAsync().Returns(true);
        var refreshed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        node.Tools.When(tools => tools.SyncRuntimeAsync(RuntimeIds.Strata, Arg.Any<CancellationToken>()))
            .Do(_ => refreshed.SetResult());

        AssertEx.Equal(RuntimeActionOutcome.Started, (await node.AddAsync(await node.OfferAsync())).Outcome);
        await entered.Task.WaitAsync(TestBudgets.Contended);
        var id = AssertEx.NotNull(node.Runtime.Store.Read().Saved.ActiveId);
        var revocation = node.Runtime.Catalog(2, null, id);
        AssertEx.Equal(RuntimeActionOutcome.Completed, (await node.Runtime.Service.ImportAsync(revocation, CancellationToken.None)).Outcome);
        if (!local)
        {
            // The session guard would see the changed policy on its next check.
            AssertEx.False(node.Runtime.Service.IsAuthorized(id));
            AssertEx.Equal(RuntimeActionOutcome.Completed, (await node.Server.StopAsync(force: true, CancellationToken.None)).Outcome);
        }

        await refreshed.Task.WaitAsync(TestBudgets.Contended);
        _ = await node.Session.Received(1).StopAsync();
        AssertEx.Equal("Stopped", node.Server.Status.Phase);
        await node.Tools.Received(1).SyncRuntimeAsync(RuntimeIds.Strata, Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Options_ValidatePerRecipe_RefuseReaders_AndInvalidateProofOnlyOnChange()
    {
        await using var node = new Node();
        var options = node.Options;
        var record = new StrataRegistration
        {
            Consumer = Guid.NewGuid(),
            Key = Recipe.StorageKey,
            Source = "model",
            State = RuntimeArtifactState.Downloaded,
            Proof = new string('a', 64),
            VerifiedAtUtc = TimeProvider.System.GetUtcNow()
        };
        await node.Files.SaveAsync(Recipe, record, CancellationToken.None);
        AssertEx.False(options.SchemaFor(Recipe.ArtifactKey).Fields.Single().Choices.Contains("131072"));
        AssertEx.True(options.SchemaFor(StrataRecipe.Qwen4.ArtifactKey).Fields.Single().Choices.Contains("131072"));
        AssertEx.Empty((await options.SetAsync(Recipe.ArtifactKey, Values("16384"), CancellationToken.None)).Errors);
        AssertEx.Equal(record, await node.Files.RegistrationAsync(Recipe, CancellationToken.None));
        foreach (var invalid in new[]
                 {
                     "131072",
                     "004096",
                     "4097",
                     "4096 --args"
                 })
        {
            AssertEx.Equal(1, (await options.SetAsync(Recipe.ArtifactKey, Values(invalid), CancellationToken.None)).Errors.Count);
        }

        await using (node.Files.Hold(Recipe, exclusive: false))
        {
            AssertEx.Equal(1, (await options.SetAsync(Recipe.ArtifactKey, Values("4096"), CancellationToken.None)).Errors.Count);
        }

        AssertEx.Equal(record, await node.Files.RegistrationAsync(Recipe, CancellationToken.None));
        AssertEx.Empty((await options.SetAsync(Recipe.ArtifactKey, Values("4096"), CancellationToken.None)).Errors);
        var changed = AssertEx.NotNull(await node.Files.RegistrationAsync(Recipe, CancellationToken.None));
        AssertEx.Equal(4096, changed.Context);
        AssertEx.Null(changed.Proof);
        AssertEx.Null(changed.VerifiedAtUtc);
        await options.ResetAsync(Recipe.ArtifactKey, CancellationToken.None);
        AssertEx.Equal("16384", (await options.GetAsync(Recipe.ArtifactKey, CancellationToken.None)).Values["max-context"].Choice);

        static LaunchOptionValues Values(string choice) =>
            new()
            {
                Values = new Dictionary<string, LaunchOptionValue>(StringComparer.Ordinal)
                {
                    ["max-context"] = new()
                    {
                        Choice = choice
                    }
                }
            };
    }

    [Test]
    public async Task DirectInference_DoesNotAdvertiseUnsupportedSignalsOrChangeCallerOptions()
    {
        var direct = new StrataDirectInference();
        var caps = await direct.GetCapabilitiesAsync(Recipe.ArtifactKey, CancellationToken.None);
        AssertEx.False(caps.ReasoningBudget || caps.Tokenize || caps.Timings || caps.TokenSpecialMarks);
        AssertEx.Equal(DirectInferenceLogprobs.None, caps.Logprobs);
        var options = new ChatOptions
        {
            AdditionalProperties = []
        };
        var shaped = direct.Shape(options, new DirectInferenceShaping
        {
            DisableThinking = true
        });
        AssertEx.Empty(options.AdditionalProperties);
        AssertEx.Equal(false, shaped.AdditionalProperties![ExternalProviderConstants.ThinkKey]);
    }

    private sealed class Node : IAsyncDisposable
    {
        private readonly TempDirectory _root = new("xe-strata");
        private readonly IdleHolderHarness _gpu = new();
        private readonly ServiceProvider _services;

        internal Node(TimeProvider? clock = null)
        {
            var registry = Substitute.For<IGgufModelRegistry>();
            var hardware = Substitute.For<IHardwareProfiler>();
            var sessions = Substitute.For<IStrataSessionFactory>();
            var snapshots = Substitute.For<IInstalledModelSnapshotCoordinator>();
            _services = new ServiceCollection().AddSingleton(snapshots).AddSingleton(Tools).BuildServiceProvider();
            var scopes = _services.GetRequiredService<IServiceScopeFactory>();
            Files = new StrataModelFiles(new FakeNodeDataDirectory(Path.Combine(_root.Path, "node")), GgufStoreTestInfrastructure.Options(_root.Path),
                registry, new ModelReferenceCleaner(Substitute.For<INodeSettingsStore>(), NullLogger<ModelReferenceCleaner>.Instance), scopes, NullLogger<StrataModelFiles>.Instance);
            var gpu = new StrataGpuAdmission(_gpu.Gate, _gpu.Broker, _gpu.Supervisor, new WhisperRuntimeActivityGate(),
                new ImageRuntimeActivityGate(), Substitute.For<IGpuModelLoadAdmission>(), scopes);
            Server = new StrataCoordinator(Files, Runtime.Service, sessions, gpu, Runtime.Space, hardware, clock ?? TimeProvider.System, NullLogger<StrataCoordinator>.Instance);
            Options = new StrataOptions(Files, Server, hardware);
            Artifacts = new StrataArtifacts(Server, Files, Runtime.Service);
            Runtime.Space.GetAvailableFreeBytes(_root.Path).Returns(long.MaxValue);
            hardware.GetProfileAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(_ => new HardwareProfile
            {
                TotalRamBytes = 32L << 30,
                AvailableRamBytes = Ram,
                VramKnown = true,
                GpuVendor = GpuVendor.Nvidia,
                GpuAccelAvailable = true,
                CpuCores = 8,
                FreeDiskBytes = 100L << 30,
                VramBytes = 32L << 30,
                AvailableVramBytes = 30L << 30
            });
            sessions.Create(Arg.Any<StrataRuntimeLease>(), Recipe, Arg.Any<string>(), Arg.Any<string>()).Returns(Session);
            var source = new GgufModelRegistryEntry
            {
                ModelName = "model",
                RepoId = "local/test",
                Quant = "UD-Q4_K_M",
                SourceRevision = "local",
                FileName = "original.gguf",
                LocalPath = Weight,
                SizeBytes = Recipe.SourceBytes,
                Sha256 = Recipe.SourceSha256,
                Role = GgufRole.Chat,
                DownloadedAtUtc = TimeProvider.System.GetUtcNow()
            };
            registry.ListAsync(Arg.Any<CancellationToken>()).Returns([source]);
            var member = new InstalledModelPhysicalMember(source.FileName, InstalledModelPhysicalMemberRole.Weight, Recipe.SourceBytes, Recipe.SourceSha256,
                null, [source.ModelName], true, null);
            var snapshot = new InstalledModelSnapshot(source.ModelName, "revision", [], "aliases", [member], "members", null, RuntimeIds.LlamaCpp,
                null, source.RepoId, source.SourceRevision, source.Quant, source.Role, "fingerprint");
            var domain = new KeyedCompositeLockDomain();
            snapshots.AcquireReadSnapshotAsync(source.ModelName, Arg.Any<CancellationToken>()).Returns(async _ =>
                new InstalledModelReadLease(snapshot, await domain.AcquireReadAsync(["read"], CancellationToken.None)));
        }

        internal IToolCapableModelRegistrar Tools { get; } = Substitute.For<IToolCapableModelRegistrar>();
        internal long Ram { get; set; } = 16L << 30;
        internal string Weight => Path.Combine(_root.Path, "original.gguf");
        internal StrataRuntimeHarness Runtime { get; } = new();
        internal IStrataSession Session { get; } = Substitute.For<IStrataSession>();
        internal StrataModelFiles Files { get; }
        internal StrataCoordinator Server { get; }
        internal StrataOptions Options { get; }
        internal StrataArtifacts Artifacts { get; }

        internal async Task InstallAsync()
        {
            await File.WriteAllTextAsync(Weight, "original");
            _ = await Runtime.InstallAsync();
        }

        internal async Task<RuntimeLocalPreparation> OfferAsync() =>
            (await Artifacts.ListAsync(CancellationToken.None)).LocalPreparations.Single();

        internal Task<RuntimeAddResult> AddAsync(RuntimeLocalPreparation entry, long? bytes = null) =>
            Artifacts.AddAsync(new RuntimeAddRequest
            {
                SourceArtifactKey = entry.SourceArtifactKey,
                ConfirmedDerivedBytes = bytes ?? entry.DerivedBytes,
                ManifestDigest = entry.ManifestDigest
            }, CancellationToken.None);

        public async ValueTask DisposeAsync()
        {
            await Server.DisposeAsync();
            await Runtime.DisposeAsync();
            await _gpu.DisposeAsync();
            await _services.DisposeAsync();
            _root.Dispose();
        }
    }
}
