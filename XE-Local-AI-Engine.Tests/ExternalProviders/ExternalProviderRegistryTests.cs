namespace XE_Local_AI_Engine.Tests.ExternalProviders;

using XE_Local_AI_Engine.Client.Services.ExternalProviders;
using XE_Local_AI_Engine.Client.Services.ExternalProviders.Implementation;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     The registry as the chat path consumes it: a cached projection that reflects a save without a restart, hands
///     out no keys, and answers the synchronous send-path question honestly, including "I do not know yet."
/// </summary>
[Category(TestCategories.Unit)]
public sealed class ExternalProviderRegistryTests
{
    [Test]
    public async Task ListRegistrationsAsync_WithNoConnections_ReturnsEmpty()
    {
        var registry = new ExternalProviderRegistry(new FakeExternalProviderStore());

        AssertEx.Empty(await registry.ListRegistrationsAsync(CancellationToken.None));
    }

    [Test]
    public async Task ListRegistrationsAsync_ProjectsEveryModelOfEveryConnection()
    {
        var registry = new ExternalProviderRegistry(new FakeExternalProviderStore(Connection("box-a", models: ["qwen3", "llama4"]),
            Connection("box-b", models: ["qwen3"])));

        var registrations = await registry.ListRegistrationsAsync(CancellationToken.None);

        AssertEx.Equal(3, registrations.Count);
        // The same backing model on two connections stays two distinct identities — the whole reason the id is
        // namespaced by connection.
        AssertEx.Contains(registrations.Select(registration => registration.ModelId), "ext:box-a/qwen3");
        AssertEx.Contains(registrations.Select(registration => registration.ModelId), "ext:box-b/qwen3");
    }

    [Test]
    public async Task TryResolveAsync_CanonicalizesTheConnectionSlugButNotTheScheme()
    {
        var registry = new ExternalProviderRegistry(new FakeExternalProviderStore(Connection("box-a", models: ["qwen3"])));

        // The slug is ours to mint and is canonicalized, so a caller holding a case variant of it still resolves.
        var resolved = await registry.FindRegistrationAsync("ext:BOX-A/qwen3", CancellationToken.None);
        AssertEx.Equal("ext:box-a/qwen3", AssertEx.NotNull(resolved).ModelId);

        // The SCHEME is matched ordinally, so "EXT:" is not an external id at all — the same rule the model-name
        // validator applies, which is what stops the two from disagreeing about whether an id is even routable.
        AssertEx.Null(await registry.FindRegistrationAsync("EXT:box-a/qwen3", CancellationToken.None));
    }

    [Test]
    public async Task TryResolveAsync_AnUnknownCapability_ReadsAsUnsupported()
    {
        var registry = new ExternalProviderRegistry(new FakeExternalProviderStore(Connection("box-a", models: ["qwen3"], supportsTools: null)));

        // Unknown fails closed exactly like No: past the store, a capability is declared or it is absent.
        var resolved = AssertEx.NotNull(await registry.FindRegistrationAsync("ext:box-a/qwen3", CancellationToken.None));
        AssertEx.False(resolved.Model.SupportsTools);
    }

    [Test]
    public async Task TryResolveAsync_ProjectsGrantsOnlyForACloudConnection()
    {
        var grants = new ExternalProviderCloudGrants
        {
            LocalData = true,
            WebTools = true
        };
        var registry = new ExternalProviderRegistry(new FakeExternalProviderStore(Connection("cloud-box", models: ["qwen3"], locality: ExternalProviderLocality.Cloud) with
            {
                CloudGrants = grants
            },
            // A hand-edited file: the save never stores grants on a Local row, and the projection must not honor them.
            Connection("local-box", models: ["qwen3"]) with
            {
                CloudGrants = grants
            },
            Connection("legacy-box", models: ["qwen3"], locality: ExternalProviderLocality.Cloud)));

        AssertEx.Equal(grants, AssertEx.NotNull(await registry.FindRegistrationAsync("ext:cloud-box/qwen3", CancellationToken.None)).Connection.CloudGrants);
        AssertEx.Equal(ExternalProviderCloudGrants.None,
            AssertEx.NotNull(await registry.FindRegistrationAsync("ext:local-box/qwen3", CancellationToken.None)).Connection.CloudGrants);
        AssertEx.Equal(ExternalProviderCloudGrants.None,
            AssertEx.NotNull(await registry.FindRegistrationAsync("ext:legacy-box/qwen3", CancellationToken.None)).Connection.CloudGrants);
    }

    [Test]
    public async Task TryResolveAsync_WithAMalformedId_ReturnsNull()
    {
        var registry = new ExternalProviderRegistry(new FakeExternalProviderStore(Connection("box-a", models: ["qwen3"])));

        AssertEx.Null(await registry.FindRegistrationAsync("ext:box-a", CancellationToken.None));
        AssertEx.Null(await registry.FindRegistrationAsync("qwen3:8b", CancellationToken.None));
    }

    [Test]
    public async Task TryResolveAsync_CachesTheProjection()
    {
        var store = new FakeExternalProviderStore(Connection("box-a", models: ["qwen3"]));
        var registry = new ExternalProviderRegistry(store);

        _ = await registry.FindRegistrationAsync("ext:box-a/qwen3", CancellationToken.None);
        _ = await registry.FindRegistrationAsync("ext:box-a/qwen3", CancellationToken.None);
        _ = await registry.ListRegistrationsAsync(CancellationToken.None);

        // Every miss would otherwise be a file read plus a data-protection unprotect, on the chat path.
        AssertEx.Equal(1, store.LoadCount);
    }

    [Test]
    public async Task Invalidate_MakesTheNextReadSeeASave()
    {
        var store = new FakeExternalProviderStore(Connection("box-a", models: ["qwen3"]));
        var registry = new ExternalProviderRegistry(store);
        _ = await registry.ListRegistrationsAsync(CancellationToken.None);

        store.Replace(Connection("box-a", models: ["qwen3", "llama4"]));
        registry.Invalidate();

        // The contract requires a save to take effect without a restart: a stale generation here would keep sending to
        // a base URL the operator has already changed.
        AssertEx.Equal(2, (await registry.ListRegistrationsAsync(CancellationToken.None)).Count);
    }

    [Test]
    public async Task TryResolveTransportBindingAsync_ReturnsTheStoredKeyAndNullWhenKeyless()
    {
        var registry = new ExternalProviderRegistry(new FakeExternalProviderStore(Connection("keyed", models: ["qwen3"], apiKey: "sk-secret"),
            Connection("keyless", models: ["qwen3"])));

        AssertEx.Equal("sk-secret", AssertEx.NotNull(await registry.FindTransportBindingAsync("ext:keyed/qwen3", CancellationToken.None)).ApiKey);
        // Distinct from an empty key: null means send NO Authorization header at all.
        AssertEx.Null(AssertEx.NotNull(await registry.FindTransportBindingAsync("ext:keyless/qwen3", CancellationToken.None)).ApiKey);
        AssertEx.Null(await registry.FindTransportBindingAsync("ext:never-existed/qwen3", CancellationToken.None));
    }

    [Test]
    public async Task TryResolveTransportBindingAsync_CanonicalizesTheConnectionId()
    {
        var registry = new ExternalProviderRegistry(new FakeExternalProviderStore(Connection("keyed", models: ["qwen3"], apiKey: "sk-secret")));

        AssertEx.Equal("sk-secret", AssertEx.NotNull(await registry.FindTransportBindingAsync("ext:KEYED/qwen3", CancellationToken.None)).ApiKey);
    }

    [Test]
    public async Task TryResolveTransportBindingAsync_BindsTheKeyToItsOwnEndpoint()
    {
        var registry = new ExternalProviderRegistry(new FakeExternalProviderStore(Connection("box-a", models: ["qwen3"], apiKey: "sk-a", baseUrl: "http://127.0.0.1:18099/v1/"),
            Connection("box-b", models: ["qwen3"], apiKey: "sk-b", baseUrl: "http://127.0.0.1:18100/v1/")));

        // The endpoint and the credential come out of ONE snapshot. Read separately they can come from two
        // generations, which is how a concurrent edit presents one connection's key at another's address.
        var a = AssertEx.NotNull(await registry.FindTransportBindingAsync("ext:box-a/qwen3", CancellationToken.None));
        var b = AssertEx.NotNull(await registry.FindTransportBindingAsync("ext:box-b/qwen3", CancellationToken.None));

        AssertEx.Equal("sk-a", a.ApiKey);
        AssertEx.Equal("http://127.0.0.1:18099/v1/", a.Binding.BaseAddress);
        AssertEx.Equal("sk-b", b.ApiKey);
        AssertEx.Equal("http://127.0.0.1:18100/v1/", b.Binding.BaseAddress);
    }

    [Test]
    public async Task TryResolveBindingAsync_StampsANewGenerationAfterAnInvalidation()
    {
        var store = new FakeExternalProviderStore(Connection("box-a", models: ["qwen3"]));
        var registry = new ExternalProviderRegistry(store);

        var before = AssertEx.NotNull(await registry.FindBindingAsync("ext:box-a/qwen3", CancellationToken.None));
        registry.Invalidate();
        var after = AssertEx.NotNull(await registry.FindBindingAsync("ext:box-a/qwen3", CancellationToken.None));

        // A moved generation is what a pinned invocation checks against; without it a mid-turn edit is invisible.
        AssertEx.True(after.Generation > before.Generation);
    }

    [Test]
    public void TryClassifyCached_BeforeAnythingIsCached_ReportsUnresolved()
    {
        var registry = new ExternalProviderRegistry(new FakeExternalProviderStore(Connection("box-a", models: ["qwen3"])));

        // NOT "not registered": the send-path gates must fail closed during the pre-boot window rather than treat a
        // cold cache as a benign miss.
        AssertEx.False(registry.TryClassifyCached("ext:box-a/qwen3", out _));
    }

    [Test]
    public async Task TryClassifyCached_AfterPriming_AnswersFromTheSnapshot()
    {
        var registry = new ExternalProviderRegistry(new FakeExternalProviderStore(Connection("box-a", models: ["qwen3"])));
        await registry.PrimeAsync();

        AssertEx.True(registry.TryClassifyCached("ext:box-a/qwen3", out var hit));
        AssertEx.Equal("ext:box-a/qwen3", AssertEx.NotNull(hit).ModelId);

        // A primed snapshot CAN answer "definitely not registered" — the null registration with a true return.
        AssertEx.True(registry.TryClassifyCached("ext:box-a/gone", out var miss));
        AssertEx.Null(miss);
    }

    [Test]
    public async Task Build_WithAnUnparseableStoredBaseUrl_DropsOnlyThatConnection()
    {
        var registry = new ExternalProviderRegistry(new FakeExternalProviderStore(Connection("broken", models: ["qwen3"]) with
            {
                BaseUrl = "not a url"
            },
            Connection("healthy", models: ["qwen3"])));

        var registrations = await registry.ListRegistrationsAsync(CancellationToken.None);

        // One hand-edited connection must not take the operator's other connections offline with it; its own models
        // then resolve to null, which every consumer already treats as fail-closed.
        AssertEx.Equal("ext:healthy/qwen3", registrations.Single().ModelId);
    }

    [Test]
    public async Task ListRegistrationsAsync_ProjectsTheManagedModelsOnTheEngineManagedConnection_WithNoKey()
    {
        var registry = new ExternalProviderRegistry(new FakeExternalProviderStore(Connection("box-a", models: ["qwen3"], apiKey: "sk-box")),
            new FakeManagedExternalRegistrations(ManagedExternalTestData.Model()));

        var registrations = await registry.ListRegistrationsAsync(CancellationToken.None);

        AssertEx.Equal(2, registrations.Count);
        var managed = registrations.Single(registration => registration.Connection.EngineManaged);
        AssertEx.Equal(ManagedExternalTestData.ModelId, managed.ModelId);
        AssertEx.Equal(ExternalProviderLocality.Local, managed.Connection.Locality);
        AssertEx.Equal(ExternalProviderCloudGrants.None, managed.Connection.CloudGrants);
        // RFC 6761: a send that ever skipped the managed socket would resolve nothing.
        AssertEx.Equal("xe-vllm.invalid", managed.Connection.BaseUrl.Host);
        AssertEx.Null(AssertEx.NotNull(await registry.FindTransportBindingAsync(ManagedExternalTestData.ModelId, CancellationToken.None)).ApiKey);
    }

    [Test]
    public async Task ListRegistrationsAsync_WhenAStoredConnectionHoldsTheReservedId_KeepsItAndItsKeyAndProjectsNoManagedModel()
    {
        var registry = new ExternalProviderRegistry(new FakeExternalProviderStore(Connection(ManagedExternalTestData.ConnectionId, models: ["operator-model"], apiKey: "sk-operator")),
            new FakeManagedExternalRegistrations(ManagedExternalTestData.Model()));

        var registrations = await registry.ListRegistrationsAsync(CancellationToken.None);

        var stored = registrations.Single();
        AssertEx.Equal("ext:xe-vllm/operator-model", stored.ModelId);
        AssertEx.False(stored.Connection.EngineManaged);
        AssertEx.Equal("sk-operator", AssertEx.NotNull(await registry.FindTransportBindingAsync(stored.ModelId, CancellationToken.None)).ApiKey);
        AssertEx.Null(await registry.FindRegistrationAsync(ManagedExternalTestData.ModelId, CancellationToken.None));
    }

    /// <summary>
    ///     A transiently unreadable store cannot say whose the reserved id is: the operator's colliding model gets no managed binding
    ///     and that answer is not cached, so the first read after the store recovers binds the operator's connection.
    /// </summary>
    [Test]
    public async Task FindTransportBindingAsync_WhileTheStoreIsUnreadable_BindsNoManagedModel_AndTheRecoveredReadBindsTheOperators()
    {
        var store = new FakeExternalProviderStore(Connection(ManagedExternalTestData.ConnectionId, models: [ManagedExternalTestData.WireId], apiKey: "sk-operator"))
        {
            Unreadable = true
        };
        var registry = new ExternalProviderRegistry(store, new FakeManagedExternalRegistrations(ManagedExternalTestData.Model()));

        var whileUnreadable = await registry.FindTransportBindingAsync(ManagedExternalTestData.ModelId, CancellationToken.None);
        store.Unreadable = false;
        var recovered = AssertEx.NotNull(await registry.FindTransportBindingAsync(ManagedExternalTestData.ModelId, CancellationToken.None));

        AssertEx.Null(whileUnreadable, "An unreadable store bound the operator's model id to the managed server.");
        AssertEx.False(recovered.Binding.Registration.Connection.EngineManaged);
        AssertEx.Equal("sk-operator", recovered.ApiKey);
    }

    [Test]
    public async Task ListRegistrationsAsync_WithAFullStore_StillProjectsTheManagedModels()
    {
        var connections = Enumerable.Range(0, ExternalProviderStoreSchema.MaxConnections)
                                    .Select(index => Connection($"box-{index}", models: ["qwen3"]))
                                    .ToArray();
        var registry = new ExternalProviderRegistry(new FakeExternalProviderStore(connections),
            new FakeManagedExternalRegistrations(ManagedExternalTestData.Model()));

        var registrations = await registry.ListRegistrationsAsync(CancellationToken.None);

        // The managed connection is projected, never stored, so it takes none of the operator's slots.
        AssertEx.Equal(ExternalProviderStoreSchema.MaxConnections + 1, registrations.Count);
        AssertEx.Contains(registrations.Select(registration => registration.ModelId), ManagedExternalTestData.ModelId);
    }

    [Test]
    public async Task Invalidate_ReprojectsTheManagedModels_AndAPinnedTurnStillMatches()
    {
        var managed = new FakeManagedExternalRegistrations(ManagedExternalTestData.Model());
        var registry = new ExternalProviderRegistry(new FakeExternalProviderStore(), managed);
        var before = AssertEx.NotNull(await registry.FindBindingAsync(ManagedExternalTestData.ModelId, CancellationToken.None));
        var pin = new ExternalProviderBindingPin(before.Registration.ModelId, before.Generation, before.Locality, before.BaseAddress);

        managed.Current = [ManagedExternalTestData.Model(), ManagedExternalTestData.Model("other-nvfp4")];
        AssertEx.Null(await registry.FindRegistrationAsync("ext:xe-vllm/other-nvfp4", CancellationToken.None));
        registry.Invalidate();

        AssertEx.NotNull(await registry.FindRegistrationAsync("ext:xe-vllm/other-nvfp4", CancellationToken.None));
        var after = AssertEx.NotNull(await registry.FindBindingAsync(ManagedExternalTestData.ModelId, CancellationToken.None));
        // A managed refresh bumps the generation, but the managed connection's locality and address never move, so a turn pinned
        // before it keeps sending.
        AssertEx.NotEqual(before.Generation, after.Generation);
        AssertEx.True(pin.Matches(after));
    }

    internal static StoredExternalProviderConnection Connection(string id,
        IReadOnlyList<string>? models = null,
        string? apiKey = null,
        ExternalProviderLocality locality = ExternalProviderLocality.Local,
        bool? supportsTools = false,
        int? contextLength = null,
        string baseUrl = "http://127.0.0.1:18099/v1/")
    {
        return new StoredExternalProviderConnection
        {
            Id = id,
            DisplayName = id,
            BaseUrl = baseUrl,
            ApiKey = apiKey,
            Locality = locality,
            Models = (models ?? []).Select(wireId => new StoredExternalProviderModel
            {
                WireId = wireId,
                SupportsTools = supportsTools,
                ContextLength = contextLength
            }).ToArray()
        };
    }
}

/// <summary>An in-memory <see cref="IExternalProviderStore" /> that counts loads, so caching can be asserted.</summary>
internal sealed class FakeExternalProviderStore : IExternalProviderStore
{
    private StoredExternalProviderConfig _config;

    public FakeExternalProviderStore(params StoredExternalProviderConnection[] connections)
    {
        _config = new()
        {
            Revision = "r0",
            Connections = connections
        };
    }

    public int LoadCount { get; private set; }

    public Exception? LoadFailure { get; set; }

    /// <summary>While set, a typed read finds the file unreadable and the plain load collapses to empty, as the real store does.</summary>
    public bool Unreadable { get; set; }

    public void Replace(params StoredExternalProviderConnection[] replacement)
    {
        _config = new StoredExternalProviderConfig
        {
            Revision = Guid.NewGuid().ToString("N"),
            Connections = replacement
        };
    }

    public Task<StoredExternalProviderConfig> LoadAsync(CancellationToken cancellationToken = default)
    {
        LoadCount++;
        if (LoadFailure is not null)
        {
            return Task.FromException<StoredExternalProviderConfig>(LoadFailure);
        }

        return Task.FromResult(Unreadable ? new StoredExternalProviderConfig() : _config);
    }

    public async Task<ExternalProviderLoadResult> ReadForWriteAsync(CancellationToken cancellationToken = default)
    {
        var config = await LoadAsync(cancellationToken);
        return Unreadable ? new ExternalProviderLoadResult.Unreadable("locked") : new ExternalProviderLoadResult.Loaded(config);
    }

    public Task<ExternalProviderWriteResult> SaveConnectionAsync(ExternalProviderConnectionSaveRequest request,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The fake store is a read fixture.");

    public Task<ExternalProviderWriteResult> DeleteConnectionAsync(string connectionId,
        string? expectedRevision,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The fake store is a read fixture.");
}
