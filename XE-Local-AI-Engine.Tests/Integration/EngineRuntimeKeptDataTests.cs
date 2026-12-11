namespace XE_Local_AI_Engine.Tests.Integration;

using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using XE_Local_AI_Engine.Client.Services.Capacity;
using XE_Local_AI_Engine.Client.Services.CloudProviders;
using XE_Local_AI_Engine.Client.Services.ExternalProviders.Implementation;
using XE_Local_AI_Engine.Client.Services.ModelFit;
using XE_Local_AI_Engine.Client.Services.ModelFit.Implementation;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Client.Services.NodeSettings.Implementation;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     Kept data across two real host starts: a stored stale id survives both unchanged, starts no download, is logged at
///     most once per start, is flagged by Settings and is refused on every send.
/// </summary>
/// <remarks>
///     The test host removes every hosted service, so each start runs the product's own startup service on the real host's
///     services: the first-run provisioner through its start path (desktop mode on, a recording download coordinator in place
///     of the Hugging Face transfer), keep-warm through its iteration, the external-provider reconciler through its start.
/// </remarks>
[Category(TestCategories.Integration)]
public sealed class EngineRuntimeKeptDataTests
{
    private const string InstalledKey = "my-model:Q4_K_M";

    private const string ShippedKey = "unsloth/granite-4.1-3b-GGUF:Q4_K_M";

    private const string ConfiguredDefaultKey = "Agent:LocalChat:DefaultModel";

    [Test]
    [Arguments("a: stale bare default, GGUFs installed", InstalledKey, true, false, EngineRuntimeModelProvider.LlamaCppIdPrefix + InstalledKey)]
    [Arguments("b: stale bare default, no GGUF, first run configured", "granite-local:Q4_K_M", false, false, null)]
    [Arguments("b2: as b with a retained bare configured default", ShippedKey, false, true, null)]
    [Arguments("b3: RT: case variant of the shipped default, no GGUF", "RT:llamacpp/" + ShippedKey, false, false, null)]
    public async Task KeptData_AStaleDefault_SurvivesTwoStartsUnchanged_AndIsRefusedOnEverySend(string fixture,
        string storedDefault,
        bool installed,
        bool retainBareConfiguredDefault,
        string? suggestion)
    {
        var root = EngineRuntimeTestHost.CreateDataRoot();
        try
        {
            await SeedAsync(root, settings => settings with
            {
                DefaultModelName = storedDefault
            });
            var configuration = new Dictionary<string, string?>(StringComparer.Ordinal);
            if (retainBareConfiguredDefault)
            {
                configuration[ConfiguredDefaultKey] = storedDefault;
            }

            IReadOnlyList<string> keys = installed ? [InstalledKey] : [];
            await StartWithStaleDefaultAsync(root, keys, configuration, $"{fixture}, start 1", storedDefault, suggestion);
            await StartWithStaleDefaultAsync(root, keys, configuration, $"{fixture}, start 2", storedDefault, suggestion);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Test]
    public async Task KeptData_ADeletedExternalConnectionsDefault_IsStillClearedAtStartup_WhileAStaleBareFieldIsKept()
    {
        const string deletedDefault = "ext:deleted-connection/some-model";
        var root = EngineRuntimeTestHost.CreateDataRoot();
        try
        {
            await SeedAsync(root, static settings => settings with
            {
                DefaultModelName = deletedDefault,
                PlaybookAnalysisModelName = InstalledKey
            });
            for (var start = 1; start <= 2; start++)
            {
                await using var host = await EngineRuntimeTestHost.StartAsync([InstalledKey], dataRoot: root);

                await ActivatorUtilities.CreateInstance<ExternalProviderStartupReconciler>(host.Factory.Services).StartAsync(CancellationToken.None);

                var stored = await host.Factory.Services.GetRequiredService<INodeSettingsStore>().LoadAsync(CancellationToken.None);
                AssertEx.Null(stored?.DefaultModelName, "A default naming a connection that no longer exists is a dead selection and is cleared.");
                AssertEx.Equal(InstalledKey, stored?.PlaybookAnalysisModelName, "A stale bare id is never erased at startup.");
            }
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Test]
    public async Task KeptData_AStaleKeepWarmModel_LogsOnceAndSkipsOnEachStart_AndNeverReachesTheChild()
    {
        var root = EngineRuntimeTestHost.CreateDataRoot();
        try
        {
            await SeedAsync(root, static settings => settings with
            {
                KeepModelWarmEnabled = true,
                KeepModelWarmModelName = InstalledKey,
                LlamaMaxLoadedProcesses = 2
            });
            await StartWithStaleKeepWarmAsync(root);
            await StartWithStaleKeepWarmAsync(root);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    // One start on the kept data: first run runs, and the stale default stays, starts nothing and is mentioned at most once.
    private static async Task StartWithStaleDefaultAsync(string root,
        IReadOnlyList<string> keys,
        IReadOnlyDictionary<string, string?> configuration,
        string label,
        string storedDefault,
        string? suggestion)
    {
        await using var host = await EngineRuntimeTestHost.StartAsync(keys, configuration: configuration, dataRoot: root);
        var downloads = Substitute.For<IGgufDownloadCoordinator>();

        await RunFirstRunAsync(host, downloads);

        var lines = host.LogLines();
        _ = downloads.DidNotReceiveWithAnyArgs().StartAsync(default!, default);
        AssertEx.False(lines.Any(static line => line.Contains("detecting the GPU runtime variant", StringComparison.Ordinal)),
            $"{label}: first run must not provision because of a stale default.");
        AssertEx.Empty(host.LogLines(LogLevel.Error));
        var mentions = lines.Where(line => line.Contains(storedDefault, StringComparison.Ordinal)).ToArray();
        AssertEx.True(mentions.Length <= 1, $"{label}: at most one line per stale value: {string.Join(" | ", mentions)}");
        if (keys.Count == 0)
        {
            AssertEx.True(mentions.Length == 1 && mentions[0].StartsWith("First-run provisioning skipped: a non-default model", StringComparison.Ordinal),
                $"{label}: first run must log the kept default once: {string.Join(" | ", lines.Where(static line => line.Contains("First-run", StringComparison.Ordinal)))}");
        }

        AssertEx.Equal(storedDefault, (await host.Factory.Services.GetRequiredService<INodeSettingsStore>().LoadAsync(CancellationToken.None))?.DefaultModelName,
            $"{label}: the stored value is never rewritten.");
        await AssertRefusedAndFlaggedAsync(host, storedDefault, suggestion);
    }

    // One start on the kept data: keep-warm iterates twice, logs the refusal once, reaches no child and keeps the value.
    private static async Task StartWithStaleKeepWarmAsync(string root)
    {
        var refusal = StaleModelReference.Describe("this request", InstalledKey, EngineRuntimeModelProvider.LlamaCppIdPrefix + InstalledKey);
        await using var host = await EngineRuntimeTestHost.StartAsync([InstalledKey], dataRoot: root);
        using var keepWarm = ActivatorUtilities.CreateInstance<KeepModelWarmBackgroundService>(host.Factory.Services, host.CreateRecordingLogger<KeepModelWarmBackgroundService>());

        await keepWarm.RunIterationAsync(CancellationToken.None);
        await keepWarm.RunIterationAsync(CancellationToken.None);

        // The startup review owns the one line per stale value; keep-warm's refusal is an expected skip, at Debug and without a stack trace.
        var keepWarmLines = string.Join(" | ", host.LogLines().Where(static line => line.Contains("eep model warm", StringComparison.Ordinal)));
        AssertEx.Empty(host.LogLines(LogLevel.Information).Where(line => line.Contains(refusal, StringComparison.Ordinal)));
        AssertEx.Equal(1, host.LogLines().Count(line => line.Contains(refusal, StringComparison.Ordinal)), keepWarmLines);
        AssertEx.Empty(host.Gateway.RecordedRequests);
        AssertEx.Equal(InstalledKey, (await host.Factory.Services.GetRequiredService<INodeSettingsStore>().LoadAsync(CancellationToken.None))?.KeepModelWarmModelName);
        using var client = host.Factory.CreateClient();
        using var settings = await host.GetJsonAsync(client, "/api/local/v1/node-settings");
        var flag = settings.RootElement.GetProperty("staleModelSettings").EnumerateArray()
                           .Single(static item => item.GetProperty("field").GetString() == "keepModelWarmModelName");
        AssertEx.Equal(EngineRuntimeModelProvider.LlamaCppIdPrefix + InstalledKey, flag.GetProperty("suggestion").GetString());
    }

    // The product service through its start path, desktop mode on; the recording coordinator stands in for the transfer.
    private static async Task RunFirstRunAsync(EngineRuntimeTestHost host, IGgufDownloadCoordinator downloads)
    {
        var services = host.Factory.Services;
        using var firstRun = new FirstRunModelProvisioningService(services.GetRequiredService<IConfiguration>(),
            services.GetRequiredService<IGgufModelStore>(),
            downloads,
            services.GetRequiredService<LlamaCppRuntimeOrchestrationService>(),
            services.GetRequiredService<INodeSettingsStore>(),
            services.GetRequiredService<INodeRuntimeSettings>(),
            TimeProvider.System,
            host.CreateRecordingLogger<FirstRunModelProvisioningService>(),
            services.GetRequiredService<IRuntimeDeviceAudit>(),
            isLocalMode: true,
            pollInterval: TimeSpan.FromMilliseconds(10),
            gpuProbeCeiling: TimeSpan.FromSeconds(1));
        await firstRun.StartAsync(CancellationToken.None);
        await firstRun.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30));
    }

    private static async Task AssertRefusedAndFlaggedAsync(EngineRuntimeTestHost host, string storedDefault, string? suggestion)
    {
        var chat = host.Factory.Services.GetRequiredService<IChatClient>();
        var expected = StaleModelReference.Describe("this request", storedDefault, suggestion);

        var modelLess = await AssertEx.ThrowsAsync<StaleModelReferenceException>(() => chat.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]));
        var explicitSend = await AssertEx.ThrowsAsync<StaleModelReferenceException>(() =>
            chat.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], new ChatOptions
            {
                ModelId = storedDefault
            }));

        AssertEx.Equal(expected, modelLess.Message);
        AssertEx.Equal(expected, explicitSend.Message);
        AssertEx.Empty(host.Gateway.RecordedRequests);
        AssertEx.False(host.Factory.Services.GetRequiredService<IActiveCloudChatClientFactory>().IsCloudProviderSelected(null),
            "A stale default selects no cloud provider.");
        using var client = host.Factory.CreateClient();
        using var settings = await host.GetJsonAsync(client, "/api/local/v1/node-settings");
        var flag = settings.RootElement.GetProperty("staleModelSettings").EnumerateArray()
                           .Single(static item => item.GetProperty("field").GetString() == "defaultModelName");
        AssertEx.Equal(storedDefault, flag.GetProperty("value").GetString());
        AssertEx.Equal<string?>(suggestion, flag.GetProperty("suggestion").ValueKind == JsonValueKind.Null ? null : flag.GetProperty("suggestion").GetString());
    }

    private static async Task SeedAsync(string root, Func<StoredNodeSettings, StoredNodeSettings> change)
    {
        using var store = new NodeSettingsStore(new FakeNodeDataDirectory(EngineRuntimeTestHost.NodeDataPath(root)), NullLogger<NodeSettingsStore>.Instance);
        _ = await store.UpdateAsync(settings => change(settings with
            {
                ExternalAccessProfile = StoredNodeSettings.ExternalAccessProfileRecommended
            }),
            CancellationToken.None);
    }

    private static void DeleteRoot(string root)
    {
        // Scoped to the root's database, as EngineRuntimeTestHost names it; a disposed host has already cleared it, this
        // covers one whose build threw before anyone could dispose it.
        using (var poolKey = new SqliteConnection($"Data Source={Path.Combine(root, "node.sqlite")}"))
        {
            SqliteConnection.ClearPool(poolKey);
        }

        Directory.Delete(root, recursive: true);
    }
}
