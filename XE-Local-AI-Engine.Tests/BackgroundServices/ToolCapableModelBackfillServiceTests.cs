namespace XE_Local_AI_Engine.Tests.BackgroundServices;

using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Client.Services.NodeSettings.Implementation;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     The startup backfill is best-effort: it runs the registrar once, swallows (logged) an unreadable registry or
///     settings file, then names each stale stored model setting once and changes nothing.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class ToolCapableModelBackfillServiceTests
{
    [Test]
    public async Task ExecuteAsync_RunsTheBackfillExactlyOnce()
    {
        var registrar = Substitute.For<IToolCapableModelRegistrar>();
        _ = registrar.BackfillInstalledAsync(Arg.Any<CancellationToken>()).Returns(3);
        var logger = new RecordingLogger<ToolCapableModelBackfillService>();
        using var service = CreateService(registrar, logger);

        await BackgroundServiceTestHelper.RunExecuteAsync(service, CancellationToken.None);

        _ = await registrar.Received(1).BackfillInstalledAsync(Arg.Any<CancellationToken>());
        AssertEx.Empty(logger.Entries);
    }

    [Test]
    public async Task ExecuteAsync_WhenTheRegistrarThrows_LogsAndDoesNotFaultTheHost()
    {
        var registrar = Substitute.For<IToolCapableModelRegistrar>();
        _ = registrar.BackfillInstalledAsync(Arg.Any<CancellationToken>())
                     .ThrowsAsync(new IOException("the installed-model descriptor directory is unreadable"));
        var logger = new RecordingLogger<ToolCapableModelBackfillService>();
        using var service = CreateService(registrar, logger);

        await BackgroundServiceTestHelper.RunExecuteAsync(service, CancellationToken.None);

        AssertEx.True(logger.HasEntry(LogLevel.Warning, "Could not backfill the tool-capable model list"),
            "A failed backfill must be reported, not silently dropped.");
    }

    [Test]
    public async Task ExecuteAsync_WhenCancelledDuringStartup_StopsQuietly()
    {
        var registrar = Substitute.For<IToolCapableModelRegistrar>();
        _ = registrar.BackfillInstalledAsync(Arg.Any<CancellationToken>())
                     .ThrowsAsync(new OperationCanceledException());
        var logger = new RecordingLogger<ToolCapableModelBackfillService>();
        using var service = CreateService(registrar, logger);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await BackgroundServiceTestHelper.RunExecuteAsync(service, cancellation.Token);

        // Shutdown during startup is not a fault, so it must not be reported as one.
        AssertEx.Empty(logger.Entries);
    }

    [Test]
    public async Task ExecuteAsync_LogsOneInformationLinePerStaleStoredValue_AndWritesNothing()
    {
        var stored = new StoredNodeSettings
        {
            DefaultModelName = "org/Model-GGUF:Q4_K_M",
            KeepModelWarmModelName = "ext:xe-vllm/gone"
        };
        var store = new FakeNodeSettingsStore(stored);
        var administration = Substitute.For<INodeSettingsAdministrationService>();
        _ = administration.FindStaleModelSettingsAsync(stored, Arg.Any<CancellationToken>()).Returns([
            new StaleModelSetting
            {
                Field = "defaultModelName",
                Value = "org/Model-GGUF:Q4_K_M",
                Suggestion = "rt:llamacpp/org/Model-GGUF:Q4_K_M"
            },
            new StaleModelSetting
            {
                Field = "keepModelWarmModelName",
                Value = "ext:xe-vllm/gone"
            }
        ]);
        var logger = new RecordingLogger<ToolCapableModelBackfillService>();
        using var service = new ToolCapableModelBackfillService(Substitute.For<IToolCapableModelRegistrar>(), store, administration, logger);

        await BackgroundServiceTestHelper.RunExecuteAsync(service, CancellationToken.None);

        AssertEx.Equal(2, logger.Entries.Count);
        AssertEx.True(logger.Entries.All(static entry => entry.Level == LogLevel.Information), logger.AllText);
        AssertEx.True(logger.HasEntry(LogLevel.Information,
                StaleModelReference.Describe("node setting defaultModelName", "org/Model-GGUF:Q4_K_M", "rt:llamacpp/org/Model-GGUF:Q4_K_M")),
            logger.AllText);
        AssertEx.True(logger.HasEntry(LogLevel.Information, StaleModelReference.Describe("node setting keepModelWarmModelName", "ext:xe-vllm/gone")),
            logger.AllText);
        AssertEx.Equal(0, store.WriteCount);
    }

    [Test]
    public async Task ExecuteAsync_WhenTheStaleCheckThrows_LogsAndDoesNotFaultTheHost()
    {
        var administration = Substitute.For<INodeSettingsAdministrationService>();
        _ = administration.FindStaleModelSettingsAsync(Arg.Any<StoredNodeSettings>(), Arg.Any<CancellationToken>())
                          .ThrowsAsync(new IOException("the model registry is unreadable"));
        var logger = new RecordingLogger<ToolCapableModelBackfillService>();
        using var service = new ToolCapableModelBackfillService(Substitute.For<IToolCapableModelRegistrar>(),
            new FakeNodeSettingsStore(new StoredNodeSettings()),
            administration,
            logger);

        await BackgroundServiceTestHelper.RunExecuteAsync(service, CancellationToken.None);

        AssertEx.True(logger.HasEntry(LogLevel.Warning, "Could not check the stored model settings"), logger.AllText);
    }

    private static ToolCapableModelBackfillService CreateService(IToolCapableModelRegistrar registrar, RecordingLogger<ToolCapableModelBackfillService> logger)
    {
        var administration = Substitute.For<INodeSettingsAdministrationService>();
        _ = administration.FindStaleModelSettingsAsync(Arg.Any<StoredNodeSettings>(), Arg.Any<CancellationToken>()).Returns([]);
        return new ToolCapableModelBackfillService(registrar, new FakeNodeSettingsStore(new StoredNodeSettings()), administration, logger);
    }
}
