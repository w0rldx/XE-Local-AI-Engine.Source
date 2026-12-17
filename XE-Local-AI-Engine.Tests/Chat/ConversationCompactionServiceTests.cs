namespace XE_Local_AI_Engine.Tests.Chat;

using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using XE_Local_AI_Engine.Client.Models;
using XE_Local_AI_Engine.Client.Services.Capacity;
using XE_Local_AI_Engine.Client.Services.Capacity.Implementation;
using XE_Local_AI_Engine.Client.Services.Chat;
using XE_Local_AI_Engine.Client.Services.Chat.Compaction;
using XE_Local_AI_Engine.Client.Services.Chat.Compaction.State;
using XE_Local_AI_Engine.Client.Services.CloudProviders;
using XE_Local_AI_Engine.Client.Services.Invocation.Context;
using XE_Local_AI_Engine.Client.Services.Invocation.Implementation;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Capabilities;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Tests.Testing;
using XE_Local_AI_Engine.Tests.Testing.Builders;

[Category(TestCategories.Unit)]
public sealed class ConversationCompactionServiceTests
{
    private static readonly Guid ConversationId = Guid.NewGuid();

    [Test]
    public async Task Swap_NeverDisplacesALeasedMainModel()
    {
        var supervisor = Substitute.For<ILlamaServerProcessSupervisor>();
        supervisor.ListRunningProcesses().Returns(new List<LlamaServerRunningProcess>
        {
            new()
            {
                ModelName = "main",
                Role = ModelRole.Chat,
                LastUsedUtc = DateTimeOffset.UnixEpoch,
                ActiveLeases = 1
            }
        });
        await using var swap = new CompactionSwap(supervisor, NullLogger.Instance, TimeProvider.System);
        await swap.PrepareAsync("rt:llamacpp/main", "rt:llamacpp/helper", CancellationToken.None);
        AssertEx.False(swap.Swapped);
        await supervisor.DidNotReceive().TryEvictIdleAsync(Arg.Any<string>(), ModelRole.Chat, Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Swap_RestoresAnIdleMainModelAfterCapacityRefusal()
    {
        var supervisor = Substitute.For<ILlamaServerProcessSupervisor>();
        var resident = "main";
        supervisor.ListRunningProcesses().Returns(_ => resident is null
            ? []
            : new List<LlamaServerRunningProcess>
            {
                new()
                {
                    ModelName = resident,
                    Role = ModelRole.Chat,
                    LastUsedUtc = DateTimeOffset.UnixEpoch
                }
            });
        supervisor.TryEvictIdleAsync(Arg.Any<string>(), ModelRole.Chat, Arg.Any<CancellationToken>()).Returns(call =>
        {
            AssertEx.Equal(resident, call.Arg<string>());
            resident = null;
            return true;
        });
        supervisor.EnsureRunningAsync(Arg.Any<string>(), ModelRole.Chat, ModelResidencyIntent.Background, Arg.Any<CancellationToken>())
                  .Returns(call =>
                  {
                      if (resident is not null)
                      {
                          throw new LlamaCapacityRefusedException("full");
                      }

                      resident = call.Arg<string>();
                      return new LlamaServerEndpoint
                      {
                          ModelName = resident,
                          Role = ModelRole.Chat,
                          BaseAddress = new Uri("http://localhost")
                      };
                  });
        var clock = new ManualTimeProvider();
        var audit = Substitute.For<IRuntimeDeviceAudit>();
        var occupied = new HardwareProfile
        {
            TotalRamBytes = 32_000_000_000,
            AvailableRamBytes = 16_000_000_000,
            VramBytes = 8_000_000_000,
            AvailableVramBytes = 1_000_000_000,
            GpuAccelAvailable = true,
            VramKnown = true,
            GpuVendor = GpuVendor.Nvidia,
            CpuCores = 8,
            FreeDiskBytes = 0
        };
        var free = occupied with
        {
            AvailableVramBytes = 7_000_000_000
        };
        audit.GetEffectiveProfileAsync(false, Arg.Any<CancellationToken>()).Returns(occupied);
        audit.GetEffectiveProfileAsync(true, Arg.Any<CancellationToken>()).Returns(occupied, free, occupied, occupied, free);
        var swap = new CompactionSwap(supervisor, NullLogger.Instance, clock, audit);
        try
        {
            using var caller = new CancellationTokenSource();
            var prepare = swap.PrepareAsync("rt:llamacpp/main", "rt:llamacpp/helper", caller.Token);
            AssertEx.Null(resident, "The helper must wait until the GPU reports freed VRAM.");
            clock.Advance(TimeSpan.FromSeconds(1));
            await prepare.WaitAsync(TestBudgets.Contended);
            AssertEx.True(swap.Swapped);
            AssertEx.Equal("helper", resident);
            await supervisor.Received(1).TryEvictIdleAsync("main", ModelRole.Chat, caller.Token);
        }
        finally
        {
            var restore = swap.DisposeAsync().AsTask();
            AssertEx.Null(resident, "The original model also waits for the GPU.");
            await audit.Received(4).GetEffectiveProfileAsync(true, Arg.Any<CancellationToken>());
            clock.Advance(TimeSpan.FromSeconds(1));
            await restore.WaitAsync(TestBudgets.Contended);
        }

        AssertEx.Equal("main", resident);
        await supervisor.Received(1).TryEvictIdleAsync("helper", ModelRole.Chat, Arg.Any<CancellationToken>());
        await supervisor.Received(1).EnsureRunningAsync("main", ModelRole.Chat, ModelResidencyIntent.Background, Arg.Any<CancellationToken>());
    }

    private static ILlamaServerProcessSupervisor RefuseFirstLoad(CancellationTokenSource? cancelLoad = null)
    {
        var supervisor = Substitute.For<ILlamaServerProcessSupervisor>();
        supervisor.ListRunningProcesses().Returns(new List<LlamaServerRunningProcess>
        {
            new()
            {
                ModelName = "main",
                Role = ModelRole.Chat,
                LastUsedUtc = DateTimeOffset.UnixEpoch
            }
        });
        supervisor.TryEvictIdleAsync(Arg.Any<string>(), ModelRole.Chat, Arg.Any<CancellationToken>()).Returns(true);
        var attempts = 0;
        supervisor.EnsureRunningAsync("helper", ModelRole.Chat, ModelResidencyIntent.Background, Arg.Any<CancellationToken>())
                  .Returns(async _ =>
                  {
                      if (++attempts == 1)
                      {
                          throw new LlamaCapacityRefusedException("full");
                      }

                      if (cancelLoad is not null)
                      {
                          await cancelLoad.CancelAsync();
                          cancelLoad.Token.ThrowIfCancellationRequested();
                      }

                      return new LlamaServerEndpoint
                      {
                          ModelName = "helper",
                          Role = ModelRole.Chat,
                          BaseAddress = new Uri("http://localhost")
                      };
                  });
        return supervisor;
    }

    [Test]
    public async Task Swap_WhenALeaseWinsTheRace_LeavesTheMainModelAlone()
    {
        var supervisor = RefuseFirstLoad();
        supervisor.TryEvictIdleAsync("main", ModelRole.Chat, Arg.Any<CancellationToken>()).Returns(false);
        await using var swap = new CompactionSwap(supervisor, NullLogger.Instance, TimeProvider.System);

        await AssertEx.ThrowsAsync<LlamaCapacityRefusedException>(() => swap.PrepareAsync("rt:llamacpp/main", "rt:llamacpp/helper", CancellationToken.None));

        AssertEx.False(swap.Swapped);
        await supervisor.Received(1).EnsureRunningAsync("helper", ModelRole.Chat, ModelResidencyIntent.Background, Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Swap_WhenTheSecondLoadIsCancelled_ReclaimsTheHelperBeforeRestoring()
    {
        using var caller = new CancellationTokenSource();
        var supervisor = RefuseFirstLoad(caller);
        await using (var swap = new CompactionSwap(supervisor, NullLogger.Instance, TimeProvider.System))
        {
            await AssertEx.ThrowsAsync<OperationCanceledException>(() => swap.PrepareAsync("rt:llamacpp/main", "rt:llamacpp/helper", caller.Token));
        }

        await supervisor.Received(1).TryEvictIdleAsync("helper", ModelRole.Chat, Arg.Is<CancellationToken>(token => !token.IsCancellationRequested));
        await supervisor.Received(1).EnsureRunningAsync("main", ModelRole.Chat, ModelResidencyIntent.Background, Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Swap_ShutdownDuringCleanup_CancelsEvictionAndSkipsTheRestore()
    {
        var supervisor = RefuseFirstLoad();
        using var shutdown = new CancellationTokenSource();
        var blocked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        supervisor.TryEvictIdleAsync("helper", ModelRole.Chat, Arg.Any<CancellationToken>())
                  .Returns(call => blocked.Task.WaitAsync(call.Arg<CancellationToken>()));
        var swap = new CompactionSwap(supervisor, NullLogger.Instance, TimeProvider.System, stopping: shutdown.Token);
        await swap.PrepareAsync("rt:llamacpp/main", "rt:llamacpp/helper", CancellationToken.None);

        var cleanup = swap.DisposeAsync().AsTask();
        await shutdown.CancelAsync();
        await cleanup.WaitAsync(TestBudgets.Contended);

        await supervisor.Received(1).TryEvictIdleAsync("helper", ModelRole.Chat, Arg.Any<CancellationToken>());
        await supervisor.DidNotReceive().EnsureRunningAsync("main", ModelRole.Chat, Arg.Any<ModelResidencyIntent>(), Arg.Any<CancellationToken>());
    }

    [Test]
    [Arguments(NodeChatGuardedWriteOutcome.Written, ConversationCompactionOutcome.Compacted)]
    [Arguments(NodeChatGuardedWriteOutcome.ConversationNotFound, ConversationCompactionOutcome.ConversationNotFound)]
    [Arguments(NodeChatGuardedWriteOutcome.Superseded, ConversationCompactionOutcome.Superseded)]
    public async Task CompactAsync_ReportsTheSwapAndRestoreTimeForEveryWriteOutcome(NodeChatGuardedWriteOutcome write, ConversationCompactionOutcome expected)
    {
        var supervisor = RefuseFirstLoad();
        var clock = new ManualTimeProvider();
        supervisor.EnsureRunningAsync("main", ModelRole.Chat, ModelResidencyIntent.Background, Arg.Any<CancellationToken>())
                  .Returns(_ =>
                  {
                      clock.Advance(TimeSpan.FromSeconds(1));
                      return new LlamaServerEndpoint
                      {
                          ModelName = "main",
                          Role = ModelRole.Chat,
                          BaseAddress = new Uri("http://localhost")
                      };
                  });
        var service = SelectedCompactor("rt:llamacpp/helper", SynopsisSummarizer(), write, clock, supervisor);

        var result = await service.CompactAsync(ConversationId);

        AssertEx.Equal(expected, result.Outcome);
        AssertEx.True(result.ModelSwapped);
        AssertEx.Equal(1000L, result.DurationMs);
    }

    [Test]
    public async Task CompactAsync_CancellationDuringRestore_LeavesTheSynopsisCommitted()
    {
        using var caller = new CancellationTokenSource();
        var restoring = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<LlamaServerEndpoint>(TaskCreationOptions.RunContinuationsAsynchronously);
        var supervisor = RefuseFirstLoad();
        supervisor.EnsureRunningAsync("main", ModelRole.Chat, ModelResidencyIntent.Background, Arg.Any<CancellationToken>())
                  .Returns(call =>
                  {
                      restoring.SetResult();
                      return release.Task.WaitAsync(call.Arg<CancellationToken>());
                  });
        var persistence = Substitute.For<INodeChatPersistenceService>();
        var service = SelectedCompactor("rt:llamacpp/helper", SynopsisSummarizer(), NodeChatGuardedWriteOutcome.Written,
            TimeProvider.System, supervisor, persistence);

        var request = service.CompactAsync(ConversationId, cancellationToken: caller.Token);
        try
        {
            await restoring.Task.WaitAsync(TestBudgets.Contended);
            await persistence.Received(1).SetCompactionSummaryAsync(Arg.Is<NodeChatSetCompactionSummaryRequest>(write => write.Summary == "SYNOPSIS"), caller.Token);
            await caller.CancelAsync();
            await AssertEx.ThrowsAsync<OperationCanceledException>(() => request.WaitAsync(TestBudgets.Contended));
        }
        finally
        {
            release.SetResult(new LlamaServerEndpoint
            {
                ModelName = "main",
                Role = ModelRole.Chat,
                BaseAddress = new Uri("http://localhost")
            });
        }

        await persistence.Received(1).SetCompactionSummaryAsync(Arg.Any<NodeChatSetCompactionSummaryRequest>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task CompactAsync_WhenChatIsSelected_KeepsTheManualRequestInteractive()
    {
        var summarizer = SynopsisSummarizer();
        var service = SelectedCompactor("chat", summarizer, NodeChatGuardedWriteOutcome.Written, TimeProvider.System, supervisor: null);

        var result = await service.CompactAsync(ConversationId);

        AssertEx.Equal(ConversationCompactionOutcome.Compacted, result.Outcome);
        await summarizer.Received(1).SummarizeAsync(Arg.Is<ConversationSummarizerInput>(input => input.ResidencyIntent == ModelResidencyIntent.Interactive), Arg.Any<CancellationToken>());
    }

    private static ConversationCompactionService SelectedCompactor(string selection, IConversationSummarizer summarizer, NodeChatGuardedWriteOutcome write,
        TimeProvider clock, ILlamaServerProcessSupervisor? supervisor, INodeChatPersistenceService? persistence = null)
    {
        var messages = CompletedMessages(12);
        messages[^1] = messages[^1] with
        {
            Model = "rt:llamacpp/main"
        };
        var conversation = Conversation(messages) with
        {
            SamplingOptions = new SamplingOptions
            {
                CompactionModel = selection,
                AllowCompactionSwap = true
            }
        };
        persistence ??= Substitute.For<INodeChatPersistenceService>();
        persistence.GetConversationAsync(ConversationId, Arg.Any<CancellationToken>()).Returns(conversation);
        persistence.SetCompactionSummaryAsync(Arg.Any<NodeChatSetCompactionSummaryRequest>(), Arg.Any<CancellationToken>()).Returns(write);
        var resolver = Substitute.For<ILocalDefaultChatModelResolver>();
        resolver.ResolveInstalledAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call => call.Arg<string>());
        return CreateService(persistence, summarizer, resolver, timeProvider: clock, supervisor: supervisor);
    }

    [Test]
    public async Task CompactAsync_WhenConversationNotFound_ReturnsConversationNotFoundAndNeverSummarizes()
    {
        var persistence = Substitute.For<INodeChatPersistenceService>();
        persistence.GetConversationAsync(ConversationId, Arg.Any<CancellationToken>()).Returns((NodeChatConversationDto?)null);
        var summarizer = Substitute.For<IConversationSummarizer>();
        var service = CreateService(persistence, summarizer);

        var result = await service.CompactAsync(ConversationId);

        AssertEx.Equal(ConversationCompactionOutcome.ConversationNotFound, result.Outcome);
        await summarizer.DidNotReceive().SummarizeAsync(Arg.Any<ConversationSummarizerInput>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task CompactAsync_WhenAtOrBelowKeepWindow_ReturnsNothingToCompactAndNeverPersists()
    {
        var messages = CompletedMessages(count: 8);
        var conversation = Conversation(messages);
        var persistence = Substitute.For<INodeChatPersistenceService>();
        persistence.GetConversationAsync(ConversationId, Arg.Any<CancellationToken>()).Returns(conversation);
        var summarizer = Substitute.For<IConversationSummarizer>();
        var service = CreateService(persistence, summarizer);

        var result = await service.CompactAsync(ConversationId);

        AssertEx.Equal(ConversationCompactionOutcome.NothingToCompact, result.Outcome);
        await summarizer.DidNotReceive().SummarizeAsync(Arg.Any<ConversationSummarizerInput>(), Arg.Any<CancellationToken>());
        await persistence.DidNotReceive().SetCompactionSummaryAsync(Arg.Any<NodeChatSetCompactionSummaryRequest>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task CompactAsync_WhenTwelveMessagesNoPriorSummary_FoldsOldestFourAndPersistsSynopsis()
    {
        var messages = CompletedMessages(count: 12);
        var conversation = Conversation(messages);
        var persistence = Substitute.For<INodeChatPersistenceService>();
        persistence.GetConversationAsync(ConversationId, Arg.Any<CancellationToken>()).Returns(conversation);
        persistence.SetCompactionSummaryAsync(Arg.Any<NodeChatSetCompactionSummaryRequest>(), Arg.Any<CancellationToken>()).Returns(NodeChatGuardedWriteOutcome.Written);
        var resolver = Substitute.For<ILocalDefaultChatModelResolver>();
        resolver.ResolveAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns("local-model");
        var summarizer = Substitute.For<IConversationSummarizer>();
        summarizer.SummarizeAsync(Arg.Any<ConversationSummarizerInput>(), Arg.Any<CancellationToken>()).Returns("SYNOPSIS");
        var service = CreateService(persistence, summarizer, resolver);

        var result = await service.CompactAsync(ConversationId);

        AssertEx.Equal(ConversationCompactionOutcome.Compacted, result.Outcome);
        AssertEx.Equal("SYNOPSIS", result.Summary);
        AssertEx.Equal(4, result.MessagesFolded);
        AssertEx.Equal(3, result.CoversToSequence);

        await persistence.Received(1)
                         .SetCompactionSummaryAsync(Arg.Is<NodeChatSetCompactionSummaryRequest>(request => request.Summary == "SYNOPSIS" && request.CoversToSequence == 3),
                             Arg.Any<CancellationToken>());

        await summarizer.Received(1)
                        .SummarizeAsync(Arg.Is<ConversationSummarizerInput>(input => input.PriorSummary == null && input.Messages.Count == 4), Arg.Any<CancellationToken>());
        var capturedInput = (ConversationSummarizerInput)summarizer.ReceivedCalls().Single().GetArguments()[0]!;
        AssertEx.Equal(4, capturedInput.Messages.Count);
        AssertEx.True(capturedInput.PriorSummary is null, "Expected no prior summary to be threaded through.");
        for (var sequence = 0; sequence < 4; sequence++)
        {
            AssertEx.Equal(messages[sequence].Content, capturedInput.Messages[sequence].Content);
            AssertEx.Equal(messages[sequence].Role, capturedInput.Messages[sequence].Role);
        }
    }

    [Test]
    public async Task CompactAsync_WhenNoLocalModelResolved_ReturnsNoLocalModelAndNeverSummarizes()
    {
        var messages = CompletedMessages(count: 12);
        var conversation = Conversation(messages);
        var persistence = Substitute.For<INodeChatPersistenceService>();
        persistence.GetConversationAsync(ConversationId, Arg.Any<CancellationToken>()).Returns(conversation);
        var resolver = Substitute.For<ILocalDefaultChatModelResolver>();
        resolver.ResolveAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns((string?)null);
        var summarizer = Substitute.For<IConversationSummarizer>();
        var service = CreateService(persistence, summarizer, resolver);

        var result = await service.CompactAsync(ConversationId);

        AssertEx.Equal(ConversationCompactionOutcome.NoLocalModel, result.Outcome);
        await summarizer.DidNotReceive().SummarizeAsync(Arg.Any<ConversationSummarizerInput>(), Arg.Any<CancellationToken>());
        await persistence.DidNotReceive().SetCompactionSummaryAsync(Arg.Any<NodeChatSetCompactionSummaryRequest>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task CompactAsync_WhenSummarizerReturnsNull_ReturnsSummarizerReturnedNothingAndNeverPersists()
    {
        var messages = CompletedMessages(count: 12);
        var conversation = Conversation(messages);
        var persistence = Substitute.For<INodeChatPersistenceService>();
        persistence.GetConversationAsync(ConversationId, Arg.Any<CancellationToken>()).Returns(conversation);
        var resolver = Substitute.For<ILocalDefaultChatModelResolver>();
        resolver.ResolveAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns("local-model");
        var summarizer = Substitute.For<IConversationSummarizer>();
        summarizer.SummarizeAsync(Arg.Any<ConversationSummarizerInput>(), Arg.Any<CancellationToken>()).Returns((string?)null);
        var service = CreateService(persistence, summarizer, resolver);

        var result = await service.CompactAsync(ConversationId);

        AssertEx.Equal(ConversationCompactionOutcome.SummarizerReturnedNothing, result.Outcome);
        await persistence.DidNotReceive().SetCompactionSummaryAsync(Arg.Any<NodeChatSetCompactionSummaryRequest>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task CompactAsync_WhenPriorCoverBelowCutoff_SummarizesOnlyTheNewSpanWithPriorSummary()
    {
        // 12 completed messages (0..11), keep=8 -> cutoff sequence is 3. A prior synopsis already covers sequence 1, so
        // only sequences (1, 3] = {2, 3} are new and should be folded, carrying the prior synopsis text forward.
        var messages = CompletedMessages(count: 12);
        var conversation = Conversation(messages, compactionSummary: "OLD", coversToSequence: 1);
        var persistence = Substitute.For<INodeChatPersistenceService>();
        persistence.GetConversationAsync(ConversationId, Arg.Any<CancellationToken>()).Returns(conversation);
        persistence.SetCompactionSummaryAsync(Arg.Any<NodeChatSetCompactionSummaryRequest>(), Arg.Any<CancellationToken>()).Returns(NodeChatGuardedWriteOutcome.Written);
        var resolver = Substitute.For<ILocalDefaultChatModelResolver>();
        resolver.ResolveAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns("local-model");
        var summarizer = Substitute.For<IConversationSummarizer>();
        summarizer.SummarizeAsync(Arg.Any<ConversationSummarizerInput>(), Arg.Any<CancellationToken>()).Returns("MERGED");
        var service = CreateService(persistence, summarizer, resolver);

        var result = await service.CompactAsync(ConversationId);

        AssertEx.Equal(ConversationCompactionOutcome.Compacted, result.Outcome);
        AssertEx.Equal(2, result.MessagesFolded);
        AssertEx.Equal(3, result.CoversToSequence);

        var capturedInput = (ConversationSummarizerInput)summarizer.ReceivedCalls().Single().GetArguments()[0]!;
        AssertEx.Equal("OLD", capturedInput.PriorSummary);
        AssertEx.Equal(2, capturedInput.Messages.Count);
        AssertEx.Equal(messages[2].Content, capturedInput.Messages[0].Content);
        AssertEx.Equal(messages[3].Content, capturedInput.Messages[1].Content);
    }

    [Test]
    public async Task CompactAsync_WhenPriorCoverAlreadyAtCutoff_ReturnsNothingToCompactAndNeverSummarizes()
    {
        // Prior synopsis already covers up to the computed cutoff sequence (3) -> nothing new is foldable.
        var messages = CompletedMessages(count: 12);
        var conversation = Conversation(messages, compactionSummary: "OLD", coversToSequence: 3);
        var persistence = Substitute.For<INodeChatPersistenceService>();
        persistence.GetConversationAsync(ConversationId, Arg.Any<CancellationToken>()).Returns(conversation);
        var summarizer = Substitute.For<IConversationSummarizer>();
        var service = CreateService(persistence, summarizer);

        var result = await service.CompactAsync(ConversationId);

        AssertEx.Equal(ConversationCompactionOutcome.NothingToCompact, result.Outcome);
        AssertEx.Equal(0, result.MessagesFolded);
        await summarizer.DidNotReceive().SummarizeAsync(Arg.Any<ConversationSummarizerInput>(), Arg.Any<CancellationToken>());
        await persistence.DidNotReceive().SetCompactionSummaryAsync(Arg.Any<NodeChatSetCompactionSummaryRequest>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task CompactAsync_WhenSummaryExceedsMaxChars_TruncatesBeforePersisting()
    {
        var messages = CompletedMessages(count: 12);
        var conversation = Conversation(messages);
        var persistence = Substitute.For<INodeChatPersistenceService>();
        persistence.GetConversationAsync(ConversationId, Arg.Any<CancellationToken>()).Returns(conversation);
        persistence.SetCompactionSummaryAsync(Arg.Any<NodeChatSetCompactionSummaryRequest>(), Arg.Any<CancellationToken>()).Returns(NodeChatGuardedWriteOutcome.Written);
        var resolver = Substitute.For<ILocalDefaultChatModelResolver>();
        resolver.ResolveAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns("local-model");
        var summarizer = Substitute.For<IConversationSummarizer>();
        summarizer.SummarizeAsync(Arg.Any<ConversationSummarizerInput>(), Arg.Any<CancellationToken>()).Returns("this synopsis is way longer than the configured cap");
        var options = Options.Create(new ConversationCompactionOptions
        {
            MaxSummaryChars = 5
        });
        var service = new ConversationCompactionService(persistence,
            new NodeChatMutationGuard(persistence),
            summarizer,
            NothingToDistill(),
            resolver,
            CreateCapabilityResolver(supportsThinking: false),
            CreateWarmer(residentWindowTokens: null),
            CreateNodeSettingsStore(),
            options,
            StubNodeRuntimeSettings.Create().Build(),
            new HeuristicTokenEstimator(),
            TimeProvider.System,
            NullLogger<ConversationCompactionService>.Instance);

        var result = await service.CompactAsync(ConversationId);

        AssertEx.Equal(ConversationCompactionOutcome.Compacted, result.Outcome);
        AssertEx.Equal("this ", result.Summary);
        await persistence.Received(1).SetCompactionSummaryAsync(Arg.Is<NodeChatSetCompactionSummaryRequest>(request => request.Summary == "this "), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task CompactAsync_WhenRequestedModelProvided_PrefersItOverTheNodeDefault()
    {
        // The user's selected model is fed to the resolver as the preference; the resolver honors it when it is a local
        // chat model (here the fake echoes it back) so summarization runs on the user's own model.
        var messages = CompletedMessages(count: 12);
        var conversation = Conversation(messages);
        var persistence = Substitute.For<INodeChatPersistenceService>();
        persistence.GetConversationAsync(ConversationId, Arg.Any<CancellationToken>()).Returns(conversation);
        persistence.SetCompactionSummaryAsync(Arg.Any<NodeChatSetCompactionSummaryRequest>(), Arg.Any<CancellationToken>()).Returns(NodeChatGuardedWriteOutcome.Written);
        var resolver = Substitute.For<ILocalDefaultChatModelResolver>();
        resolver.ResolveAsync("user-model", Arg.Any<CancellationToken>()).Returns("user-model");
        var summarizer = Substitute.For<IConversationSummarizer>();
        summarizer.SummarizeAsync(Arg.Any<ConversationSummarizerInput>(), Arg.Any<CancellationToken>()).Returns("SYNOPSIS");
        var service = CreateService(persistence, summarizer, resolver);

        var result = await service.CompactAsync(ConversationId, "user-model");

        AssertEx.Equal(ConversationCompactionOutcome.Compacted, result.Outcome);
        await resolver.Received(1).ResolveAsync("user-model", Arg.Any<CancellationToken>());
        var capturedInput = (ConversationSummarizerInput)summarizer.ReceivedCalls().Single().GetArguments()[0]!;
        AssertEx.Equal("user-model", capturedInput.ModelName);
        AssertEx.Equal("user-model", result.ModelUsed);
        AssertEx.False(result.UsedFallbackModel, "The selected model was an installed local model, so no fallback occurred.");
    }

    /// <summary>The resolver words every stale id as the node default; a stale id the conversation chose is logged as the conversation's.</summary>
    [Test]
    public async Task CompactAsync_WhenTheConversationsModelIsStale_LogsItAsTheConversationsNotTheNodeDefault()
    {
        var persistence = Substitute.For<INodeChatPersistenceService>();
        persistence.GetConversationAsync(ConversationId, Arg.Any<CancellationToken>()).Returns(Conversation(CompletedMessages(count: 12)));
        var resolver = Substitute.For<ILocalDefaultChatModelResolver>();
        resolver.ResolveAsync("user-model", Arg.Any<CancellationToken>())
                .Returns<Task<string?>>(_ => throw new StaleModelReferenceException("the node default", "user-model", "rt:llamacpp/user-model"));
        var logger = new RecordingLogger<ConversationCompactionService>();
        var service = CreateService(persistence, Substitute.For<IConversationSummarizer>(), resolver, logger: logger);

        _ = await service.CompactAsync(ConversationId, "user-model");

        AssertEx.True(logger.HasEntry(LogLevel.Information,
                "'user-model' is not a model id this node can route. Re-select the model for this conversation. Installed as rt:llamacpp/user-model."),
            logger.AllText);
    }

    [Test]
    public async Task CompactAsync_WhenSelectedModelNotLocal_SummarizesLocallyAndFlagsFallback()
    {
        // The user selected a cloud/unknown model; the resolver does not honor it and returns a node-local model instead.
        // Compaction still runs (on-device) but the result flags the fallback so the UI can tell the user.
        var messages = CompletedMessages(count: 12);
        var conversation = Conversation(messages);
        var persistence = Substitute.For<INodeChatPersistenceService>();
        persistence.GetConversationAsync(ConversationId, Arg.Any<CancellationToken>()).Returns(conversation);
        persistence.SetCompactionSummaryAsync(Arg.Any<NodeChatSetCompactionSummaryRequest>(), Arg.Any<CancellationToken>()).Returns(NodeChatGuardedWriteOutcome.Written);
        var resolver = Substitute.For<ILocalDefaultChatModelResolver>();
        resolver.ResolveAsync("cloud-model", Arg.Any<CancellationToken>()).Returns("local-model");
        var summarizer = Substitute.For<IConversationSummarizer>();
        summarizer.SummarizeAsync(Arg.Any<ConversationSummarizerInput>(), Arg.Any<CancellationToken>()).Returns("SYNOPSIS");
        var service = CreateService(persistence, summarizer, resolver);

        var result = await service.CompactAsync(ConversationId, "cloud-model");

        AssertEx.Equal(ConversationCompactionOutcome.Compacted, result.Outcome);
        AssertEx.True(result.UsedFallbackModel, "A non-honored selection must flag a fallback.");
        AssertEx.Equal("local-model", result.ModelUsed);
        var capturedInput = (ConversationSummarizerInput)summarizer.ReceivedCalls().Single().GetArguments()[0]!;
        AssertEx.Equal("local-model", capturedInput.ModelName);
    }

    [Test]
    public async Task CompactAsync_WhenNoRequestedModel_FallsBackToTheNodeDefault()
    {
        var messages = CompletedMessages(count: 12);
        var conversation = Conversation(messages);
        var persistence = Substitute.For<INodeChatPersistenceService>();
        persistence.GetConversationAsync(ConversationId, Arg.Any<CancellationToken>()).Returns(conversation);
        persistence.SetCompactionSummaryAsync(Arg.Any<NodeChatSetCompactionSummaryRequest>(), Arg.Any<CancellationToken>()).Returns(NodeChatGuardedWriteOutcome.Written);
        var resolver = Substitute.For<ILocalDefaultChatModelResolver>();
        resolver.ResolveAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns("local-model");
        var summarizer = Substitute.For<IConversationSummarizer>();
        summarizer.SummarizeAsync(Arg.Any<ConversationSummarizerInput>(), Arg.Any<CancellationToken>()).Returns("SYNOPSIS");
        var service = CreateService(persistence, summarizer, resolver);

        await service.CompactAsync(ConversationId);

        // A blank request resolves against the node's persisted default (see CreateNodeSettingsStore).
        await resolver.Received(1).ResolveAsync("persisted-default", Arg.Any<CancellationToken>());
    }

    /// <summary>
    ///     Compaction folds in anchor space and stores the anchor (what send/regenerate splice against) as the covered
    ///     sequence: an EARLY turn's regenerated sibling sits PHYSICALLY past later turns, so raw order would keep it as
    ///     NEWEST.
    /// </summary>
    [Test]
    public async Task CompactAsync_WhenALateMintedSiblingOfAnEarlyTurnIsSelected_FoldsByLogicalOrderAndCoversTheAnchor()
    {
        var variantGroupId = Guid.NewGuid();
        var messages = CompletedMessages(count: 12);
        // Turn message-1 into a variant group and regenerate it: the sibling takes the next free sequence (12).
        messages[1] = messages[1] with
        {
            VariantGroupId = variantGroupId
        };
        var lateSibling = messages[1] with
        {
            MessageId = Guid.NewGuid(),
            Sequence = 12,
            Content = "sibling-answer",
            CreatedAtUtc = 12,
            UpdatedAtUtc = 12
        };
        messages.Add(lateSibling);

        var conversation = Conversation(messages) with
        {
            SelectedPath = new Dictionary<Guid, Guid>
            {
                [variantGroupId] = lateSibling.MessageId
            }
        };
        var persistence = Substitute.For<INodeChatPersistenceService>();
        persistence.GetConversationAsync(ConversationId, Arg.Any<CancellationToken>()).Returns(conversation);
        persistence.SetCompactionSummaryAsync(Arg.Any<NodeChatSetCompactionSummaryRequest>(), Arg.Any<CancellationToken>()).Returns(NodeChatGuardedWriteOutcome.Written);
        var resolver = Substitute.For<ILocalDefaultChatModelResolver>();
        resolver.ResolveAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns("local-model");
        var summarizer = Substitute.For<IConversationSummarizer>();
        summarizer.SummarizeAsync(Arg.Any<ConversationSummarizerInput>(), Arg.Any<CancellationToken>()).Returns("SYNOPSIS");
        var service = CreateService(persistence, summarizer, resolver);

        var result = await service.CompactAsync(ConversationId);

        AssertEx.Equal(ConversationCompactionOutcome.Compacted, result.Outcome);
        // The selected path has 12 entries and the keep window is 8, so the oldest 4 LOGICAL messages fold: the sibling
        // is the second-oldest turn, not the newest, and message-4 stays verbatim.
        AssertEx.Equal(expected: 4, result.MessagesFolded);
        AssertEx.Equal(expected: 3, result.CoversToSequence, "The covered sequence is the ANCHOR of the newest folded message, not a raw sequence.");
        await persistence.Received(1)
                         .SetCompactionSummaryAsync(Arg.Is<NodeChatSetCompactionSummaryRequest>(request => request.CoversToSequence == 3), Arg.Any<CancellationToken>());

        var capturedInput = (ConversationSummarizerInput)summarizer.ReceivedCalls().Single().GetArguments()[0]!;
        var foldedContents = capturedInput.Messages.Select(message => message.Content).ToArray();
        AssertEx.Equal(expected: 4, foldedContents.Length);
        AssertEx.Equal("message-0", foldedContents[0]);
        AssertEx.Equal("sibling-answer", foldedContents[1], "The late-minted sibling belongs to the SECOND turn and must fold there.");
        AssertEx.Equal("message-2", foldedContents[2]);
        AssertEx.Equal("message-3", foldedContents[3]);
    }

    [Test]
    public async Task CompactAsync_WhenAKeepWindowIsPassed_FoldsDownToItInsteadOfTheConfiguredWindow()
    {
        // The work-session step boundary passes 2: a session's state block is rebuilt from the database every step, so
        // only the previous exchange is worth keeping verbatim. The configured 8 would leave four whole steps unfolded.
        var messages = CompletedMessages(count: 12);
        var conversation = Conversation(messages);
        var persistence = Substitute.For<INodeChatPersistenceService>();
        persistence.GetConversationAsync(ConversationId, Arg.Any<CancellationToken>()).Returns(conversation);
        persistence.SetCompactionSummaryAsync(Arg.Any<NodeChatSetCompactionSummaryRequest>(), Arg.Any<CancellationToken>()).Returns(NodeChatGuardedWriteOutcome.Written);
        var resolver = Substitute.For<ILocalDefaultChatModelResolver>();
        resolver.ResolveAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns("local-model");
        var summarizer = Substitute.For<IConversationSummarizer>();
        summarizer.SummarizeAsync(Arg.Any<ConversationSummarizerInput>(), Arg.Any<CancellationToken>()).Returns("SYNOPSIS");
        var service = CreateService(persistence, summarizer, resolver);

        var result = await service.CompactAsync(ConversationId, requestedModel: null, recentMessagesToKeepVerbatim: 2);

        AssertEx.Equal(ConversationCompactionOutcome.Compacted, result.Outcome);
        AssertEx.Equal(expected: 10, result.MessagesFolded, "A keep window of 2 leaves only the last exchange verbatim.");
        AssertEx.Equal(expected: 9, result.CoversToSequence);
    }

    [Test]
    public async Task CompactAsync_WhenTheUsableContextIsKnown_KeepsOnlyWhatFitsTheVerbatimFraction()
    {
        // Twelve ~100-token messages; the verbatim share of the usable window holds three of them, below the configured eight.
        var summarizer = SynopsisSummarizer();
        var service = ServiceOverUniformMessages(summarizer);
        var perMessage = UniformMessageTokens();
        var usable = (int)Math.Ceiling(((3 * perMessage) + 1) / new ConversationCompactionOptions().RecentVerbatimFraction);

        var result = await service.CompactAsync(ConversationId, requestedModel: null, recentMessagesToKeepVerbatim: null,
            verbatimBudget: new ConversationVerbatimBudget
            {
                UsableContextTokens = usable
            });

        AssertEx.Equal(ConversationCompactionOutcome.Compacted, result.Outcome);
        AssertEx.Equal(expected: 3, result.MessagesKeptVerbatim);
        AssertEx.Equal(expected: 9, result.MessagesFolded);
        AssertEx.Equal(3 * perMessage, result.KeptVerbatimTokens);
        await summarizer.Received(1).SummarizeAsync(Arg.Is<ConversationSummarizerInput>(input => input.Messages.Count == 9), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task CompactAsync_WhenTheNewestTwoAloneExceedTheVerbatimShare_StillKeepsTheLastExchange()
    {
        var service = ServiceOverUniformMessages(SynopsisSummarizer());

        var result = await service.CompactAsync(ConversationId, requestedModel: null, recentMessagesToKeepVerbatim: null,
            verbatimBudget: new ConversationVerbatimBudget
            {
                UsableContextTokens = 1
            });

        AssertEx.Equal(expected: 2, result.MessagesKeptVerbatim);
        AssertEx.Equal(expected: 10, result.MessagesFolded);
    }

    [Test]
    public async Task CompactAsync_WhenTheUsableContextIsUnknown_KeepsTheConfiguredCount()
    {
        var service = ServiceOverUniformMessages(SynopsisSummarizer());

        var result = await service.CompactAsync(ConversationId, requestedModel: null, recentMessagesToKeepVerbatim: null);

        AssertEx.Equal(expected: 8, result.MessagesKeptVerbatim);
        AssertEx.Equal(expected: 4, result.MessagesFolded);
        AssertEx.Null(result.KeptVerbatimTokens);
    }

    [Test]
    public async Task CompactAsync_WhenAKeepWindowBelowTheFloorIsPassed_StillKeepsTheLastExchange()
    {
        var messages = CompletedMessages(count: 12);
        var conversation = Conversation(messages);
        var persistence = Substitute.For<INodeChatPersistenceService>();
        persistence.GetConversationAsync(ConversationId, Arg.Any<CancellationToken>()).Returns(conversation);
        persistence.SetCompactionSummaryAsync(Arg.Any<NodeChatSetCompactionSummaryRequest>(), Arg.Any<CancellationToken>()).Returns(NodeChatGuardedWriteOutcome.Written);
        var resolver = Substitute.For<ILocalDefaultChatModelResolver>();
        resolver.ResolveAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns("local-model");
        var summarizer = Substitute.For<IConversationSummarizer>();
        summarizer.SummarizeAsync(Arg.Any<ConversationSummarizerInput>(), Arg.Any<CancellationToken>()).Returns("SYNOPSIS");
        var service = CreateService(persistence, summarizer, resolver);

        var result = await service.CompactAsync(ConversationId, requestedModel: null, recentMessagesToKeepVerbatim: 0);

        AssertEx.Equal(expected: 10, result.MessagesFolded, "The floor of 2 applies to the override exactly as it does to the configured value.");
    }

    [Test]
    public async Task CompactAsync_WhenNoKeepWindowIsPassed_LeavesTheOrdinaryChatPathOnTheConfiguredWindow()
    {
        // The three-argument member the chat compaction endpoint calls must keep behaving as it did: the default
        // interface implementation forwards a null override, and null means "the configured window".
        var messages = CompletedMessages(count: 12);
        var conversation = Conversation(messages);
        var persistence = Substitute.For<INodeChatPersistenceService>();
        persistence.GetConversationAsync(ConversationId, Arg.Any<CancellationToken>()).Returns(conversation);
        persistence.SetCompactionSummaryAsync(Arg.Any<NodeChatSetCompactionSummaryRequest>(), Arg.Any<CancellationToken>()).Returns(NodeChatGuardedWriteOutcome.Written);
        var resolver = Substitute.For<ILocalDefaultChatModelResolver>();
        resolver.ResolveAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns("local-model");
        var summarizer = Substitute.For<IConversationSummarizer>();
        summarizer.SummarizeAsync(Arg.Any<ConversationSummarizerInput>(), Arg.Any<CancellationToken>()).Returns("SYNOPSIS");
        IConversationCompactionService service = CreateService(persistence, summarizer, resolver);

        var result = await service.CompactAsync(ConversationId, "local-model", CancellationToken.None);

        AssertEx.Equal(expected: 4, result.MessagesFolded, "The configured keep window of 8 is unchanged for an ordinary chat.");
        AssertEx.Equal(expected: 3, result.CoversToSequence);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task CompactAsync_WhenTheModelSupportsThinking_PassesTheCapabilityToTheSummarizer(bool supportsThinking)
    {
        // The summarizer is a singleton and the capability resolver is scoped, so the capability has to be resolved HERE
        // and ride down on the input record. Resolved against the model the fold will actually run on, not the request.
        var messages = CompletedMessages(count: 12);
        var conversation = Conversation(messages);
        var persistence = Substitute.For<INodeChatPersistenceService>();
        persistence.GetConversationAsync(ConversationId, Arg.Any<CancellationToken>()).Returns(conversation);
        persistence.SetCompactionSummaryAsync(Arg.Any<NodeChatSetCompactionSummaryRequest>(), Arg.Any<CancellationToken>()).Returns(NodeChatGuardedWriteOutcome.Written);
        var resolver = Substitute.For<ILocalDefaultChatModelResolver>();
        resolver.ResolveAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns("local-model");
        var summarizer = Substitute.For<IConversationSummarizer>();
        summarizer.SummarizeAsync(Arg.Any<ConversationSummarizerInput>(), Arg.Any<CancellationToken>()).Returns("SYNOPSIS");
        var capabilityResolver = CreateCapabilityResolver(supportsThinking);
        var service = CreateService(persistence, summarizer, resolver, capabilityResolver);

        var result = await service.CompactAsync(ConversationId);

        AssertEx.Equal(ConversationCompactionOutcome.Compacted, result.Outcome);
        await capabilityResolver.Received(1).ResolveAsync("local-model", Arg.Any<CancellationToken>());
        await summarizer.Received(1)
                        .SummarizeAsync(Arg.Is<ConversationSummarizerInput>(input => input.SupportsThinking == supportsThinking), Arg.Any<CancellationToken>());
    }

    [Test]
    [Arguments(8192)]
    [Arguments(null)]
    public async Task CompactAsync_PassesTheFoldModelsResidentWindowToTheSummarizer(int? residentWindowTokens)
    {
        // The summarizer sizes its fold batches from this window; null (no resident llama.cpp server) keeps the ceiling.
        var conversation = Conversation(CompletedMessages(count: 12));
        var persistence = Substitute.For<INodeChatPersistenceService>();
        persistence.GetConversationAsync(ConversationId, Arg.Any<CancellationToken>()).Returns(conversation);
        persistence.SetCompactionSummaryAsync(Arg.Any<NodeChatSetCompactionSummaryRequest>(), Arg.Any<CancellationToken>()).Returns(NodeChatGuardedWriteOutcome.Written);
        var resolver = Substitute.For<ILocalDefaultChatModelResolver>();
        // Only a llama.cpp routing id has a launched window to read; the resolver returns routing ids.
        resolver.ResolveAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns("rt:llamacpp/local-model");
        var summarizer = Substitute.For<IConversationSummarizer>();
        summarizer.SummarizeAsync(Arg.Any<ConversationSummarizerInput>(), Arg.Any<CancellationToken>()).Returns("SYNOPSIS");
        var service = CreateService(persistence, summarizer, resolver, warmer: CreateWarmer(residentWindowTokens));

        var result = await service.CompactAsync(ConversationId);

        AssertEx.Equal(ConversationCompactionOutcome.Compacted, result.Outcome);
        await summarizer.Received(1)
                        .SummarizeAsync(Arg.Is<ConversationSummarizerInput>(input => input.ModelName == "rt:llamacpp/local-model" && input.EffectiveContextTokens == residentWindowTokens),
                            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task CompactAsync_WhenTheSummaryEndsOnASurrogatePair_TruncatesWithoutSplittingIt()
    {
        // The clamp is reachable through any IConversationSummarizer implementation, so it must be rune-safe on its own
        // rather than trusting the summarizer's backstop.
        const int summaryCap = 300;
        var messages = CompletedMessages(count: 12);
        var conversation = Conversation(messages);
        var persistence = Substitute.For<INodeChatPersistenceService>();
        persistence.GetConversationAsync(ConversationId, Arg.Any<CancellationToken>()).Returns(conversation);
        persistence.SetCompactionSummaryAsync(Arg.Any<NodeChatSetCompactionSummaryRequest>(), Arg.Any<CancellationToken>()).Returns(NodeChatGuardedWriteOutcome.Written);
        var resolver = Substitute.For<ILocalDefaultChatModelResolver>();
        resolver.ResolveAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns("local-model");

        // The cut lands INSIDE the astral emoji at index 300: 299 ASCII characters, then a surrogate pair.
        var oversized = new string('a', summaryCap - 1) + "\U0001F600" + new string('b', 40);
        var summarizer = Substitute.For<IConversationSummarizer>();
        summarizer.SummarizeAsync(Arg.Any<ConversationSummarizerInput>(), Arg.Any<CancellationToken>()).Returns(oversized);
        var options = Options.Create(new ConversationCompactionOptions
        {
            MaxSummaryChars = summaryCap
        });
        var service = new ConversationCompactionService(persistence,
            new NodeChatMutationGuard(persistence),
            summarizer,
            NothingToDistill(),
            resolver,
            CreateCapabilityResolver(supportsThinking: false),
            CreateWarmer(residentWindowTokens: null),
            CreateNodeSettingsStore(),
            options,
            StubNodeRuntimeSettings.Create().Build(),
            new HeuristicTokenEstimator(),
            TimeProvider.System,
            NullLogger<ConversationCompactionService>.Instance);

        var result = await service.CompactAsync(ConversationId);

        AssertEx.Equal(ConversationCompactionOutcome.Compacted, result.Outcome);
        var persisted = AssertEx.NotNull(result.Summary);
        AssertEx.True(persisted.Length <= summaryCap, "The clamp must never exceed the configured synopsis cap.");
        AssertEx.False(char.IsHighSurrogate(persisted[^1]), "The clamp must not leave a dangling high surrogate.");
        AssertEx.False(char.IsLowSurrogate(persisted[^1]), "The clamp must not leave a dangling low surrogate.");
        AssertEx.Equal(new string('a', summaryCap - 1), persisted, "The cut must step back to the last complete scalar value.");
        await persistence.Received(1)
                         .SetCompactionSummaryAsync(Arg.Is<NodeChatSetCompactionSummaryRequest>(request => request.Summary == persisted), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task CompactAsync_WhenTheOverallBudgetExpires_CancelsResolutionAndKeepsThePreviousSummary()
    {
        var time = new ManualTimeProvider();
        var conversation = Conversation(CompletedMessages(12), compactionSummary: "previous summary", coversToSequence: 1);
        var persistence = Substitute.For<INodeChatPersistenceService>();
        persistence.GetConversationAsync(ConversationId, Arg.Any<CancellationToken>()).Returns(conversation);
        var resolver = Substitute.For<ILocalDefaultChatModelResolver>();
        resolver.ResolveAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            time.Advance(TimeSpan.FromSeconds(4));
            return "local-model";
        });
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var summarizer = Substitute.For<IConversationSummarizer>();
        summarizer.SummarizeAsync(Arg.Any<ConversationSummarizerInput>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, call.Arg<CancellationToken>());
            return (string?)"unreachable summary";
        });
        var settings = CreateNodeSettingsStore();
        settings.LoadAsync(Arg.Any<CancellationToken>()).Returns(new StoredNodeSettings
        {
            MaxMessageRequestTimeoutSeconds = 5
        });
        var service = CreateService(persistence, summarizer, resolver, timeProvider: time, nodeSettingsStore: settings);

        var pending = service.CompactAsync(ConversationId);
        await started.Task.WaitAsync(TestBudgets.Contended);
        time.Advance(TimeSpan.FromSeconds(1));
        var result = await pending.WaitAsync(TestBudgets.Contended);

        AssertEx.Equal(ConversationCompactionOutcome.TimedOut, result.Outcome);
        AssertEx.Equal("previous summary", conversation.CompactionSummary);
        AssertEx.Equal(1, conversation.CompactionSummaryCoversToSequence);
        await persistence.DidNotReceive().SetCompactionSummaryAsync(Arg.Any<NodeChatSetCompactionSummaryRequest>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task CompactAsync_WhenCallerCancels_PropagatesCancellationWithoutPersisting()
    {
        var persistence = Substitute.For<INodeChatPersistenceService>();
        persistence.GetConversationAsync(ConversationId, Arg.Any<CancellationToken>()).Returns(Conversation(CompletedMessages(12)));
        var resolver = Substitute.For<ILocalDefaultChatModelResolver>();
        resolver.ResolveAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns("local-model");
        using var caller = new CancellationTokenSource();
        var summarizer = Substitute.For<IConversationSummarizer>();
        summarizer.SummarizeAsync(Arg.Any<ConversationSummarizerInput>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            await caller.CancelAsync();
            call.Arg<CancellationToken>().ThrowIfCancellationRequested();
            return (string?)"unreachable summary";
        });
        var service = CreateService(persistence, summarizer, resolver);

        await AssertEx.ThrowsAsync<OperationCanceledException>(() => service.CompactAsync(ConversationId, cancellationToken: caller.Token));
        await persistence.DidNotReceive().SetCompactionSummaryAsync(Arg.Any<NodeChatSetCompactionSummaryRequest>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task CompactAsync_WhenSummaryArrivesAfterTheDeadline_DoesNotAdvanceCoverage()
    {
        var time = new ManualTimeProvider();
        var persistence = Substitute.For<INodeChatPersistenceService>();
        persistence.GetConversationAsync(ConversationId, Arg.Any<CancellationToken>()).Returns(Conversation(CompletedMessages(12)));
        var resolver = Substitute.For<ILocalDefaultChatModelResolver>();
        resolver.ResolveAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns("local-model");
        var summarizer = Substitute.For<IConversationSummarizer>();
        summarizer.SummarizeAsync(Arg.Any<ConversationSummarizerInput>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            time.Advance(TimeSpan.FromSeconds(StoredNodeSettings.DefaultMaxMessageRequestTimeoutSeconds));
            return "late summary";
        });
        var service = CreateService(persistence, summarizer, resolver, timeProvider: time);

        var result = await service.CompactAsync(ConversationId);

        AssertEx.Equal(ConversationCompactionOutcome.TimedOut, result.Outcome);
        await persistence.DidNotReceive().SetCompactionSummaryAsync(Arg.Any<NodeChatSetCompactionSummaryRequest>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task CompactAsync_WhenDeadlineExpiresDuringTheCommittedWrite_StillReportsCompacted()
    {
        var time = new ManualTimeProvider();
        var persistence = Substitute.For<INodeChatPersistenceService>();
        persistence.GetConversationAsync(ConversationId, Arg.Any<CancellationToken>()).Returns(Conversation(CompletedMessages(12)));
        persistence.SetCompactionSummaryAsync(Arg.Any<NodeChatSetCompactionSummaryRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            time.Advance(TimeSpan.FromSeconds(StoredNodeSettings.DefaultMaxMessageRequestTimeoutSeconds));
            call.Arg<CancellationToken>().ThrowIfCancellationRequested();
            return NodeChatGuardedWriteOutcome.Written;
        });
        var resolver = Substitute.For<ILocalDefaultChatModelResolver>();
        resolver.ResolveAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns("local-model");
        var summarizer = Substitute.For<IConversationSummarizer>();
        summarizer.SummarizeAsync(Arg.Any<ConversationSummarizerInput>(), Arg.Any<CancellationToken>()).Returns("new summary");
        var service = CreateService(persistence, summarizer, resolver, timeProvider: time);

        var result = await service.CompactAsync(ConversationId);

        AssertEx.Equal(ConversationCompactionOutcome.Compacted, result.Outcome);
        await persistence.Received(1).SetCompactionSummaryAsync(Arg.Is<NodeChatSetCompactionSummaryRequest>(request => request.Summary == "new summary"), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task CompactAsync_WhenTheConversationIsDeletedDuringTheFold_ReportsConversationNotFound()
    {
        var persistence = Substitute.For<INodeChatPersistenceService>();
        persistence.GetConversationAsync(ConversationId, Arg.Any<CancellationToken>()).Returns(Conversation(CompletedMessages(12)));
        persistence.SetCompactionSummaryAsync(Arg.Any<NodeChatSetCompactionSummaryRequest>(), Arg.Any<CancellationToken>()).Returns(NodeChatGuardedWriteOutcome.ConversationNotFound);
        var resolver = Substitute.For<ILocalDefaultChatModelResolver>();
        resolver.ResolveAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns("local-model");
        var summarizer = Substitute.For<IConversationSummarizer>();
        summarizer.SummarizeAsync(Arg.Any<ConversationSummarizerInput>(), Arg.Any<CancellationToken>()).Returns("ORPHANED SYNOPSIS");
        var service = CreateService(persistence, summarizer, resolver);

        var result = await service.CompactAsync(ConversationId);

        AssertEx.Equal(ConversationCompactionOutcome.ConversationNotFound, result.Outcome, "a purge mid-fold is not a path change.");
        AssertEx.Null(result.Summary);
    }

    [Test]
    public async Task CompactAsync_WhenAPathChangeRestampsTheRowDuringTheFold_ReportsSupersededAndDiscardsTheSynopsis()
    {
        var persistence = Substitute.For<INodeChatPersistenceService>();
        persistence.GetConversationAsync(ConversationId, Arg.Any<CancellationToken>())
                   .Returns(Conversation(CompletedMessages(12)) with
                   {
                       CompactionSummaryUpdatedAtUtc = 40
                   });
        // The store rejects the compare-and-set: a path change restamped compaction_summary_updated_at_utc meanwhile.
        persistence.SetCompactionSummaryAsync(Arg.Any<NodeChatSetCompactionSummaryRequest>(), Arg.Any<CancellationToken>()).Returns(NodeChatGuardedWriteOutcome.Superseded);
        var resolver = Substitute.For<ILocalDefaultChatModelResolver>();
        resolver.ResolveAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns("local-model");
        var summarizer = Substitute.For<IConversationSummarizer>();
        summarizer.SummarizeAsync(Arg.Any<ConversationSummarizerInput>(), Arg.Any<CancellationToken>()).Returns("OLD PATH SYNOPSIS");
        var service = CreateService(persistence, summarizer, resolver);

        var result = await service.CompactAsync(ConversationId);

        AssertEx.Equal(ConversationCompactionOutcome.Superseded, result.Outcome);
        AssertEx.Null(result.Summary, "A superseded fold reports no synopsis, so a checkpoint keeps its previous one.");
        AssertEx.Null(result.CoversToSequence);
        await persistence.Received(1)
                         .SetCompactionSummaryAsync(Arg.Is<NodeChatSetCompactionSummaryRequest>(request => request.GuardUnchanged && request.ExpectedUpdatedAtUtc == 40),
                             Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task CompactAsync_DistilsUpToTheCutoffFirstAndHandsTheLiveStateToTheSummarizer()
    {
        var conversation = Conversation(CompletedMessages(count: 12));
        var persistence = Substitute.For<INodeChatPersistenceService>();
        persistence.GetConversationAsync(ConversationId, Arg.Any<CancellationToken>()).Returns(conversation);
        persistence.SetCompactionSummaryAsync(Arg.Any<NodeChatSetCompactionSummaryRequest>(), Arg.Any<CancellationToken>()).Returns(NodeChatGuardedWriteOutcome.Written);
        var resolver = Substitute.For<ILocalDefaultChatModelResolver>();
        resolver.ResolveAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns("local-model");
        var summarizer = Substitute.For<IConversationSummarizer>();
        summarizer.SummarizeAsync(Arg.Any<ConversationSummarizerInput>(), Arg.Any<CancellationToken>()).Returns("SYNOPSIS");
        var distillation = Distillation(new ConversationStateDistillationOutcome
        {
            Status = ConversationStateDistillationStatus.Distilled,
            Calls = 1,
            CoversToSequence = 3,
            Document = new ConversationStateDocument
            {
                Entries =
                [
                    new ConversationStateEntry
                    {
                        Id = "e1",
                        Category = ConversationStateCategory.Decision,
                        Value = "use SQLite",
                        SourceSequences = [1],
                        CreatedAtSequence = 1
                    }
                ]
            }
        });
        var service = CreateService(persistence, summarizer, resolver, distillation: distillation);

        var result = await service.CompactAsync(ConversationId);

        AssertEx.Equal(ConversationCompactionOutcome.Compacted, result.Outcome);
        Received.InOrder(() =>
        {
            _ = distillation.DistillPendingAsync(ConversationId, null, 3, ModelResidencyIntent.Interactive, Arg.Any<CancellationToken>());
            _ = summarizer.SummarizeAsync(Arg.Any<ConversationSummarizerInput>(), Arg.Any<CancellationToken>());
        });
        var input = (ConversationSummarizerInput)summarizer.ReceivedCalls().Single().GetArguments()[0]!;
        AssertEx.Contains(input.AlreadyCaptured ?? string.Empty, "[e1] use SQLite");
    }

    [Test]
    [Arguments(ConversationStateDistillationStatus.DistillerReturnedNothing, null)]
    [Arguments(ConversationStateDistillationStatus.TimedOut, null)]
    [Arguments(ConversationStateDistillationStatus.Superseded, 1)]
    [Arguments(ConversationStateDistillationStatus.Distilled, 1)]
    public async Task CompactAsync_WhenTheStateDoesNotReachTheCutoff_FoldsNothingAndMovesNoWatermark(ConversationStateDistillationStatus status, int? coversTo)
    {
        var conversation = Conversation(CompletedMessages(count: 12));
        var persistence = Substitute.For<INodeChatPersistenceService>();
        persistence.GetConversationAsync(ConversationId, Arg.Any<CancellationToken>()).Returns(conversation);
        var resolver = Substitute.For<ILocalDefaultChatModelResolver>();
        resolver.ResolveAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns("local-model");
        var summarizer = Substitute.For<IConversationSummarizer>();
        var distillation = Distillation(new ConversationStateDistillationOutcome
        {
            Status = status,
            CoversToSequence = coversTo
        });
        var service = CreateService(persistence, summarizer, resolver, distillation: distillation);

        var result = await service.CompactAsync(ConversationId);

        AssertEx.Equal(ConversationCompactionOutcome.DistillerReturnedNothing, result.Outcome);
        await summarizer.DidNotReceiveWithAnyArgs().SummarizeAsync(default!, default);
        await persistence.DidNotReceiveWithAnyArgs().SetCompactionSummaryAsync(default!, default);
        await persistence.DidNotReceiveWithAnyArgs().SetConversationStateAsync(default!, default);
    }

    // This class's own distillation substitute: the real service needs a model-backed distiller, and only how compaction
    // reads the returned status is under test.
    [Test]
    public async Task CompactAsync_WhenDistillationFindsTheConversationGone_ReportsConversationNotFoundAndNeverSummarizes()
    {
        var persistence = Substitute.For<INodeChatPersistenceService>();
        persistence.GetConversationAsync(ConversationId, Arg.Any<CancellationToken>()).Returns(Conversation(CompletedMessages(count: 12)));
        var resolver = Substitute.For<ILocalDefaultChatModelResolver>();
        resolver.ResolveAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns("local-model");
        var summarizer = Substitute.For<IConversationSummarizer>();
        var distillation = Distillation(new ConversationStateDistillationOutcome
        {
            Status = ConversationStateDistillationStatus.ConversationNotFound
        });
        var service = CreateService(persistence, summarizer, resolver, distillation: distillation);

        var result = await service.CompactAsync(ConversationId);

        AssertEx.Equal(ConversationCompactionOutcome.ConversationNotFound, result.Outcome, "a purge while distilling leaves nothing to fold into.");
        await summarizer.DidNotReceiveWithAnyArgs().SummarizeAsync(default!, default);
        await persistence.DidNotReceiveWithAnyArgs().SetCompactionSummaryAsync(default!, default);
    }

    [Test]
    public async Task CompactAsync_WhenDistillIsFalse_NeverCallsTheDistillerAndSendsNoCapturedState()
    {
        var conversation = Conversation(CompletedMessages(count: 12));
        var persistence = Substitute.For<INodeChatPersistenceService>();
        persistence.GetConversationAsync(ConversationId, Arg.Any<CancellationToken>()).Returns(conversation);
        persistence.SetCompactionSummaryAsync(Arg.Any<NodeChatSetCompactionSummaryRequest>(), Arg.Any<CancellationToken>()).Returns(NodeChatGuardedWriteOutcome.Written);
        var resolver = Substitute.For<ILocalDefaultChatModelResolver>();
        resolver.ResolveAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns("local-model");
        var summarizer = Substitute.For<IConversationSummarizer>();
        summarizer.SummarizeAsync(Arg.Any<ConversationSummarizerInput>(), Arg.Any<CancellationToken>()).Returns("SYNOPSIS");
        var distillation = NothingToDistill();
        var service = CreateService(persistence, summarizer, resolver, distillation: distillation);

        var result = await service.CompactAsync(ConversationId, requestedModel: null, recentMessagesToKeepVerbatim: null, distill: false);

        AssertEx.Equal(ConversationCompactionOutcome.Compacted, result.Outcome);
        await distillation.DidNotReceiveWithAnyArgs().DistillPendingAsync(Guid.Empty, default, default, default);
        var input = (ConversationSummarizerInput)summarizer.ReceivedCalls().Single().GetArguments()[0]!;
        AssertEx.Null(input.AlreadyCaptured);
    }

    [Test]
    public async Task CompactAsync_PassesTheResidencyIntentToTheDistillerAndTheSummarizer()
    {
        var conversation = Conversation(CompletedMessages(count: 12));
        var persistence = Substitute.For<INodeChatPersistenceService>();
        persistence.GetConversationAsync(ConversationId, Arg.Any<CancellationToken>()).Returns(conversation);
        persistence.SetCompactionSummaryAsync(Arg.Any<NodeChatSetCompactionSummaryRequest>(), Arg.Any<CancellationToken>()).Returns(NodeChatGuardedWriteOutcome.Written);
        var resolver = Substitute.For<ILocalDefaultChatModelResolver>();
        resolver.ResolveAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns("local-model");
        var summarizer = Substitute.For<IConversationSummarizer>();
        summarizer.SummarizeAsync(Arg.Any<ConversationSummarizerInput>(), Arg.Any<CancellationToken>()).Returns("SYNOPSIS");
        var distillation = NothingToDistill();
        var service = CreateService(persistence, summarizer, resolver, distillation: distillation);

        await service.CompactAsync(ConversationId, requestedModel: null, recentMessagesToKeepVerbatim: null, residencyIntent: ModelResidencyIntent.Background);

        await distillation.Received(1).DistillPendingAsync(ConversationId, null, Arg.Any<int?>(), ModelResidencyIntent.Background, Arg.Any<CancellationToken>());
        var input = (ConversationSummarizerInput)summarizer.ReceivedCalls().Single().GetArguments()[0]!;
        AssertEx.Equal(ModelResidencyIntent.Background, input.ResidencyIntent);
    }

    private static ConversationCompactionService CreateService(INodeChatPersistenceService persistence,
        IConversationSummarizer summarizer,
        ILocalDefaultChatModelResolver? resolver = null,
        IModelCapabilityResolver? capabilityResolver = null,
        TimeProvider? timeProvider = null,
        INodeSettingsStore? nodeSettingsStore = null,
        LocalRuntimeWarmer? warmer = null,
        IConversationStateDistillationService? distillation = null,
        ILogger<ConversationCompactionService>? logger = null,
        ILlamaServerProcessSupervisor? supervisor = null)
    {
        resolver ??= Substitute.For<ILocalDefaultChatModelResolver>();
        return new ConversationCompactionService(persistence,
            new NodeChatMutationGuard(persistence),
            summarizer,
            distillation ?? NothingToDistill(),
            resolver,
            capabilityResolver ?? CreateCapabilityResolver(supportsThinking: false),
            warmer ?? CreateWarmer(residentWindowTokens: null),
            nodeSettingsStore ?? CreateNodeSettingsStore(),
            Options.Create(new ConversationCompactionOptions()),
            StubNodeRuntimeSettings.Create().Build(),
            new HeuristicTokenEstimator(),
            timeProvider ?? TimeProvider.System,
            logger ?? NullLogger<ConversationCompactionService>.Instance, supervisor);
    }

    private static IConversationStateDistillationService NothingToDistill() =>
        Distillation(new ConversationStateDistillationOutcome
        {
            Status = ConversationStateDistillationStatus.NothingToDistill
        });

    private static IConversationStateDistillationService Distillation(ConversationStateDistillationOutcome outcome)
    {
        var distillation = Substitute.For<IConversationStateDistillationService>();
        distillation.DistillPendingAsync(Arg.Any<Guid>(), Arg.Any<string?>(), Arg.Any<int?>(), Arg.Any<ModelResidencyIntent>(), Arg.Any<CancellationToken>()).Returns(outcome);
        return distillation;
    }

    // The real warmer over a substituted provider: a resident llama.cpp server reporting the given window, or (null) one
    // reporting none, which keeps the summarizer's default.
    private static LocalRuntimeWarmer CreateWarmer(int? residentWindowTokens)
    {
        var provider = Substitute.For<ILocalModelProvider>();
        provider.ProviderName.Returns(EngineRuntimeModelProvider.Name);
        provider.GetRuntimeInfoAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(new LocalModelRuntimeInfo
                {
                    EffectiveContextTokens = residentWindowTokens ?? 0
                });
        var providerResolver = Substitute.For<ILocalModelProviderResolver>();
        providerResolver.ResolveProviderForModelAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(provider);
        var cloudFactory = Substitute.For<IActiveCloudChatClientFactory>();
        return new LocalRuntimeWarmer(providerResolver, FakeInferenceRuntime.Registry(), cloudFactory, new FakeModelTrustResolver(), Substitute.For<ICloudModelResolver>(),
            NullLogger<LocalRuntimeWarmer>.Instance, TimeProvider.System,
            new GpuWorkGate(), NoOpGpuIdleHolderPreemption.Instance);
    }

    private static IModelCapabilityResolver CreateCapabilityResolver(bool supportsThinking)
    {
        var capabilityResolver = Substitute.For<IModelCapabilityResolver>();
        capabilityResolver.ResolveAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>())
                          .Returns(new ModelCapabilitySnapshot(supportsThinking, SupportsTools: false, IsCloud: false));
        return capabilityResolver;
    }

    private static INodeSettingsStore CreateNodeSettingsStore()
    {
        var store = Substitute.For<INodeSettingsStore>();
        store.LoadAsync(Arg.Any<CancellationToken>())
             .Returns(new StoredNodeSettings
             {
                 DefaultModelName = "persisted-default"
             });
        return store;
    }

    private static NodeChatConversationDto Conversation(IReadOnlyList<NodeChatPersistedMessageDto> messages, string? compactionSummary = null, int? coversToSequence = null) =>
        new()
        {
            ConversationId = ConversationId,
            Title = null,
            UserId = null,
            CreatedAtUtc = 0,
            LastSeenUtc = 0,
            Purged = false,
            Messages = messages,
            CompactionSummary = compactionSummary,
            CompactionSummaryCoversToSequence = coversToSequence
        };

    private const int UniformMessageChars = 400;

    private static int UniformMessageTokens()
    {
        var estimator = new HeuristicTokenEstimator();
        return Math.Max(estimator.EstimateTokens(new ChatMessage(ChatRole.User, new string('x', UniformMessageChars)), (string?)null),
            estimator.EstimateTokens(new ChatMessage(ChatRole.Assistant, new string('x', UniformMessageChars)), (string?)null));
    }

    // Twelve completed messages of equal length, so the token-aware keep window is a whole number of messages.
    private static ConversationCompactionService ServiceOverUniformMessages(IConversationSummarizer summarizer)
    {
        var messages = CompletedMessages(count: 12).Select(static message => message with
        {
            Content = new string('x', UniformMessageChars)
        }).ToList();
        var conversation = Conversation(messages);
        var persistence = Substitute.For<INodeChatPersistenceService>();
        persistence.GetConversationAsync(ConversationId, Arg.Any<CancellationToken>()).Returns(conversation);
        persistence.SetCompactionSummaryAsync(Arg.Any<NodeChatSetCompactionSummaryRequest>(), Arg.Any<CancellationToken>()).Returns(NodeChatGuardedWriteOutcome.Written);
        var resolver = Substitute.For<ILocalDefaultChatModelResolver>();
        resolver.ResolveAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns("local-model");
        return CreateService(persistence, summarizer, resolver);
    }

    private static IConversationSummarizer SynopsisSummarizer()
    {
        var summarizer = Substitute.For<IConversationSummarizer>();
        summarizer.SummarizeAsync(Arg.Any<ConversationSummarizerInput>(), Arg.Any<CancellationToken>()).Returns("SYNOPSIS");
        return summarizer;
    }

    private static List<NodeChatPersistedMessageDto> CompletedMessages(int count)
    {
        var messages = new List<NodeChatPersistedMessageDto>(count);
        for (var sequence = 0; sequence < count; sequence++)
        {
            var role = sequence % 2 == 0 ? "user" : "assistant";
            messages.Add(new NodeChatPersistedMessageDto
            {
                MessageId = Guid.NewGuid(),
                ConversationId = ConversationId,
                RequestId = null,
                Sequence = sequence,
                Role = role,
                Content = $"message-{sequence}",
                Reasoning = null,
                Status = NodeChatMessageStatusValues.Completed,
                CreatedAtUtc = sequence,
                UpdatedAtUtc = sequence,
                Model = null,
                Error = null,
                MetadataJson = null
            });
        }

        return messages;
    }
}
