namespace XE_Local_AI_Engine.Tests.Transcription;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using XE_Local_AI_Engine.Client.Hosting;
using XE_Local_AI_Engine.Client.Persistence;
using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Persistence.Implementation;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Client.Services.Transcription;
using XE_Local_AI_Engine.Client.Services.Transcription.Implementation;
using XE_Local_AI_Engine.Client.Services.Transcription.Live;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.WhisperCpp.Contracts;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     Rows a dead process left Transcribing are failed at startup with the interrupted reason, every other row is left alone,
///     and a graceful stop ends a real live session while the container can still persist it.
/// </summary>
[Category(TestCategories.Integration)]
public sealed class TranscriptionSessionLifecycleServiceTests : IDisposable
{
    private readonly string _rootPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_rootPath))
        {
            Directory.Delete(_rootPath, recursive: true);
        }
    }

    [Test]
    public async Task StartAsync_FailsOnlyTranscribingRows()
    {
        await using var provider = await BuildProviderAsync();
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();

        var createdId = await SeedAsync(scopeFactory, TranscriptionSessionStatus.Created);
        var batchId = await SeedAsync(scopeFactory, TranscriptionSessionStatus.Transcribing);
        var liveId = await SeedAsync(scopeFactory, TranscriptionSessionStatus.Transcribing, TranscriptionSourceKind.Microphone);
        var completedId = await SeedAsync(scopeFactory, TranscriptionSessionStatus.Completed);

        await NewService(scopeFactory, Substitute.For<ILiveTranscriptionSessionRegistry>()).StartAsync(CancellationToken.None);

        foreach (var interruptedId in new[]
                 {
                     batchId,
                     liveId
                 })
        {
            var row = AssertEx.NotNull(await GetAsync(scopeFactory, interruptedId));
            AssertEx.Equal(TranscriptionSessionStatus.Failed, row.Status);
            AssertEx.Equal(TranscriptionSessionLifecycleService.InterruptedErrorCode, row.ErrorCode);
            AssertEx.Equal(TranscriptionSessionLifecycleService.InterruptedReason, row.ErrorMessage);
        }

        AssertEx.Equal(TranscriptionSessionStatus.Created, AssertEx.NotNull(await GetAsync(scopeFactory, createdId)).Status);
        AssertEx.Equal(TranscriptionSessionStatus.Completed, AssertEx.NotNull(await GetAsync(scopeFactory, completedId)).Status);
    }

    [Test]
    public async Task StartAsync_FailsTranscribingRowsOnEveryPage()
    {
        await using var provider = await BuildProviderAsync();
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();

        // One page is 200 rows; every tenth of 205 rows is Transcribing, so they sit on both pages.
        var transcribing = new List<Guid>();
        for (var index = 0; index < 205; index++)
        {
            var status = index % 10 == 0 ? TranscriptionSessionStatus.Transcribing : TranscriptionSessionStatus.Completed;
            var id = await SeedAsync(scopeFactory, status, createdAtUtc: index + 1);
            if (status == TranscriptionSessionStatus.Transcribing)
            {
                transcribing.Add(id);
            }
        }

        await NewService(scopeFactory, Substitute.For<ILiveTranscriptionSessionRegistry>()).StartAsync(CancellationToken.None);

        foreach (var id in transcribing)
        {
            AssertEx.Equal(TranscriptionSessionStatus.Failed, AssertEx.NotNull(await GetAsync(scopeFactory, id)).Status);
        }
    }

    [Test]
    public async Task StopAsync_WithAnOpenLiveSession_LeavesTheRowCancelledAfterTheContainerIsDisposed()
    {
        // The real registry and service in one container, as in the host: without StopAsync the container's own disposal
        // ends the session after the provider is gone, the store scope cannot be opened, and the row stays Transcribing.
        Guid sessionId;
        await using (var host = await BuildProviderAsync(AddLiveTranscription))
        {
            var service = host.GetRequiredService<ITranscriptionService>();
            var created = await service.CreateSessionAsync(new CreateTranscriptionSessionInput
            {
                SourceKind = nameof(TranscriptionSourceKind.Microphone)
            }, CancellationToken.None);
            sessionId = created.Id;
            AssertEx.Equal(StartLiveOutcome.Started, (await service.StartLiveAsync(sessionId, CancellationToken.None)).Outcome);

            await NewService(host.GetRequiredService<IServiceScopeFactory>(), host.GetRequiredService<ILiveTranscriptionSessionRegistry>())
                .StopAsync(CancellationToken.None);
        }

        await using var reader = await BuildProviderAsync();
        var row = AssertEx.NotNull(await GetAsync(reader.GetRequiredService<IServiceScopeFactory>(), sessionId));
        AssertEx.Equal(TranscriptionSessionStatus.Cancelled, row.Status);
    }

    [Test]
    public async Task HostStart_DeletesOrphanedTranscriptionAudio_BeforeTheServerStarts_AndNothingElse()
    {
        // A hard kill skips TranscriptionUploadSlot.DisposeAsync, so the recording stays on disk against ADR 0012. The fixture strips
        // hosted services, so this one is put back; a test host takes no lease, so this one holds and claims it as a desktop host does.
        string? leasedDataDirectory = null;
        await using var factory = new TestServerWebAppFactory
        {
            ConfigureAdditionalTestServices = services =>
            {
                services.AddHostedService<TranscriptionSessionLifecycleService>();
                services.AddSingleton(new NodeLaunchContext
                {
                    IsLocalMode = false,
                    LeasedDataDirectory = leasedDataDirectory
                });
            }
        };
        leasedDataDirectory = factory.NodeDataDirectoryPath;
        _ = Directory.CreateDirectory(leasedDataDirectory);
        AssertEx.Succeeded(SingleInstanceLease.TryAcquire(leasedDataDirectory, out var lease), "The test must hold the data directory's lease.");
        using var heldLease = lease;
        var tmp = Path.Combine(factory.NodeDataDirectoryPath, "tmp");
        var transcriptionTemp = Path.Combine(tmp, "transcription");
        _ = Directory.CreateDirectory(transcriptionTemp);
        var orphanSource = Path.Combine(transcriptionTemp, Guid.NewGuid().ToString("N") + ".ogg");
        var orphanTranscode = Path.Combine(transcriptionTemp, Guid.NewGuid().ToString("N") + ".wav");
        var unrelated = Path.Combine(tmp, "unrelated.bin");
        foreach (var path in new[]
                 {
                     orphanSource,
                     orphanTranscode,
                     unrelated
                 })
        {
            await File.WriteAllBytesAsync(path, [1, 2, 3]);
        }

        var services = factory.Services;

        AssertEx.False(File.Exists(orphanSource), "An upload a dead process left behind must be deleted at startup.");
        AssertEx.False(File.Exists(orphanTranscode), "A transcode a dead process left behind must be deleted at startup.");
        AssertEx.True(File.Exists(unrelated), "The sweep must never reach outside the transcription temp folder.");

        // The ordering the sweep relies on, read from this host: it starts before the web host service that starts the
        // server, and hosted services start one at a time, so no upload slot can exist while it runs.
        var hosted = services.GetServices<IHostedService>().ToList();
        var sweepIndex = hosted.FindIndex(static service => service is TranscriptionSessionLifecycleService);
        var serverIndex = hosted.FindIndex(static service => string.Equals(service.GetType().Name, "GenericWebHostService", StringComparison.Ordinal));
        AssertEx.True(sweepIndex >= 0 && serverIndex > sweepIndex, $"The sweep (index {sweepIndex}) must start before the server (index {serverIndex}).");
        AssertEx.False(services.GetRequiredService<IOptions<HostOptions>>().Value.ServicesStartConcurrently);

        // A slot minted once the node serves is the slot's own business: the sweep ran once and is over.
        await using var slot = await services.GetRequiredService<ITranscriptionService>().BeginUploadAsync(Guid.NewGuid(), ".wav", CancellationToken.None);
        await File.WriteAllBytesAsync(slot.SourcePath, [1, 2, 3]);
        using (var client = factory.CreateClient())
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/local/v1/transcription/runtime");
            factory.AddNodeBearerToken(request);
            using var response = await client.SendAsync(request);
            AssertEx.True(response.IsSuccessStatusCode, $"The control request must be served; got {response.StatusCode}.");
        }

        AssertEx.True(File.Exists(slot.SourcePath), "A live slot's file must survive while the node serves.");
    }

    [Test]
    public async Task HostStart_OfASecondHostOnALeasedDataDirectory_LeavesTheFirstHostsPendingAudio()
    {
        // A headless host takes no lease, so it may start beside a live host on the same data directory; the first host's
        // closed upload, waiting for its transcription, must survive the second host's startup.
        await using var secondHost = new TestServerWebAppFactory
        {
            ConfigureAdditionalTestServices = static services => services.AddHostedService<TranscriptionSessionLifecycleService>()
        };
        var transcriptionTemp = Path.Combine(secondHost.NodeDataDirectoryPath, "tmp", "transcription");
        _ = Directory.CreateDirectory(transcriptionTemp);
        AssertEx.Succeeded(SingleInstanceLease.TryAcquire(secondHost.NodeDataDirectoryPath, out var lease), "The first host must hold the data directory's lease.");
        using var firstHostLease = lease;
        var pending = Path.Combine(transcriptionTemp, MintedName(".wav"));
        await File.WriteAllBytesAsync(pending, [1, 2, 3]);

        _ = secondHost.Services;

        AssertEx.True(File.Exists(pending), "A host without the lease must not delete another live host's pending audio.");
    }

    [Test]
    public async Task StartAsync_DeletesOnlyTheNamesAnUploadSlotMints()
    {
        var transcriptionTemp = Directory.CreateDirectory(Path.Combine(_rootPath, "tmp", "transcription")).FullName;
        string[] minted = [MintedName(".ogg"), MintedName(".wav"), MintedName(string.Empty)];
        string[] foreign =
        [
            "notes.txt",
            MintedName(".tar.gz"),
            MintedName(".abcdefghijklmnop"),
            Guid.NewGuid().ToString("N").ToUpperInvariant() + ".wav",
            Guid.NewGuid().ToString("D") + ".wav"
        ];
        foreach (var name in minted.Concat(foreign))
        {
            await File.WriteAllBytesAsync(Path.Combine(transcriptionTemp, name), [1, 2, 3]);
        }

        await StartSweepAsync(_rootPath);

        foreach (var name in minted)
        {
            AssertEx.False(File.Exists(Path.Combine(transcriptionTemp, name)), $"'{name}' is an orphan an upload slot minted and must be deleted.");
        }

        foreach (var name in foreign)
        {
            AssertEx.True(File.Exists(Path.Combine(transcriptionTemp, name)), $"'{name}' is no name an upload slot mints and must survive.");
        }
    }

    [Test]
    [Arguments("tmp", "transcription")]
    [Arguments("tmp/transcription", "")]
    public async Task StartAsync_WithALinkOnThePathToTheTempFolder_LeavesTheTargetAlone(string linkedPath, string targetBelowLink)
    {
        SymlinkSupport.EnsureSupported();

        var outside = Directory.CreateDirectory(Path.Combine(_rootPath, "outside")).FullName;
        var link = Path.Combine(_rootPath, linkedPath);
        _ = Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        _ = Directory.CreateSymbolicLink(link, outside);
        var target = Directory.CreateDirectory(Path.Combine(outside, targetBelowLink)).FullName;
        var treasure = Path.Combine(target, MintedName(".wav"));
        await File.WriteAllBytesAsync(treasure, [1, 2, 3]);
        var logger = new RecordingLogger<TranscriptionSessionLifecycleService>();

        await StartSweepAsync(_rootPath, logger);

        AssertEx.True(File.Exists(treasure), "Nothing behind a linked directory may be deleted.");
        AssertEx.True(logger.HasEntry(LogLevel.Warning, "is a link"), "A refused sweep says why.");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task StartAsync_WithoutTheDataDirectoryLease_LeavesEveryFile(bool leaseOnAnotherDirectory)
    {
        var orphan = Path.Combine(Directory.CreateDirectory(Path.Combine(_rootPath, "tmp", "transcription")).FullName, MintedName(".wav"));
        await File.WriteAllBytesAsync(orphan, [1, 2, 3]);
        var logger = new RecordingLogger<TranscriptionSessionLifecycleService>();

        await StartSweepAsync(leaseOnAnotherDirectory ? _rootPath + "-other" : null, logger);

        AssertEx.True(File.Exists(orphan), "Without the lease another live host may own this file.");
        AssertEx.True(logger.HasEntry(LogLevel.Information, "single-instance lease"), "A skipped sweep says why.");
    }

    private static string MintedName(string extension) =>
        Guid.NewGuid().ToString("N") + extension;

    private async Task StartSweepAsync(string? leasedDataDirectory, RecordingLogger<TranscriptionSessionLifecycleService>? logger = null)
    {
        await using var provider = await BuildProviderAsync();
        await NewService(provider.GetRequiredService<IServiceScopeFactory>(), Substitute.For<ILiveTranscriptionSessionRegistry>(), leasedDataDirectory, logger)
            .StartAsync(CancellationToken.None);
    }

    private void AddLiveTranscription(IServiceCollection services)
    {
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(Options.Create(new TranscriptionOptions()));
        services.AddSingleton<IWhisperTranscriber>(new FakeWhisperTranscriber());
        services.AddSingleton<IWhisperServerSupervisor>(new FakeWhisperServerSupervisor());
        services.AddSingleton<IAudioTranscoder>(new FakeAudioTranscoder());
        services.AddSingleton<ITranscriptionRuntimeService>(new FakeTranscriptionRuntimeService("ggml-tiny"));
        services.AddSingleton<INodeDataDirectory>(new FakeNodeDataDirectory(_rootPath));
        services.AddSingleton<ITranscriptionEventPublisher, NullTranscriptionEventPublisher>();
        services.AddSingleton<ILiveTranscriptionSessionRegistry, LiveTranscriptionSessionRegistry>();
        services.AddSingleton<ITranscriptionService, TranscriptionService>();
    }

    private TranscriptionSessionLifecycleService NewService(IServiceScopeFactory scopeFactory,
        ILiveTranscriptionSessionRegistry registry,
        string? leasedDataDirectory = null,
        ILogger<TranscriptionSessionLifecycleService>? logger = null) =>
        new(scopeFactory,
            registry,
            new FakeNodeDataDirectory(_rootPath),
            new NodeLaunchContext
            {
                IsLocalMode = false,
                LeasedDataDirectory = leasedDataDirectory
            },
            TimeProvider.System,
            logger ?? NullLogger<TranscriptionSessionLifecycleService>.Instance);

    private static async Task<Guid> SeedAsync(IServiceScopeFactory scopeFactory,
        TranscriptionSessionStatus status,
        TranscriptionSourceKind sourceKind = TranscriptionSourceKind.File,
        long createdAtUtc = 1)
    {
        var id = Guid.NewGuid();
        await using var scope = scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ITranscriptionSessionStore>();
        await store.CreateAsync(new TranscriptionSessionCreate
        {
            Id = id,
            Title = "a lifecycle session",
            SourceKind = sourceKind,
            ModelId = "small",
            ConfigJson = "{}",
            CreatedAtUtc = createdAtUtc
        }, CancellationToken.None);
        _ = await store.SetStatusAsync(id, status, updatedAtUtc: 2, CancellationToken.None);
        return id;
    }

    private static async Task<TranscriptionSessionDetailView?> GetAsync(IServiceScopeFactory scopeFactory, Guid id)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ITranscriptionSessionStore>().GetWithSegmentsAsync(id, CancellationToken.None);
    }

    private async Task<ServiceProvider> BuildProviderAsync(Action<IServiceCollection>? configure = null)
    {
        _ = Directory.CreateDirectory(_rootPath);
        var services = new ServiceCollection();
        services.AddScoped<INodeSqliteKeyHolder, NullNodeSqliteKeyHolder>();
        services.AddDbContext<NodeChatDbContext>(options => options.UseSqlite($"Data Source={Path.Combine(_rootPath, "transcription.sqlite")}"));
        services.AddScoped<ITranscriptionSessionStore, TranscriptionSessionStore>();
        configure?.Invoke(services);

        var provider = services.BuildServiceProvider(validateScopes: true);
        await using var scope = provider.CreateAsyncScope();
        _ = await scope.ServiceProvider.GetRequiredService<NodeChatDbContext>().Database.EnsureCreatedAsync();
        return provider;
    }
}
