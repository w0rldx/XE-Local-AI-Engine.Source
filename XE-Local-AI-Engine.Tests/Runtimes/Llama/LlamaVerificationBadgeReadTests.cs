namespace XE_Local_AI_Engine.Tests.Runtimes.Llama;

using System.Text.Json;
using NSubstitute;
using XE_Local_AI_Engine.Client.Persistence;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Chat;
using XE_Local_AI_Engine.Client.Services.Inference;
using XE_Local_AI_Engine.Client.Services.Runtimes.Llama;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.HuggingFace.Implementation;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Providers.LlamaServer.Options;
using XE_Local_AI_Engine.Tests.Providers.LlamaServer;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     Reading the llama badge, as the polled model list does: a stored pass holds while a fresh launch stamp equals the one Verify
///     stored, read from cheap launch inputs only, never through a resolve, a hardware probe or a runtime lookup.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class LlamaVerificationBadgeReadTests
{
    private const string Model = LlamaLoadTestRig.Model;

    [Test]
    public async Task ABadgeRead_ResolvesNothing_ProbesNoHardware_AndLooksUpNoRuntime()
    {
        var selector = new CountingVariantSelector();
        var binaries = new RemovableBinaryManager();
        var resolver = new CountingResolver();
        using var rig = new LlamaLoadTestRig(resolver: resolver, binaryManager: binaries, variantSelector: selector);
        binaries.Path = rig.BinaryPath;
        AssertEx.Equal(RuntimeActionOutcome.Completed, (await rig.LoadTest.RunAsync(Model, ModelRole.Chat, CancellationToken.None)).Outcome);
        var selections = selector.Calls;
        var lookups = binaries.FindCalls + binaries.EnsureCalls;
        var resolves = resolver.Calls;

        var status = await rig.Facet.GetAsync(Model, CancellationToken.None);

        AssertEx.True(status.Verified);
        AssertEx.False(status.Running, "a settled badge keeps no page polling.");
        AssertEx.Equal(selections, selector.Calls, "a badge read must not select the variant: that probes the GPU vendor.");
        AssertEx.Equal(lookups, binaries.FindCalls + binaries.EnsureCalls, "a badge read must not look up or acquire the runtime.");
        AssertEx.Equal(resolves, resolver.Calls, "a badge read must not resolve the launch.");
    }

    [Test]
    public async Task ABadgeRead_WithTheRuntimeRemoved_AcquiresNothing_AndShowsNoVerifiedTime()
    {
        var binaries = new RemovableBinaryManager();
        using var rig = new LlamaLoadTestRig(binaryManager: binaries);
        binaries.Path = rig.BinaryPath;
        AssertEx.Equal(RuntimeActionOutcome.Completed, (await rig.LoadTest.RunAsync(Model, ModelRole.Chat, CancellationToken.None)).Outcome);
        AssertEx.True((await rig.Facet.GetAsync(Model, CancellationToken.None)).VerifiedAtUtc is not null);

        File.Delete(rig.BinaryPath);
        var ensuresBefore = binaries.EnsureCalls;
        var status = await rig.Facet.GetAsync(Model, CancellationToken.None);

        AssertEx.Equal(ensuresBefore, binaries.EnsureCalls, "a badge read must never acquire or repair the runtime.");
        AssertEx.False(status.Verified, "no installed runtime is not the launch that passed.");
        AssertEx.Null(status.VerifiedAtUtc, "a badge that is not verified shows no verified time.");
    }

    [Test]
    public async Task Verify_OnANodeWithoutTheRuntime_FetchesItAsServingDoes_WhileTheBadgeReadNeverDoes()
    {
        var binaries = new RemovableBinaryManager
        {
            Installed = false
        };
        using var rig = new LlamaLoadTestRig(binaryManager: binaries);
        binaries.Path = rig.BinaryPath;

        var result = await rig.LoadTest.RunAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(RuntimeActionOutcome.Completed, result.Outcome, result.Message);
        AssertEx.True(binaries.Installed, "the Verify action fetches the runtime, as the first serving start would.");
        var ensuresBefore = binaries.EnsureCalls;
        AssertEx.True(await rig.IsVerifiedAsync());
        AssertEx.Equal(ensuresBefore, binaries.EnsureCalls, "a badge read acquires nothing.");
    }

    [Test]
    [Arguments(LaunchInput.Threads)]
    [Arguments(LaunchInput.Profile)]
    [Arguments(LaunchInput.Executable)]
    [Arguments(LaunchInput.RuntimeLibrary)]
    [Arguments(LaunchInput.KvVerdict)]
    [Arguments(LaunchInput.Gguf)]
    [Arguments(LaunchInput.Projector)]
    [Arguments(LaunchInput.InstalledRuntimeRecord)]
    [Arguments(LaunchInput.VariantPinSet)]
    [Arguments(LaunchInput.VariantPinCleared)]
    public async Task AStampedLaunchInputChange_ClearsThePass_WithoutAPendingRead(LaunchInput changed)
    {
        var inputs = new MutableInputs();
        var fallbacks = new FakeLaunchFallbackStore();
        using var rig = new LlamaLoadTestRig(GpuVariant.Cuda,
            fallbackStore: fallbacks,
            launchOptions: inputs.LaunchOptions,
            withProjector: changed == LaunchInput.Projector);
        rig.InstalledRuntime = new InstalledRuntimeState("b9692", "llama-b9692-bin-cuda.zip", new string('a', 64), GpuVariant.Cuda, DateTimeOffset.UnixEpoch);
        if (changed == LaunchInput.VariantPinCleared)
        {
            rig.VariantSignal.SetActive(GpuVariant.Cuda);
        }

        AssertEx.Equal(RuntimeActionOutcome.Completed, (await rig.LoadTest.RunAsync(Model, ModelRole.Chat, CancellationToken.None)).Outcome);
        AssertEx.True(await rig.IsVerifiedAsync(), "nothing changed yet.");

        switch (changed)
        {
            case LaunchInput.Threads:
                inputs.Threads = 3;
                break;
            case LaunchInput.Profile:
                inputs.Profile = inputs.Profile with
                {
                    UpdatedAtUtc = 2
                };
                break;
            case LaunchInput.Executable:
                await File.WriteAllTextAsync(rig.BinaryPath, "binary-revision-two");
                break;
            case LaunchInput.RuntimeLibrary:
                await File.WriteAllTextAsync(Path.Combine(Path.GetDirectoryName(rig.BinaryPath)!, "libggml-cuda.so"), "library");
                break;
            case LaunchInput.KvVerdict:
                fallbacks.Disable(GpuVariant.Cuda);
                break;
            case LaunchInput.Gguf:
                await File.WriteAllTextAsync(rig.ModelPath, "model-revision-two");
                break;
            case LaunchInput.Projector:
                // The weight stays installed and the next serving launch drops --mmproj: not the launch that passed.
                File.Delete(rig.ProjectorPath);
                break;
            case LaunchInput.InstalledRuntimeRecord:
                // A newer tag in its own directory: the old executable and its libraries stay untouched, only the record moved.
                rig.InstalledRuntime = rig.InstalledRuntime with
                {
                    Tag = "b9700"
                };
                break;
            case LaunchInput.VariantPinSet:
                // An operator selects the CPU build live; the selector serves it from the in-memory signal at the next launch.
                rig.VariantSignal.SetActive(GpuVariant.Cpu);
                break;
            case LaunchInput.VariantPinCleared:
                rig.VariantSignal.Clear();
                break;
        }

        var status = await rig.Facet.GetAsync(Model, CancellationToken.None);

        AssertEx.False(status.Verified, $"a {changed} change clears the pass.");
        AssertEx.False(status.Running, "the read answered; nothing is left pending for the page to poll.");
    }

    public enum LaunchInput
    {
        Threads,
        Profile,
        Executable,
        RuntimeLibrary,
        KvVerdict,
        Gguf,
        Projector,
        InstalledRuntimeRecord,
        VariantPinSet,
        VariantPinCleared
    }

    public enum NodeSetting
    {
        ChatCacheRamBudget,
        ContextSafetyMargin,
        RuntimeOverride
    }

    public enum Malformation
    {
        BlankKey,
        SplicedKey,
        NoVerifiedTime,
        NoExecutableDigest,
        MalformedExecutableDigest,
        NoProjectionIdentity,
        MalformedProjectionIdentity
    }

    [Test]
    [Arguments(NodeSetting.ChatCacheRamBudget)]
    [Arguments(NodeSetting.ContextSafetyMargin)]
    [Arguments(NodeSetting.RuntimeOverride)]
    public async Task ANodeWithAnotherLaunchSetting_ReadsThePassAsNotVerified(NodeSetting changed)
    {
        using var rig = new LlamaLoadTestRig();
        AssertEx.Equal(RuntimeActionOutcome.Completed, (await rig.LoadTest.RunAsync(Model, ModelRole.Chat, CancellationToken.None)).Outcome);
        AssertEx.True(await rig.IsVerifiedUnderAsync(new LlamaServerLaunchPolicyOptions()),
            "a restart with the same settings is the same launch.");

        var verified = changed switch
        {
            // --cache-ram 0 switches the host prompt cache off for every chat spawn.
            NodeSetting.ChatCacheRamBudget => await rig.IsVerifiedUnderAsync(supervisorOptions: new LlamaServerSupervisorOptions
            {
                ChatCacheRamMiB = 0
            }),
            NodeSetting.ContextSafetyMargin => await rig.IsVerifiedUnderAsync(new LlamaServerLaunchPolicyOptions
            {
                ContextSafetyMarginTokens = 512
            }),
            _ => await rig.IsVerifiedUnderAsync(overrideOptions: new LlamaServerRuntimeOverrideOptions
            {
                ServerPath = rig.BinaryPath,
                Variant = GpuVariant.Cpu
            })
        };

        AssertEx.False(verified, $"a {changed} change is another launch.");
    }

    [Test]
    public void TheStampsNodeConfiguration_CarriesTheFingerprintsVersionedContextAllocation()
    {
        var policy = new LlamaServerLaunchPolicyOptions();
        var contextAllocation = JsonSerializer.Serialize(LaunchPolicyFingerprintProvider.ContextAllocationIdentity(policy));

        AssertEx.Contains(LlamaCppLoadTest.NodeConfigurationIdentity(policy, new LlamaServerSupervisorOptions()), contextAllocation);
        AssertEx.Contains(contextAllocation, $"\"policyVersion\":{LlamaServerLaunchPolicyOptions.ContextAllocationPolicyVersion}");
        AssertEx.Contains(contextAllocation, $"\"chatTiers\":{JsonSerializer.Serialize(LlamaServerLaunchPolicyOptions.ChatContextTiers)}");
    }

    [Test]
    public async Task AnAdaptersBaseModelChange_ClearsThePass()
    {
        const string baseModel = "org/Base-GGUF:Q4_K_M";
        using var rig = new LlamaLoadTestRig();
        var basePath = Path.Combine(Path.GetDirectoryName(rig.ModelPath)!, "base.gguf");
        await File.WriteAllTextAsync(basePath, "base-revision-1");
        var adapter = AssertEx.NotNull(await rig.Registry.FindAsync(Model, CancellationToken.None)) with
        {
            AdapterFileName = "adapter.gguf",
            BaseModelName = baseModel
        };
        rig.Registry.FindAsync(Model, Arg.Any<CancellationToken>()).Returns(Task.FromResult<GgufModelRegistryEntry?>(adapter));
        rig.Registry.FindAsync(baseModel, Arg.Any<CancellationToken>()).Returns(Task.FromResult<GgufModelRegistryEntry?>(adapter with
        {
            ModelName = baseModel,
            LocalPath = basePath,
            AdapterFileName = null,
            BaseModelName = null
        }));
        rig.ManifestKeys.Add(baseModel);
        AssertEx.Equal(RuntimeActionOutcome.Completed, (await rig.LoadTest.RunAsync(Model, ModelRole.Chat, CancellationToken.None)).Outcome);
        AssertEx.True(await rig.IsVerifiedAsync(), "nothing changed yet.");

        await File.WriteAllTextAsync(basePath, "base-revision-two");

        AssertEx.False(await rig.IsVerifiedAsync(), "the adapter launches over another base model now.");
    }

    /// <summary>
    ///     A manifest that stays readable but stale (a sidecar adoption whose rewrite failed) omits the model: the stamp has no
    ///     weight to bind, so Verify grants nothing and a stored pass reads not verified, whatever replaced the weight since.
    /// </summary>
    [Test]
    public async Task AModelTheManifestOmits_IsNeitherVerifiedNorVerifiable()
    {
        using var rig = new LlamaLoadTestRig();
        AssertEx.Equal(RuntimeActionOutcome.Completed, (await rig.LoadTest.RunAsync(Model, ModelRole.Chat, CancellationToken.None)).Outcome);
        AssertEx.True(await rig.IsVerifiedAsync(), "nothing changed yet.");

        _ = rig.ManifestKeys.Remove(Model);

        AssertEx.False(await rig.IsVerifiedAsync(), "a pass with no weight identity to compare is no pass.");
        var result = await rig.LoadTest.RunAsync(Model, ModelRole.Chat, CancellationToken.None);
        AssertEx.Equal(RuntimeActionOutcome.Failed, result.Outcome);
        AssertEx.Equal(LlamaCppLoadTest.NotPrepared, result.Message);
        AssertEx.Null(AssertEx.NotNull(await rig.Store.GetAsync(Model, CancellationToken.None)).Key, "Verify stored no pass without the weight's identity.");
    }

    public enum MissingMember
    {
        AdapterBase,
        ExternalDraft
    }

    /// <summary>A file the launch loads besides the weight is gone: Verify grants nothing rather than stamp its absence.</summary>
    [Test]
    [Arguments(MissingMember.AdapterBase)]
    [Arguments(MissingMember.ExternalDraft)]
    public async Task AMissingLaunchMember_FailsVerify(MissingMember missing)
    {
        using var directory = new TempDirectory("llama-missing-member");
        var absent = directory.FilePath("absent.gguf");
        using var rig = new LlamaLoadTestRig(supervisorOptions: missing == MissingMember.ExternalDraft
            ? new LlamaServerSupervisorOptions
            {
                SpeculativeMode = "draft-simple",
                SpeculativeDraftModelPath = absent
            }
            : null);
        if (missing == MissingMember.AdapterBase)
        {
            const string baseModel = "org/Base-GGUF:Q4_K_M";
            var adapter = AssertEx.NotNull(await rig.Registry.FindAsync(Model, CancellationToken.None)) with
            {
                AdapterFileName = "adapter.gguf",
                BaseModelName = baseModel
            };
            rig.Registry.FindAsync(Model, Arg.Any<CancellationToken>()).Returns(Task.FromResult<GgufModelRegistryEntry?>(adapter));
            rig.Registry.FindAsync(baseModel, Arg.Any<CancellationToken>()).Returns(Task.FromResult<GgufModelRegistryEntry?>(adapter with
            {
                ModelName = baseModel,
                LocalPath = absent,
                AdapterFileName = null,
                BaseModelName = null
            }));
            rig.ManifestKeys.Add(baseModel);
        }

        var result = await rig.LoadTest.RunAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(RuntimeActionOutcome.Failed, result.Outcome, result.Message);
        AssertEx.Null((await rig.Store.GetAsync(Model, CancellationToken.None))?.Key, "no pass stamps a missing launch member.");
    }

    /// <summary>
    ///     Serving's executable selection moved (a preferred path that reappeared beside an alternate layout, a raised runtime
    ///     floor) while every file of the verified executable stayed as it was: the badge follows the selection, not the old row.
    /// </summary>
    [Test]
    public async Task AChangedExecutableSelection_ClearsThePass_AndAnUnknownOneFailsClosed()
    {
        var binaries = new RemovableBinaryManager();
        using var rig = new LlamaLoadTestRig(binaryManager: binaries);
        binaries.Path = rig.BinaryPath;
        AssertEx.Equal(RuntimeActionOutcome.Completed, (await rig.LoadTest.RunAsync(Model, ModelRole.Chat, CancellationToken.None)).Outcome);
        AssertEx.True(await rig.IsVerifiedAsync(), "nothing changed yet.");

        binaries.Selected = Path.Combine(Path.GetDirectoryName(rig.BinaryPath)!, "build", "bin", Path.GetFileName(rig.BinaryPath));
        AssertEx.False(await rig.IsVerifiedAsync(), "serving selects another executable now.");

        binaries.Selected = rig.BinaryPath;
        AssertEx.True(await rig.IsVerifiedAsync(), "the selection is back on the verified executable.");

        binaries.Installed = false;
        AssertEx.False(await rig.IsVerifiedAsync(), "a selection the filesystem cannot tell is no pass.");
    }

    /// <summary>
    ///     A concurrent ensure served another tag after Verify's capture, so both stamps hash the other executable's selection
    ///     next to the probed executable's bundle: Verify stores nothing, and the other executable never reads verified.
    /// </summary>
    [Test]
    public async Task AVerifyWhoseSelectionMovesToAnotherExecutableAfterCapture_FailsWithoutStoringAPass()
    {
        var binaries = new RemovableBinaryManager();
        using var rig = new LlamaLoadTestRig(binaryManager: binaries);
        binaries.Path = rig.BinaryPath;
        var other = TwinExecutable(rig.BinaryPath);
        binaries.OnEnsure = () => binaries.Selected = other;

        var result = await rig.LoadTest.RunAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(RuntimeActionOutcome.Failed, result.Outcome, result.Message);
        AssertEx.Null((await rig.Store.GetAsync(Model, CancellationToken.None))?.Key, "no pass certifies an executable serving does not select.");
        AssertEx.False(await rig.IsVerifiedAsync(), "the selected executable was never probed.");
    }

    /// <summary>
    ///     A pass for one executable whose stamp hashed another's selection (the two bundles alike by name, length and write
    ///     time): the badge does not carry the pass over to the executable serving selects.
    /// </summary>
    [Test]
    public async Task AStoredPassForAnotherExecutableThanTheSelection_ReadsNotVerified()
    {
        var binaries = new RemovableBinaryManager();
        using var rig = new LlamaLoadTestRig(binaryManager: binaries);
        var other = TwinExecutable(rig.BinaryPath);
        binaries.Path = other;
        AssertEx.Equal(RuntimeActionOutcome.Completed, (await rig.LoadTest.RunAsync(Model, ModelRole.Chat, CancellationToken.None)).Outcome);
        var pass = AssertEx.NotNull(await rig.Store.GetAsync(Model, CancellationToken.None));
        AssertEx.True(await rig.IsVerifiedAsync(), "control: the pass of the selected executable reads verified.");

        _ = await rig.Store.RecordPassAsync(pass with
        {
            ExecutablePath = rig.BinaryPath
        }, CancellationToken.None);

        AssertEx.False(await rig.IsVerifiedAsync(), "the pass's executable is not the one serving selects.");
    }

    // A second executable in its own tag directory, alike to the first by name, length and last-write time.
    private static string TwinExecutable(string executable)
    {
        var directory = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(executable)!, "other-tag"));
        var twin = Path.Combine(directory.FullName, Path.GetFileName(executable));
        File.Copy(executable, twin);
        File.SetLastWriteTimeUtc(twin, File.GetLastWriteTimeUtc(executable));
        return twin;
    }

    [Test]
    public async Task AnExternalDraftModelChange_ClearsThePass()
    {
        using var draftDirectory = new TempDirectory("llama-draft");
        var draftPath = draftDirectory.FilePath("draft.gguf");
        await File.WriteAllTextAsync(draftPath, "draft-revision-1");
        using var rig = new LlamaLoadTestRig(supervisorOptions: new LlamaServerSupervisorOptions
        {
            SpeculativeMode = "draft-simple",
            SpeculativeDraftModelPath = draftPath
        });
        AssertEx.Equal(RuntimeActionOutcome.Completed, (await rig.LoadTest.RunAsync(Model, ModelRole.Chat, CancellationToken.None)).Outcome);
        AssertEx.True(await rig.IsVerifiedAsync(), "nothing changed yet.");

        await File.WriteAllTextAsync(draftPath, "draft-revision-two");

        AssertEx.False(await rig.IsVerifiedAsync(), "the chat launch drafts with another GGUF now.");
    }

    [Test]
    [Arguments(Malformation.BlankKey)]
    [Arguments(Malformation.SplicedKey)]
    [Arguments(Malformation.NoVerifiedTime)]
    [Arguments(Malformation.NoExecutableDigest)]
    [Arguments(Malformation.MalformedExecutableDigest)]
    [Arguments(Malformation.NoProjectionIdentity)]
    [Arguments(Malformation.MalformedProjectionIdentity)]
    public async Task APassShortOfAProductionPassesShape_ReadsAsNotVerified(Malformation malformation)
    {
        using var rig = new LlamaLoadTestRig();
        AssertEx.Equal(RuntimeActionOutcome.Completed, (await rig.LoadTest.RunAsync(Model, ModelRole.Chat, CancellationToken.None)).Outcome);
        var pass = AssertEx.NotNull(await rig.Store.GetAsync(Model, CancellationToken.None));
        _ = await rig.Store.RecordPassAsync(pass, CancellationToken.None);
        AssertEx.True(await rig.IsVerifiedAsync(), "the stored pass, written again unchanged, still reads verified.");

        _ = await rig.Store.RecordPassAsync(malformation switch
            {
                Malformation.BlankKey => pass with
                {
                    Key = " "
                },
                Malformation.SplicedKey => pass with
                {
                    Key = new string('0', 64)
                },
                Malformation.NoVerifiedTime => pass with
                {
                    VerifiedAtUtc = null
                },
                Malformation.NoExecutableDigest => pass with
                {
                    ExecutableSha256 = null
                },
                Malformation.MalformedExecutableDigest => pass with
                {
                    ExecutableSha256 = "not-a-digest"
                },
                Malformation.MalformedProjectionIdentity => pass with
                {
                    LaunchProjectionIdentity = "x"
                },
                _ => pass with
                {
                    LaunchProjectionIdentity = null
                }
            },
            CancellationToken.None);

        AssertEx.False(await rig.IsVerifiedAsync(), $"a pass with {malformation} is not a pass Verify stores.");
    }

    [Test]
    public async Task AModelListOfStoredPasses_ReadsEachSharedLaunchInputOnce_AndABadgeOutsideAListReadsAfresh()
    {
        var binaries = new RemovableBinaryManager();
        using var rig = new LlamaLoadTestRig(binaryManager: binaries, realRegistry: true);
        binaries.Path = rig.BinaryPath;
        AssertEx.Equal(RuntimeActionOutcome.Completed, (await rig.LoadTest.RunAsync(Model, ModelRole.Chat, CancellationToken.None)).Outcome);
        var registry = (GgufModelRegistry)rig.Registry;
        var pass = AssertEx.NotNull(await rig.Store.GetAsync(Model, CancellationToken.None));
        var installed = AssertEx.NotNull(await registry.FindAsync(Model, CancellationToken.None));
        string[] others = ["org/Second-GGUF:Q4_K_M", "org/Third-GGUF:Q4_K_M", "org/Fourth-GGUF:Q4_K_M"];
        foreach (var other in others)
        {
            var path = Path.Combine(Path.GetDirectoryName(rig.ModelPath)!, $"{other.Replace('/', '-').Replace(':', '-')}.gguf");
            await File.WriteAllTextAsync(path, other);
            await registry.UpsertAsync(installed with
            {
                ModelName = other,
                FileName = Path.GetFileName(path),
                LocalPath = path,
                SizeBytes = new FileInfo(path).Length,
                RegistryRevision = null
            }, CancellationToken.None);
            _ = await rig.Store.RecordPassAsync(pass with
            {
                ArtifactKey = other
            }, CancellationToken.None);
        }

        var manifestReads = registry.ManifestReadCount;
        var documentReads = rig.Store.DocumentReadCount;
        var runtimeReads = rig.InstalledRuntimeReads;
        var selections = binaries.SelectionReads;
        IReadOnlyList<RuntimeVerificationStatus> statuses;
        using (GgufInstalledListingScope.Begin())
        {
            statuses = await Task.WhenAll(others.Prepend(Model).Select(key => rig.Facet.GetAsync(key, CancellationToken.None)));
        }

        AssertEx.True(statuses[0].Verified, "the shared reads still answer the real pass.");
        AssertEx.Equal(manifestReads + 1, registry.ManifestReadCount, "one registry manifest read for the whole list.");
        AssertEx.Equal(documentReads + 1, rig.Store.DocumentReadCount, "one verification document read for the whole list.");
        AssertEx.Equal(runtimeReads + 1, rig.InstalledRuntimeReads, "one installed-runtime record read for the whole list.");
        AssertEx.Equal(selections + 1, binaries.SelectionReads, "one executable selection for the list's one variant.");

        // Control: the same badges outside a list (as Verify reads them) read each input per row.
        runtimeReads = rig.InstalledRuntimeReads;
        selections = binaries.SelectionReads;
        foreach (var key in others.Prepend(Model))
        {
            _ = await rig.Facet.GetAsync(key, CancellationToken.None);
        }

        AssertEx.Equal(runtimeReads + others.Length + 1, rig.InstalledRuntimeReads);
        AssertEx.Equal(selections + others.Length + 1, binaries.SelectionReads);
    }

    [Test]
    public async Task ABadgeRead_NeverAdoptsASidecarModel_NorRewritesTheRegistryManifest()
    {
        using var rig = new LlamaLoadTestRig(realRegistry: true);
        AssertEx.Equal(RuntimeActionOutcome.Completed, (await rig.LoadTest.RunAsync(Model, ModelRole.Chat, CancellationToken.None)).Outcome);
        var modelsDirectory = Path.GetDirectoryName(rig.ModelPath)!;
        const string acquired = "Local/Acquired:Q4_K_M";
        await SeedAcquiredModelMissingFromTheManifestAsync(modelsDirectory, acquired);
        var manifestPath = Path.Combine(modelsDirectory, "index.json");
        var manifest = await File.ReadAllBytesAsync(manifestPath);
        var lastWrite = File.GetLastWriteTimeUtc(manifestPath);

        var status = await rig.Facet.GetAsync(Model, CancellationToken.None);

        AssertEx.True(status.Verified);
        AssertEx.Equal(Convert.ToHexString(manifest), Convert.ToHexString(await File.ReadAllBytesAsync(manifestPath)), "a badge read never rewrites the manifest.");
        AssertEx.Equal(lastWrite, File.GetLastWriteTimeUtc(manifestPath));
        // Control: the repairing read the inventory owns does adopt it, so the badge read above really skipped a repair.
        AssertEx.NotNull(await rig.Registry.FindAsync(acquired, CancellationToken.None));
        AssertEx.Contains(await File.ReadAllTextAsync(manifestPath), acquired);
    }

    // A weight with a content-valid acquisition sidecar that the manifest does not list: a repairing read hashes the weight and adopts it.
    private static async Task SeedAcquiredModelMissingFromTheManifestAsync(string modelsDirectory, string modelName)
    {
        const string fileName = "acquired-Q4_K_M.gguf";
        var weightPath = Path.Combine(modelsDirectory, fileName);
        await File.WriteAllBytesAsync(weightPath, [1, 2, 3, 4]);
        var hash = await FileSha256.ComputeAsync(weightPath, CancellationToken.None);
        var fingerprint = GgufModelContentFingerprint.ComputeV1([
            new GgufModelContentMember
            {
                RelativePath = fileName,
                Role = InstalledModelPhysicalMemberRole.Weight,
                SizeBytes = 4,
                Sha256 = hash,
                OwningAliases = [modelName]
            }
        ]);
        var entry = new GgufModelRegistryEntry
        {
            ModelName = modelName,
            RepoId = modelName,
            FileName = fileName,
            Quant = "Q4_K_M",
            LocalPath = weightPath,
            SizeBytes = 4,
            Sha256 = hash,
            SourceRevision = $"sha256:{hash}",
            DownloadedAtUtc = DateTimeOffset.UnixEpoch,
            Role = GgufRole.Chat,
            Origin = LocalModelOrigin.Imported,
            SourceDisplayName = "source.gguf",
            MetadataSchemaVersion = GgufAcquisitionMetadata.CurrentSchemaVersion,
            ModelContentFingerprint = fingerprint
        };
        await GgufAcquisitionSidecar.WriteAsync(weightPath + GgufAcquisitionSidecar.Suffix,
            new GgufAcquisitionMetadata
            {
                SchemaVersion = GgufAcquisitionMetadata.CurrentSchemaVersion,
                RegistryRevision = GgufRegistryRevision.ComputeV1(entry, modelsDirectory),
                ModelName = entry.ModelName,
                Origin = LocalModelOrigin.Imported,
                LocalFileName = entry.FileName,
                Quantization = entry.Quant,
                WeightContentSha256 = hash,
                WeightSizeBytes = entry.SizeBytes,
                WeightMemberFingerprint = GgufMemberFingerprint.Compute(hash, entry.SizeBytes),
                SourceDisplayName = "source.gguf",
                AcquiredAtUtc = entry.DownloadedAtUtc,
                RegistryRepoId = entry.RepoId,
                RegistrySourceRevision = entry.SourceRevision,
                Role = entry.Role,
                ModelContentFingerprint = fingerprint
            },
            CancellationToken.None);
    }

    /// <summary>The stored launch inputs a badge read stamps, each changeable: the thread row and the profile row.</summary>
    private sealed class MutableInputs
    {
        public MutableInputs()
        {
            var options = Substitute.For<IModelLaunchOptionsStore>();
            options.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                   .Returns(_ => Task.FromResult<ModelLaunchOptionsRecord?>(Threads is { } threads
                       ? new ModelLaunchOptionsRecord
                       {
                           ModelName = Model,
                           Threads = threads,
                           ThreadsBatch = null,
                           UpdatedAtUtc = 1
                       }
                       : null));
            var profiles = Substitute.For<IInferenceProfileStore>();
            profiles.GetByKeyAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                    .Returns(_ => Task.FromResult<InferenceProfileRecord?>(Profile));
            LaunchOptions = LlamaCppLaunchOptionsTesting.Create(options, profiles);
        }

        public int? Threads { get; set; }

        /// <summary>An explored draft: the resolver serves explore whatever it holds, so only the stamp reads it.</summary>
        public InferenceProfileRecord Profile { get; set; } = new()
        {
            Id = Guid.NewGuid(),
            MachineKey = LlamaCppLaunchOptionsTesting.MachineKey,
            ModelName = Model,
            Role = (int)ModelRole.Chat,
            Backend = InferenceBackends.Cuda,
            LlamacppBuild = "b9692",
            Quant = "Q4_K_M",
            CtxSize = 8192,
            NGpuLayers = 32,
            TensorSplit = null,
            OverrideTensor = null,
            KvTypeK = null,
            KvTypeV = null,
            FlashAttn = false,
            NParams = null,
            IsMoe = false,
            ExpertCount = null,
            Status = InferenceProfileStatus.Explored,
            BenchmarkSnapshotId = null,
            CreatedAtUtc = 1,
            UpdatedAtUtc = 1
        };

        public LlamaCppLaunchOptions LaunchOptions { get; }
    }

    /// <summary>Explore, counting every resolve.</summary>
    private sealed class CountingResolver : IInferenceProfileResolver
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task<ResolvedLaunchArguments> ResolveAsync(string modelName, ModelRole role, GpuVariant backend, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(ResolvedLaunchArguments.Explore());
        }
    }

    /// <summary>The CPU variant, counting every selection (production selection can probe the GPU vendor).</summary>
    private sealed class CountingVariantSelector : IGpuVariantSelector
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task<GpuVariant> SelectVariantAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(GpuVariant.Cpu);
        }
    }

    /// <summary>One executable that can be removed; counts every lookup and acquiring call.</summary>
    private sealed class RemovableBinaryManager : ILlamaCppBinaryManager
    {
        private int _ensureCalls;
        private int _findCalls;
        private int _selectionReads;

        public string Path { get; set; } = string.Empty;

        public bool Installed { get; set; } = true;

        public int EnsureCalls => Volatile.Read(ref _ensureCalls);

        public int FindCalls => Volatile.Read(ref _findCalls);

        public int SelectionReads => Volatile.Read(ref _selectionReads);

        /// <summary>Runs as an ensure returns, as a concurrent ensure that served another tag would move the selection.</summary>
        public Action? OnEnsure { get; set; }

        public Task<LlamaBinary> EnsureBinaryAsync(GpuVariant variant, CancellationToken ct)
        {
            Interlocked.Increment(ref _ensureCalls);
            Installed = true;
            var binary = Binary(variant);
            OnEnsure?.Invoke();
            return Task.FromResult(binary);
        }

        public Task<LlamaBinary?> FindInstalledBinaryAsync(GpuVariant variant, CancellationToken ct)
        {
            Interlocked.Increment(ref _findCalls);
            return Task.FromResult(Installed ? Binary(variant) : null);
        }

        /// <summary>The executable serving selects, when it is not <see cref="Path" />.</summary>
        public string? Selected { get; set; }

        // A selection read, not a lookup: file probes only, as the real manager's.
        public Task<string?> FindSelectedServerPathAsync(GpuVariant variant, CancellationToken ct)
        {
            Interlocked.Increment(ref _selectionReads);
            return Task.FromResult(Installed ? Selected ?? Path : null);
        }

        public Task<LlamaBinary> InstallTagAsync(string tag, string assetName, string digestSha256, long expectedSize, GpuVariant variant, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<InstalledRuntimeState> AdoptCudaSourceBuildAsync(string buildBinDir, string tag, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task RemoveSourceBuildAsync(CancellationToken ct) =>
            Task.CompletedTask;

        private LlamaBinary Binary(GpuVariant variant) =>
            new()
            {
                ServerExecutablePath = Path,
                Version = "b9692",
                Variant = variant,
                IsPinnedFallback = true
            };
    }
}
