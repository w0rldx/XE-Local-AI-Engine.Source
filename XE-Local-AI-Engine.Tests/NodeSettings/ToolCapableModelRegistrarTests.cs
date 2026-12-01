namespace XE_Local_AI_Engine.Tests.NodeSettings;

using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Client.Services.NodeSettings.Implementation;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     <see cref="ToolCapableModelRegistrar" />: feeds the template-detected tool capability of installed GGUF models
///     into the persisted <c>AgentHome:ToolCapableModels</c> allow-list that gates tool calling.
/// </summary>
/// <remarks>
///     REGRESSION: the shipped allow-list named two
///     previous-generation models (<c>qwen3:8b</c>, a Qwen2.5-3B GGUF). None of the current models the advisor ranks and
///     downloads appeared in it — including tool-capable ones — so a user who followed the app's OWN recommendation got
///     no tool calling and no explanation. The capability was already detected by <c>GgufCapabilityDetector</c> and
///     already persisted as <see cref="LocalModelDescriptor.IsToolCapable" />; nothing consumed it.
/// </remarks>
[Category(TestCategories.Unit)]
public sealed class ToolCapableModelRegistrarTests
{
    private const string ToolCapableGguf = "unsloth/Qwen3.6-27B-MTP-GGUF:Q4_K_M";
    private const string PlainGguf = "some/Plain-Chat-GGUF:Q4_K_M";
    private const string SiblingGguf = "sibling/Tooling-GGUF:Q4_K_M";

    // The allow-list holds routing ids (what a turn names its model by); the GGUF store and the download path use artifact keys.
    private const string ToolCapableId = "rt:llamacpp/" + ToolCapableGguf;
    private const string PlainId = "rt:llamacpp/" + PlainGguf;
    private const string SiblingId = "rt:llamacpp/" + SiblingGguf;

    [Test]
    public async Task RegisterIfToolCapable_WhenModelAdvertisesTools_AddsItToTheAllowList()
    {
        var store = NewSettingsStore(existing: ["qwen3:8b"]);
        using var registrar = NewRegistrar(store, Descriptor(ToolCapableGguf, isToolCapable: true));

        var added = await registrar.RegisterIfToolCapableAsync(ToolCapableGguf, CancellationToken.None);

        AssertEx.True(added, "A tool-capable model should be admitted to the allow-list.");
        var saved = CapturedWrite(store);
        AssertEx.Contains(saved.ToolCapableModels!, ToolCapableId);

        // Additive only: an operator-curated entry must survive.
        AssertEx.Contains(saved.ToolCapableModels!, "qwen3:8b");
    }

    [Test]
    public async Task RegisterIfToolCapable_WhenModelDoesNotAdvertiseTools_DoesNotAddIt()
    {
        // Detection must only ever GRANT capability here. A plain chat template stays out, so the gate keeps denying
        // high-risk tools (run_in_agent_home + every MCP tool) to a model that cannot drive them.
        var store = NewSettingsStore(existing: ["qwen3:8b"]);
        using var registrar = NewRegistrar(store, Descriptor(PlainGguf, isToolCapable: false));

        var added = await registrar.RegisterIfToolCapableAsync(PlainGguf, CancellationToken.None);

        AssertEx.False(added, "A model whose template advertises no tools must not be admitted.");
        AssertEx.Equal(expected: 0, store.WriteCount);
    }

    [Test]
    public async Task RegisterIfToolCapable_WhenAlreadyListed_DoesNotRewriteSettings()
    {
        // A write invalidates and re-primes the settings cache and is reached on every completed download, so a
        // no-op must not churn it. UpdateAsync persists even when the mutation changes nothing, which is why the
        // registrar decides BEFORE it calls.
        var store = NewSettingsStore(existing: [ToolCapableId]);
        using var registrar = NewRegistrar(store, Descriptor(ToolCapableGguf, isToolCapable: true));

        var added = await registrar.RegisterIfToolCapableAsync(ToolCapableGguf, CancellationToken.None);

        AssertEx.False(added);
        AssertEx.Equal(expected: 0, store.WriteCount);
    }

    [Test]
    public async Task RegisterIfToolCapable_WhenModelIsNotInstalled_DoesNothing()
    {
        // A cloud model has no GGUF descriptor at all; it must not be admitted by this path.
        var store = NewSettingsStore(existing: []);
        using var registrar = NewRegistrar(store, Descriptor(PlainGguf, isToolCapable: true));

        var added = await registrar.RegisterIfToolCapableAsync("gpt-5-cloud", CancellationToken.None);

        AssertEx.False(added);
        AssertEx.Equal(expected: 0, store.WriteCount);
    }

    [Test]
    public async Task Backfill_AddsEveryInstalledToolCapableModel_AndLeavesTheRestAlone()
    {
        // Without the backfill the registration would only apply to FUTURE downloads, leaving every already-installed
        // model silently tool-less.
        var store = NewSettingsStore(existing: ["qwen3:8b"]);
        using var registrar = NewRegistrar(store,
            Descriptor(ToolCapableGguf, isToolCapable: true),
            Descriptor(PlainGguf, isToolCapable: false),
            Descriptor("another/Tooling-GGUF:Q4_K_M", isToolCapable: true));

        var added = await registrar.BackfillInstalledAsync(CancellationToken.None);

        AssertEx.Equal(expected: 2, added);
        var saved = CapturedWrite(store);
        AssertEx.Contains(saved.ToolCapableModels!, ToolCapableId);
        AssertEx.Contains(saved.ToolCapableModels!, "rt:llamacpp/another/Tooling-GGUF:Q4_K_M");
        AssertEx.Contains(saved.ToolCapableModels!, "qwen3:8b");
        AssertEx.False(saved.ToolCapableModels!.Contains(PlainId), "A non-tool-capable model must not be backfilled.");
    }

    [Test]
    public async Task Backfill_WhenEverythingIsAlreadyListed_DoesNotRewriteSettings()
    {
        // The backfill runs on EVERY startup, so a steady-state node must not rewrite the settings file each boot.
        var store = NewSettingsStore(existing: [ToolCapableId]);
        using var registrar = NewRegistrar(store, Descriptor(ToolCapableGguf, isToolCapable: true));

        var added = await registrar.BackfillInstalledAsync(CancellationToken.None);

        AssertEx.Equal(expected: 0, added);
        AssertEx.Equal(expected: 0, store.WriteCount);
    }

    [Test]
    public async Task RegisterIfToolCapable_StoresTheDescriptorsExactCasing()
    {
        // The gate compares Ordinal (case-SENSITIVE), so an entry stored in the caller's casing would not match the
        // model id the chat path presents. Presence is checked case-insensitively; the value stored is the descriptor's.
        var store = NewSettingsStore(existing: []);
        using var registrar = NewRegistrar(store, Descriptor(ToolCapableGguf, isToolCapable: true));

        var added = await registrar.RegisterIfToolCapableAsync(ToolCapableGguf.ToUpperInvariant(), CancellationToken.None);

        AssertEx.True(added);
        AssertEx.Contains(CapturedWrite(store).ToolCapableModels!, ToolCapableId);
    }

    [Test]
    public async Task RegisterIfToolCapable_WhenTheMachineKeyIsMintedBetweenTheLoadAndTheWrite_PersistsBothTheKeyAndTheModel()
    {
        // This registrar runs on every completed download and every boot, concurrently with IMachineKeyProvider minting
        // on the same node. The settings record is whole-file, so an allow-list written from the record this class
        // LOADED would carry that record's null machine key back over the freshly minted one — orphaning every frozen
        // inference profile, silently. The guard is that the merge is recomputed under the store's lock.
        var store = new FakeNodeSettingsStore(new StoredNodeSettings
            {
                ToolCapableModels = ["qwen3:8b"]
            },
            siblingWriteBeforeTheUpdate: latest => latest with
            {
                MachineKey = "minted-while-the-download-completed"
            });
        using var registrar = NewRegistrar(store, Descriptor(ToolCapableGguf, isToolCapable: true));

        var added = await registrar.RegisterIfToolCapableAsync(ToolCapableGguf, CancellationToken.None);

        AssertEx.True(added);
        AssertEx.Equal("minted-while-the-download-completed", store.Current.MachineKey,
            "the key minted in the window must survive the allow-list write.");
        AssertEx.Contains(store.Current.ToolCapableModels!, ToolCapableId);
        AssertEx.Contains(store.Current.ToolCapableModels!, "qwen3:8b");
    }

    [Test]
    public async Task RegisterIfToolCapable_WhenAnotherWriterAppendsBetweenThePreCheckAndTheWrite_KeepsItsEntryAndDoesNotDuplicateOurs()
    {
        // Two registrar paths race on a node that just finished two downloads: the backfill and the per-download
        // register. A list built from the pre-check snapshot would drop whatever the other one appended AND append a
        // second copy of the name it already added, because its de-dupe ran against a record that no longer exists.
        var store = new FakeNodeSettingsStore(new StoredNodeSettings
            {
                ToolCapableModels = ["qwen3:8b"]
            },
            siblingWriteBeforeTheUpdate: latest => latest with
            {
                ToolCapableModels = [.. latest.ToolCapableModels ?? [], SiblingId, ToolCapableId]
            });
        using var registrar = NewRegistrar(store, Descriptor(ToolCapableGguf, isToolCapable: true));

        var added = await registrar.RegisterIfToolCapableAsync(ToolCapableGguf, CancellationToken.None);

        AssertEx.False(added, "the sibling writer already added it, so nothing was added against the record on disk.");
        var stored = store.Current.ToolCapableModels!;
        AssertEx.Contains(stored, SiblingId, "the sibling's entry must not be dropped.");
        AssertEx.Contains(stored, "qwen3:8b");
        AssertEx.Equal(expected: 1,
            stored.Count(name => string.Equals(name, ToolCapableId, StringComparison.OrdinalIgnoreCase)),
            "the name must not be appended a second time.");
    }

    [Test]
    public async Task SyncRuntime_MakesTheRuntimesEntriesExactlyItsOfferedToolModels_AndKeepsEveryOtherEntryWhereItWas()
    {
        var vllm = VllmRuntime(Offered("kept", toolCapable: true), Offered("added", toolCapable: true), Offered("plain", toolCapable: false));
        // Another runtime's ids, a cloud name, a case variant and the retired slug are not this runtime's entries.
        var store = NewSettingsStore(["qwen3:8b", Vllm("kept"), Vllm("gone"), ToolCapableId, "RT:vllm/kept", "ext:xe-vllm/gone", Vllm("plain")]);
        using var registrar = NewRegistrar(store, [], vllm);

        await registrar.SyncRuntimeAsync(RuntimeIds.Vllm);

        AssertEx.Equal(string.Join(',', "qwen3:8b", Vllm("kept"), ToolCapableId, "RT:vllm/kept", "ext:xe-vllm/gone", Vllm("added")),
            string.Join(',', CapturedWrite(store).ToolCapableModels!));
    }

    [Test]
    public async Task SyncRuntime_WhenTheEntriesAlreadyMatch_DoesNotRewriteSettings()
    {
        var store = NewSettingsStore([Vllm("kept"), "qwen3:8b"]);
        using var registrar = NewRegistrar(store, [], VllmRuntime(Offered("kept", toolCapable: true)));

        await registrar.SyncRuntimeAsync(RuntimeIds.Vllm);

        AssertEx.Equal(0, store.WriteCount);
    }

    /// <summary>The same id going from tool-capable to not (or unoffered) loses its entry at the next sync.</summary>
    [Test]
    public async Task SyncRuntime_AfterTheSameModelStopsBeingToolCapable_RemovesItsEntry()
    {
        var vllm = VllmRuntime(Offered("model", toolCapable: true));
        var store = NewSettingsStore([]);
        using var registrar = NewRegistrar(store, [], vllm);
        await registrar.SyncRuntimeAsync(RuntimeIds.Vllm);
        AssertEx.Contains(store.Current.ToolCapableModels!, Vllm("model"));

        vllm.Offerable[0] = vllm.Offerable[0] with
        {
            IsToolCapable = false
        };
        await registrar.SyncRuntimeAsync(RuntimeIds.Vllm);

        AssertEx.Empty(store.Current.ToolCapableModels!);
    }

    /// <summary>A sync that read the state before a verification and a sync started after it: the verified tool model ends present.</summary>
    /// <remarks>The second sync waits for the first; unserialized, the first sync's stale write landed last and removed the entry.</remarks>
    [Test]
    public async Task SyncRuntime_StartedBeforeALaterVerification_EndsWithTheEntryPresent()
    {
        var vllm = VllmRuntime();
        var stored = NewSettingsStore([]);
        var firstLoad = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loads = 0;
        var store = Substitute.For<INodeSettingsStore>();
        store.LoadAsync(Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            if (Interlocked.Increment(ref loads) == 1)
            {
                await firstLoad.Task;
            }

            return stored.Current;
        });
        store.UpdateAsync(Arg.Any<Func<StoredNodeSettings, StoredNodeSettings>>(), Arg.Any<CancellationToken>())
             .Returns(call => stored.UpdateAsync(call.Arg<Func<StoredNodeSettings, StoredNodeSettings>>(), CancellationToken.None));
        using var registrar = NewRegistrar(store, [], vllm);

        var beforeVerification = registrar.SyncRuntimeAsync(RuntimeIds.Vllm);
        vllm.Offerable.Add(Offered("model", toolCapable: true));
        var afterVerification = registrar.SyncRuntimeAsync(RuntimeIds.Vllm);
        firstLoad.SetResult();
        await beforeVerification;
        await afterVerification;

        AssertEx.Contains(stored.Current.ToolCapableModels!, Vllm("model"));
    }

    private static string Vllm(string key) =>
        RuntimeModelId.Format(RuntimeIds.Vllm, key);

    private static LocalModelDescriptor Offered(string key, bool toolCapable) =>
        new()
        {
            ModelName = Vllm(key),
            ProviderName = "engine",
            RuntimeId = RuntimeIds.Vllm,
            ArtifactKey = key,
            IsAvailable = true,
            SizeBytes = null,
            ModifiedAt = null,
            MaxContextTokens = null,
            IsToolCapable = toolCapable
        };

    private static FakeInferenceRuntime VllmRuntime(params LocalModelDescriptor[] offered)
    {
        var runtime = new FakeInferenceRuntime(RuntimeIds.Vllm);
        runtime.Offerable.AddRange(offered);
        return runtime;
    }

    private static ToolCapableModelRegistrar NewRegistrar(INodeSettingsStore store, params LocalModelDescriptor[] installed) =>
        NewRegistrar(store, installed, new FakeInferenceRuntime(RuntimeIds.Vllm));

    private static ToolCapableModelRegistrar NewRegistrar(INodeSettingsStore store, LocalModelDescriptor[] installed, FakeInferenceRuntime vllm)
    {
        var ggufStore = Substitute.For<IGgufModelStore>();
        ggufStore.ListInstalledModelsAsync(Arg.Any<CancellationToken>())
                 .Returns(Task.FromResult<IReadOnlyList<LocalModelDescriptor>>(installed));

        return new ToolCapableModelRegistrar(ggufStore, store, FakeInferenceRuntime.Registry(new FakeInferenceRuntime(RuntimeIds.LlamaCpp), vllm),
            NullLogger<ToolCapableModelRegistrar>.Instance);
    }

    private static FakeNodeSettingsStore NewSettingsStore(IReadOnlyList<string> existing) =>
        new(new StoredNodeSettings
        {
            ToolCapableModels = existing
        });

    private static StoredNodeSettings CapturedWrite(FakeNodeSettingsStore store)
    {
        AssertEx.Equal(expected: 1, store.WriteCount);
        return store.Saved!;
    }

    private static LocalModelDescriptor Descriptor(string modelName, bool isToolCapable) =>
        new()
        {
            ModelName = modelName,
            ProviderName = "llamacpp",
            IsAvailable = true,
            SizeBytes = null,
            ModifiedAt = null,
            MaxContextTokens = null,
            IsToolCapable = isToolCapable
        };
}
