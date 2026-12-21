namespace XE_Local_AI_Engine.Tests.Endpoints.ModelFit.V1;

using System.Net;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Providers.LlamaServer.Options;
using XE_Local_AI_Engine.Tests.Providers.LlamaServer;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     Endpoint tests for the dynamic-runtime updater transport: the read-only runtime-status endpoint NEVER triggers a
///     binary download (it must not touch <see cref="ILlamaCppBinaryManager" />), and the update endpoint rejects a
///     malformed tag with a 400 before resolving any asset.
/// </summary>
[Category(TestCategories.Integration)]
public sealed class LlamaCppRuntimeEndpointTests
{
    private const string ApiPrefix = "/api/local/v1";

    [Test]
    public async Task RuntimeStatus_WhenAuthorized_ReturnsSnapshotWithoutTriggeringDownload()
    {
        var binaryManager = Substitute.For<ILlamaCppBinaryManager>();
        var updateState = new LlamaCppUpdateState();
        updateState.Store(new LlamaCppUpdateSnapshot
        {
            InstalledTag = "b9692",
            RecommendedTag = "b9700",
            UpstreamLatestTag = "b9777",
            UpdateAvailable = true,
            IsOffline = false,
            CheckedAtUtc = DateTimeOffset.UtcNow
        });

        await using var factory = CreateFactory(binaryManager, updateState);
        using var client = factory.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Get, $"{ApiPrefix}/model-fit/llamacpp/runtime");
        factory.AddNodeBearerToken(request);
        using var response = await client.SendAsync(request);

        AssertEx.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        // The snapshot drives updateAvailable + upstreamLatestTag; recommendedTag is sourced from the editable
        // node-settings accessor (the authoritative "recommended" value), not the snapshot.
        AssertEx.True(doc.RootElement.GetProperty("updateAvailable").GetBoolean(), "Seeded snapshot advertised an update.");
        AssertEx.Equal("b9777", doc.RootElement.GetProperty("upstreamLatestTag").GetString());

        // The read-only status endpoint must NEVER ensure/install a binary.
        await binaryManager.DidNotReceiveWithAnyArgs().EnsureBinaryAsync(Arg.Any<GpuVariant>(), Arg.Any<CancellationToken>());
        await binaryManager.DidNotReceiveWithAnyArgs()
                           .InstallTagAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<long>(), Arg.Any<GpuVariant>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task RuntimeStatus_RefreshWithinThrottleWindow_ServesCached_DoesNotCallCatalog()
    {
        // A snapshot stamped "now" is younger than the 60s minimum refresh interval, so ?refresh=true must serve the
        // cached snapshot and NOT re-hit the live catalog (protecting the 60/hr GitHub budget).
        var catalog = Substitute.For<ILlamaCppReleaseCatalog>();
        var updateState = new LlamaCppUpdateState();

        await using var factory = CreateFactory(Substitute.For<ILlamaCppBinaryManager>(), updateState, catalog);
        using var client = factory.CreateClient();

        // Stamped AFTER the host is up, and that ordering is the whole test. The endpoint reads the wall clock
        // directly (GetLlamaCppRuntimeEndpoint.IsStale uses DateTimeOffset.UtcNow, not an injected TimeProvider), so
        // "younger than the 60s refresh interval" is measured against real elapsed time — including however long
        // booting this host took. Stamping before CreateFactory made the window a race against startup: on Windows,
        // where the first request waits on 43 pending migrations against a Defender-scanned SQLite file, boot alone
        // exceeded sixty seconds. The snapshot was then genuinely stale, the throttle correctly permitted a refresh,
        // and the unconfigured catalog substitute returned a null Task — surfacing as a 500 that looked like an
        // endpoint defect rather than a fixture that had aged out its own precondition.
        updateState.Store(new LlamaCppUpdateSnapshot
        {
            InstalledTag = "b9692",
            RecommendedTag = "b9700",
            UpstreamLatestTag = "b9777",
            UpdateAvailable = true,
            IsOffline = false,
            CheckedAtUtc = DateTimeOffset.UtcNow
        });

        using var request = new HttpRequestMessage(HttpMethod.Get, $"{ApiPrefix}/model-fit/llamacpp/runtime?refresh=true");
        factory.AddNodeBearerToken(request);
        using var response = await client.SendAsync(request);

        AssertEx.Equal(HttpStatusCode.OK, response.StatusCode);
        await catalog.DidNotReceiveWithAnyArgs().ResolveRecommendedAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await catalog.DidNotReceiveWithAnyArgs().ResolveUpstreamLatestAsync(Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task RuntimeStatus_RefreshWhenSnapshotStale_CallsCatalog()
    {
        // A snapshot older than the 60s interval is stale → ?refresh=true is honored and the catalog is queried.
        var catalog = Substitute.For<ILlamaCppReleaseCatalog>();
        catalog.ResolveRecommendedAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
               .Returns(LlamaCppReleaseResult.ForTag("b9700"));
        catalog.ResolveUpstreamLatestAsync(Arg.Any<CancellationToken>())
               .Returns(LlamaCppReleaseResult.ForTag("b9777"));

        var updateState = new LlamaCppUpdateState();
        updateState.Store(new LlamaCppUpdateSnapshot
        {
            InstalledTag = "b9692",
            RecommendedTag = "b9700",
            UpstreamLatestTag = "b9777",
            UpdateAvailable = true,
            IsOffline = false,
            CheckedAtUtc = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(5)
        });

        await using var factory = CreateFactory(Substitute.For<ILlamaCppBinaryManager>(), updateState, catalog);
        using var client = factory.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Get, $"{ApiPrefix}/model-fit/llamacpp/runtime?refresh=true");
        factory.AddNodeBearerToken(request);
        using var response = await client.SendAsync(request);

        AssertEx.Equal(HttpStatusCode.OK, response.StatusCode);
        await catalog.ReceivedWithAnyArgs().ResolveRecommendedAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    // A phantom update banner: the startup check runs BEFORE first-run provisioning writes installed-runtime.json,
    // caching updateAvailable=true against installedTag=null, and the SPA's mount query passes no ?refresh.
    [Test]
    public async Task RuntimeStatus_WhenCachedSnapshotPredatesTheInstalledTag_RecomputesWithoutRefresh()
    {
        var catalog = Substitute.For<ILlamaCppReleaseCatalog>();
        var updateState = new LlamaCppUpdateState();
        updateState.Store(new LlamaCppUpdateSnapshot
        {
            InstalledTag = null,
            RecommendedTag = "b10201",
            UpstreamLatestTag = "b10201",
            UpdateAvailable = true,
            IsOffline = false,
            CheckedAtUtc = DateTimeOffset.UtcNow
        });

        await using var factory = CreateFactory(Substitute.For<ILlamaCppBinaryManager>(),
            updateState,
            catalog,
            installedRuntime: InstalledAt("b10201"),
            nodeSettings: OfflineSettings("b10201"));
        using var client = factory.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Get, $"{ApiPrefix}/model-fit/llamacpp/runtime");
        factory.AddNodeBearerToken(request);
        using var response = await client.SendAsync(request);

        AssertEx.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        AssertEx.False(doc.RootElement.GetProperty("updateAvailable").GetBoolean(),
            "The installed tag already equals the recommended one, so no update may be advertised.");
        AssertEx.Equal("b10201", doc.RootElement.GetProperty("installed").GetProperty("tag").GetString());
        AssertEx.Equal("b10201", updateState.Current.InstalledTag);

        // The reconcile is local arithmetic over tags already in hand — it must not spend the GitHub budget.
        await catalog.DidNotReceiveWithAnyArgs().ResolveRecommendedAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await catalog.DidNotReceiveWithAnyArgs().ResolveUpstreamLatestAsync(Arg.Any<CancellationToken>());
    }

    // The other half of the guard: when the snapshot was computed against the tag that is installed, it is served
    // verbatim. Seeded deliberately wrong (equal tags, updateAvailable=true) so a silent recompute would flip it.
    [Test]
    public async Task RuntimeStatus_WhenCachedSnapshotMatchesTheInstalledTag_ServesCachedWithoutCallingCatalog()
    {
        var catalog = Substitute.For<ILlamaCppReleaseCatalog>();
        var updateState = new LlamaCppUpdateState();
        updateState.Store(new LlamaCppUpdateSnapshot
        {
            InstalledTag = "b10201",
            RecommendedTag = "b10201",
            UpstreamLatestTag = "b10201",
            UpdateAvailable = true,
            IsOffline = false,
            CheckedAtUtc = DateTimeOffset.UtcNow
        });

        await using var factory = CreateFactory(Substitute.For<ILlamaCppBinaryManager>(),
            updateState,
            catalog,
            installedRuntime: InstalledAt("b10201"),
            nodeSettings: OfflineSettings("b10201"));
        using var client = factory.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Get, $"{ApiPrefix}/model-fit/llamacpp/runtime");
        factory.AddNodeBearerToken(request);
        using var response = await client.SendAsync(request);

        AssertEx.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        AssertEx.True(doc.RootElement.GetProperty("updateAvailable").GetBoolean(), "The cached snapshot must be served unchanged.");
        await catalog.DidNotReceiveWithAnyArgs().ResolveRecommendedAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await catalog.DidNotReceiveWithAnyArgs().ResolveUpstreamLatestAsync(Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task UpdateRuntime_WhenTagMalformed_ReturnsBadRequestWithoutInstalling()
    {
        var binaryManager = Substitute.For<ILlamaCppBinaryManager>();
        await using var factory = CreateFactory(binaryManager, new LlamaCppUpdateState());
        using var client = factory.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{ApiPrefix}/model-fit/llamacpp/update")
        {
            Content = JsonContent.Create(new
            {
                tag = "../etc/passwd"
            })
        };
        factory.AddNodeBearerToken(request);
        using var response = await client.SendAsync(request);

        AssertEx.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await binaryManager.DidNotReceiveWithAnyArgs()
                           .InstallTagAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<long>(), Arg.Any<GpuVariant>(), Arg.Any<CancellationToken>());
    }

    [Test]
    [Arguments("")]
    [Arguments("   ")]
    [Arguments("not-a-variant")]
    public async Task UpdateRuntime_WhenVariantIsPresentButInvalid_ReturnsBadRequest(string variant)
    {
        var binaryManager = Substitute.For<ILlamaCppBinaryManager>();
        await using var factory = CreateFactory(binaryManager, new LlamaCppUpdateState());
        using var client = factory.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{ApiPrefix}/model-fit/llamacpp/update")
        {
            Content = JsonContent.Create(new
            {
                tag = "b9700",
                variant
            })
        };
        factory.AddNodeBearerToken(request);
        using var response = await client.SendAsync(request);

        AssertEx.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await binaryManager.DidNotReceiveWithAnyArgs()
                           .InstallTagAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<long>(), Arg.Any<GpuVariant>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task RuntimeStatus_WhenModelsRunning_ReportsRunningProcessCount()
    {
        // The runtime-status surface must reflect the supervisor's running-process count so the UI can gate the update.
        var updateState = new LlamaCppUpdateState();
        updateState.Store(new LlamaCppUpdateSnapshot
        {
            InstalledTag = "b9692",
            RecommendedTag = "b9700",
            UpstreamLatestTag = "b9777",
            UpdateAvailable = true,
            IsOffline = false,
            CheckedAtUtc = DateTimeOffset.UtcNow
        });
        var supervisor = new FakeProcessSupervisor(FakeProcessSupervisor.RunningChat("a"), FakeProcessSupervisor.RunningChat("b"));

        await using var factory = CreateFactory(Substitute.For<ILlamaCppBinaryManager>(), updateState, supervisor: supervisor);
        using var client = factory.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Get, $"{ApiPrefix}/model-fit/llamacpp/runtime");
        factory.AddNodeBearerToken(request);
        using var response = await client.SendAsync(request);

        AssertEx.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        AssertEx.Equal(expected: 2, doc.RootElement.GetProperty("runningProcessCount").GetInt32());
    }

    [Test]
    public async Task UpdateRuntime_WhenModelsRunning_ReturnsConflictWithoutInstalling()
    {
        // The hard pre-update safety gate: a running llama-server process blocks the install with a 409 — the binary
        // is never replaced while a process holds it, and the operator must eject deliberately first (no auto-evict).
        var binaryManager = Substitute.For<ILlamaCppBinaryManager>();
        var supervisor = new FakeProcessSupervisor(FakeProcessSupervisor.RunningChat());
        // The endpoint resolves the catalog asset BEFORE the running-process gate, so the 409 is only reachable once an
        // asset resolves. Stub it: the production catalog queries the live GitHub Releases API, which made this
        // assertion depend on network reachability and the unauthenticated rate limit (it degraded to the sanitized 400
        // whenever the lookup failed). The stub keeps the gate — not the transport — the thing under test.
        var releaseCatalog = Substitute.For<ILlamaCppReleaseCatalog>();
        releaseCatalog.ResolveAssetAsync(Arg.Any<string>(), Arg.Any<OSPlatform>(), Arg.Any<Architecture>(), Arg.Any<GpuVariant>(), Arg.Any<CancellationToken>())
                      .Returns(LlamaCppReleaseResult.ForAsset("b9700",
                          new LlamaCppReleaseAsset
                          {
                              Name = "llama-b9700-bin-win-cuda-x64.zip",
                              DownloadUrl = new Uri("https://example.invalid/llama-b9700-bin-win-cuda-x64.zip"),
                              Digest = new string('a', count: 64),
                              Size = 1024
                          }));
        await using var factory = CreateFactory(binaryManager, new LlamaCppUpdateState(), releaseCatalog, supervisor);
        using var client = factory.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{ApiPrefix}/model-fit/llamacpp/update")
        {
            Content = JsonContent.Create(new
            {
                tag = "b9700"
            })
        };
        factory.AddNodeBearerToken(request);
        using var response = await client.SendAsync(request);

        AssertEx.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        AssertEx.Equal(expected: 1, doc.RootElement.GetProperty("runningProcessCount").GetInt32());

        await binaryManager.DidNotReceiveWithAnyArgs()
                           .InstallTagAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<long>(), Arg.Any<GpuVariant>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task UpdateRuntime_WhenOverrideActive_ShortCircuits()
    {
        // With a bring-your-own override active the operator manages the binary out-of-band, so the
        // catalog-driven update is disabled: the endpoint returns an explicit "updates disabled" 409 and never installs.
        var binaryManager = Substitute.For<ILlamaCppBinaryManager>();
        var overrideOptions = new LlamaServerRuntimeOverrideOptions
        {
            ServerPath = "/opt/llama/llama-server",
            Variant = GpuVariant.Cuda
        };

        await using var factory = CreateFactory(binaryManager, new LlamaCppUpdateState(), overrideOptions: overrideOptions);
        using var client = factory.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{ApiPrefix}/model-fit/llamacpp/update")
        {
            Content = JsonContent.Create(new
            {
                tag = "b9700"
            })
        };
        factory.AddNodeBearerToken(request);
        using var response = await client.SendAsync(request);

        AssertEx.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        AssertEx.Contains(doc.RootElement.GetProperty("message").GetString(), "override", StringComparison.OrdinalIgnoreCase);

        await binaryManager.DidNotReceiveWithAnyArgs()
                           .InstallTagAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<long>(), Arg.Any<GpuVariant>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task RuntimeStatus_WithAnOperatorPinnedRecord_ReportsThePinAsTheSelectedVariant()
    {
        var pinned = InstalledAt("b9692") with
        {
            Variant = GpuVariant.Vulkan,
            OperatorSelected = true
        };
        await using var factory = CreateFactory(Substitute.For<ILlamaCppBinaryManager>(), new LlamaCppUpdateState(), installedRuntime: pinned);
        using var client = factory.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Get, $"{ApiPrefix}/model-fit/llamacpp/runtime");
        factory.AddNodeBearerToken(request);
        using var response = await client.SendAsync(request);

        AssertEx.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        AssertEx.Equal("vulkan", doc.RootElement.GetProperty("selectedVariant").GetString());
        AssertEx.True(doc.RootElement.GetProperty("installed").GetProperty("operatorSelected").GetBoolean());
    }

    [Test]
    public async Task UseAutomaticVariant_ClearsThePin_AndAnswersTheRuntimeStatus()
    {
        // The default test host keeps the real binary manager over a per-test installed-runtime store, so the whole clear runs.
        await using var factory = new TestServerWebAppFactory();
        using var client = factory.CreateClient();
        var store = factory.Services.GetRequiredService<IInstalledRuntimeStore>();
        var signal = factory.Services.GetRequiredService<ICudaManagedBuildSignal>();
        await store.WriteAsync(InstalledAt("b9692") with
        {
            Variant = GpuVariant.Vulkan,
            OperatorSelected = true
        }, CancellationToken.None);
        signal.SetActive(GpuVariant.Vulkan);

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{ApiPrefix}/model-fit/llamacpp/variant/automatic");
        factory.AddNodeBearerToken(request);
        using var response = await client.SendAsync(request);

        AssertEx.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var installed = doc.RootElement.GetProperty("installed");
        AssertEx.False(installed.GetProperty("operatorSelected").GetBoolean());
        AssertEx.Equal("b9692", installed.GetProperty("tag").GetString());
        AssertEx.Null(signal.ActiveVariant);
        var vendorRule = await factory.Services.GetRequiredService<IGpuVariantSelector>().SelectVariantAsync(CancellationToken.None);
        AssertEx.True(string.Equals(vendorRule.ToString(), doc.RootElement.GetProperty("selectedVariant").GetString(), StringComparison.OrdinalIgnoreCase));
    }

    [Test]
    public async Task UseAutomaticVariant_WhenOverrideActive_Returns409WithoutTouchingThePin()
    {
        var binaryManager = Substitute.For<ILlamaCppBinaryManager>();
        var overrideOptions = new LlamaServerRuntimeOverrideOptions
        {
            ServerPath = "/opt/llama/llama-server",
            Variant = GpuVariant.Cuda
        };
        await using var factory = CreateFactory(binaryManager, new LlamaCppUpdateState(), overrideOptions: overrideOptions);
        using var client = factory.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{ApiPrefix}/model-fit/llamacpp/variant/automatic");
        factory.AddNodeBearerToken(request);
        using var response = await client.SendAsync(request);

        AssertEx.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        AssertEx.Contains(doc.RootElement.GetProperty("message").GetString(), "override", StringComparison.OrdinalIgnoreCase);
        await binaryManager.DidNotReceiveWithAnyArgs().ClearVariantPinAsync(Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task RuntimeStatus_WhenNoBearerToken_ReturnsUnauthorized()
    {
        await using var factory = CreateFactory(Substitute.For<ILlamaCppBinaryManager>(), new LlamaCppUpdateState());
        using var client = factory.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Get, $"{ApiPrefix}/model-fit/llamacpp/runtime");
        using var response = await client.SendAsync(request);

        AssertEx.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // Manual actions behave identically in every profile. The gate lives inside the three
    // ExecuteAsync bodies and nowhere else, so a node with Offline selected and all three switches off must still get a
    // fresh catalog-backed snapshot when the operator presses Refresh. Fails the day someone wires the gate into the
    // administration service or the endpoint.
    [Test]
    public async Task RuntimeStatus_RefreshWithTheOfflineProfileSelected_StillCallsCatalog()
    {
        var catalog = Substitute.For<ILlamaCppReleaseCatalog>();
        catalog.ResolveRecommendedAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
               .Returns(LlamaCppReleaseResult.ForTag("b9700"));
        catalog.ResolveUpstreamLatestAsync(Arg.Any<CancellationToken>())
               .Returns(LlamaCppReleaseResult.ForTag("b9777"));

        var updateState = new LlamaCppUpdateState();
        updateState.Store(new LlamaCppUpdateSnapshot
        {
            InstalledTag = "b9692",
            RecommendedTag = "b9700",
            UpstreamLatestTag = "b9777",
            UpdateAvailable = true,
            IsOffline = false,
            CheckedAtUtc = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(5)
        });

        await using var factory = CreateFactory(Substitute.For<ILlamaCppBinaryManager>(),
            updateState,
            catalog,
            nodeSettings: OfflineSettings());
        using var client = factory.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Get, $"{ApiPrefix}/model-fit/llamacpp/runtime?refresh=true");
        factory.AddNodeBearerToken(request);
        using var response = await client.SendAsync(request);

        AssertEx.Equal(HttpStatusCode.OK, response.StatusCode);
        await catalog.ReceivedWithAnyArgs().ResolveRecommendedAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        AssertEx.True(updateState.Current.CheckedAtUtc is not null, "The manual refresh must produce a fresh snapshot.");
    }

    // R8a. checkedAtUtc and updateAvailable are asserted as a PAIR: updateAvailable alone is false today and would prove
    // nothing, and it is the missing checkedAtUtc that makes a node whose automatic check never ran indistinguishable
    // from one that checked and found nothing — which the panel renders as a green "Up to date".
    [Test]
    public async Task RuntimeStatus_WhenTheCheckIsGatedOff_ReportsNoCheckedAtAndNoUpdate()
    {
        await using var factory = CreateFactory(Substitute.For<ILlamaCppBinaryManager>(),
            new LlamaCppUpdateState(),
            nodeSettings: OfflineSettings());
        using var client = factory.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Get, $"{ApiPrefix}/model-fit/llamacpp/runtime");
        factory.AddNodeBearerToken(request);
        using var response = await client.SendAsync(request);

        AssertEx.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        AssertEx.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("checkedAtUtc").ValueKind);
        AssertEx.False(doc.RootElement.GetProperty("updateAvailable").GetBoolean());
    }

    // The other half: without this, the "Not checked yet" state would be permanent on a gated-off node.
    [Test]
    public async Task RuntimeStatus_AfterAManualRefresh_ReportsACheckedAt()
    {
        var catalog = Substitute.For<ILlamaCppReleaseCatalog>();
        catalog.ResolveRecommendedAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
               .Returns(LlamaCppReleaseResult.ForTag("b9700"));
        catalog.ResolveUpstreamLatestAsync(Arg.Any<CancellationToken>())
               .Returns(LlamaCppReleaseResult.ForTag("b9777"));

        await using var factory = CreateFactory(Substitute.For<ILlamaCppBinaryManager>(),
            new LlamaCppUpdateState(),
            catalog,
            nodeSettings: OfflineSettings());
        using var client = factory.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Get, $"{ApiPrefix}/model-fit/llamacpp/runtime?refresh=true");
        factory.AddNodeBearerToken(request);
        using var response = await client.SendAsync(request);

        AssertEx.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        AssertEx.Equal(JsonValueKind.Number, doc.RootElement.GetProperty("checkedAtUtc").ValueKind);
    }

    private static InstalledRuntimeState InstalledAt(string tag) =>
        new(tag, $"llama-{tag}-bin-win-cuda-x64.zip", new string('a', count: 64), GpuVariant.Cuda, DateTimeOffset.UtcNow);

    /// <summary>A node whose operator chose Offline: every automatic check is off, and every manual action still works.</summary>
    private static FakeNodeSettingsStore OfflineSettings(string? recommendedLlamaCppTag = null)
    {
        var settings = new StoredNodeSettings
        {
            ExternalAccessProfile = StoredNodeSettings.ExternalAccessProfileOffline,
            AutoCheckApplicationUpdates = false,
            AutoCheckRuntimeUpdates = false,
            AutoProvisionFirstRunModel = false
        };
        return new FakeNodeSettingsStore(recommendedLlamaCppTag is null
            ? settings
            : settings with
            {
                RecommendedLlamaCppTag = recommendedLlamaCppTag
            });
    }

    private static TestServerWebAppFactory CreateFactory(ILlamaCppBinaryManager binaryManager,
        ILlamaCppUpdateState updateState,
        ILlamaCppReleaseCatalog? releaseCatalog = null,
        ILlamaServerProcessSupervisor? supervisor = null,
        LlamaServerRuntimeOverrideOptions? overrideOptions = null,
        InstalledRuntimeState? installedRuntime = null,
        INodeSettingsStore? nodeSettings = null)
    {
        return new TestServerWebAppFactory
        {
            ConfigureAdditionalTestServices = services =>
            {
                services.RemoveAll<ILlamaCppBinaryManager>();
                services.AddSingleton(binaryManager);
                services.RemoveAll<ILlamaCppUpdateState>();
                services.AddSingleton(updateState);

                // Hermetic installed-runtime state. The production IInstalledRuntimeStore reads a MACHINE-GLOBAL file
                // (LocalApplicationData/XE-Local-AI-Engine/installed-runtime.json) that the test host's per-test
                // NodeData override does NOT isolate — so on a dev box that has done an in-app source build the real
                // record (sourceBuildPath set) leaks in and the mapper suppresses updateAvailable (source builds
                // are off the prebuilt channel). Inject a fake store so the snapshot alone drives the
                // asserted updateAvailable/upstream fields. Default: no installed runtime (not a source build).
                var installedStore = Substitute.For<IInstalledRuntimeStore>();
                installedStore.ReadAsync(Arg.Any<CancellationToken>()).Returns(installedRuntime);
                installedStore.ReadInventoryAsync(Arg.Any<CancellationToken>()).Returns(installedRuntime);
                services.RemoveAll<IInstalledRuntimeStore>();
                services.AddSingleton(installedStore);

                if (releaseCatalog is not null)
                {
                    services.RemoveAll<ILlamaCppReleaseCatalog>();
                    services.AddSingleton(releaseCatalog);
                }

                if (nodeSettings is not null)
                {
                    services.RemoveAll<INodeSettingsStore>();
                    services.AddSingleton(nodeSettings);
                }

                if (overrideOptions is not null)
                {
                    services.RemoveAll<LlamaServerRuntimeOverrideOptions>();
                    services.AddSingleton(overrideOptions);
                }

                // Deterministic running-process surface for the running-count + 409 safety-gate assertions (a real
                // supervisor would have no processes on a fresh test host; a fake lets a test simulate "models running").
                if (supervisor is not null)
                {
                    services.RemoveAll<ILlamaServerProcessSupervisor>();
                    services.AddSingleton(supervisor);
                }
            }
        };
    }
}
