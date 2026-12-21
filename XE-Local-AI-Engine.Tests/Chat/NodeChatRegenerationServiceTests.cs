namespace XE_Local_AI_Engine.Tests.Chat;

using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using XE_Local_AI_Engine.AI.Agent.Configuration;
using XE_Local_AI_Engine.AI.Agent.Tools;
using XE_Local_AI_Engine.Client.Models;
using XE_Local_AI_Engine.Client.Models.Enums;
using XE_Local_AI_Engine.Client.Persistence;
using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.AgentHome;
using XE_Local_AI_Engine.Client.Services.Agents;
using XE_Local_AI_Engine.Client.Services.Capacity;
using XE_Local_AI_Engine.Client.Services.Capacity.Implementation;
using XE_Local_AI_Engine.Client.Services.Chat;
using XE_Local_AI_Engine.Client.Services.Chat.Compaction;
using XE_Local_AI_Engine.Client.Services.Chat.Compaction.State;
using XE_Local_AI_Engine.Client.Services.Chat.Implementation;
using XE_Local_AI_Engine.Client.Services.Coder.Tools;
using XE_Local_AI_Engine.Client.Services.DocumentIngestion;
using XE_Local_AI_Engine.Client.Services.Events;
using XE_Local_AI_Engine.Client.Services.Invocation;
using XE_Local_AI_Engine.Client.Services.Invocation.Implementation;
using XE_Local_AI_Engine.Client.Services.Knowledge;
using XE_Local_AI_Engine.Client.Services.Memory;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Tests.Testing;
using XE_Local_AI_Engine.Tests.Testing.Builders;
using XE_Local_AI_Engine.Tests.Testing.Mocks;
using static NodeChatStreamServiceTestSupport;

[Category(TestCategories.Integration)]
public sealed class NodeChatRegenerationServiceTests : IDisposable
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
    public async Task RegenerateAsync_ProducesCompletedSiblingVariantInSameGroupAndStreamsEvents()
    {
        await using var provider = await BuildProviderAsync("regeneration.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);

        var conversation = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Regen",
            UserId = "node",
            CreatedAtUtc = 10
        });
        await persistence.PersistUserMessageAsync(new NodeChatPersistUserMessageRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = Guid.NewGuid(),
            Content = "what is 2+2?",
            CreatedAtUtc = 11
        });
        var originalId = Guid.NewGuid();
        var originalCorrelation = new NodeChatMessageCorrelation
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = Guid.NewGuid()
        };
        await persistence.CreateAssistantPlaceholderAsync(new NodeChatCreateAssistantPlaceholderRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = originalCorrelation.RequestId,
            CreatedAtUtc = 12,
            Model = "rt:llamacpp/model-x"
        });
        await persistence.TerminalizeAssistantMessageAsync(new NodeChatTerminalizeMessageRequest
        {
            Correlation = originalCorrelation,
            Status = NodeChatMessageStatusValues.Completed,
            UpdatedAtUtc = 13,
            Content = "four",
            Model = "rt:llamacpp/model-x"
        });

        var dispatcher = new RecordingWorkerEventDispatcher();
        var runner = new RegenCompletingRunner(dispatcher);
        var service = new NodeChatRegenerationService(persistence,
            new ChatInvocationStatePump(ChatPumpTestFactory.Create(persistence), TimeProvider.System),
            new ChatTurnResolver(CreateAgentDefinitionResolver(), CreateAgentDefinitionStore(), CreateOrchestrationResolver(),
                CreateModelCapabilityResolver(),
                NullLogger<ChatTurnResolver>.Instance),
            new NodeChatMutationGuard(persistence),
            new LocalChatRuntimePackageBuilder(),
            runner,
            dispatcher,
            Options.Create(new LocalChatAgentOptions()),
            StubNodeRuntimeSettings.Create().Build(),
            new NodeChatStreamCancellationRegistry(),
            CreateOfferProvider(),
            CreateDefaultAgentProvider(),
            CreateNodeSettingsStore(),
            CreateLocalDefaultChatModelResolver(),
            CreateMemoryExtractionDispatcher(),
            Substitute.For<IConversationMaintenanceDispatcher>(),
            CreateTurnContextBuilder(),
            Substitute.For<IConversationSandboxStager>(),
            Options.Create(new ChatStreamBudgetOptions()),
            TimeProvider.System,
            new PermissiveToolApprovalPolicy(),
            Substitute.For<IGraphWorkflowStore>(),
            NullLogger<NodeChatRegenerationService>.Instance,
            new GpuWorkGate());

        var events = new List<ChatStreamEvent>();
        await foreach (var streamEvent in service.RegenerateAsync(conversation.ConversationId, originalId))
        {
            events.Add(streamEvent);
        }

        // Streams the same lifecycle as a normal send.
        AssertEx.True(events.Any(e => e.Type == ChatStreamEventTypes.AssistantQueued), "Expected assistant-queued.");
        AssertEx.True(events.Any(e => e.Type == ChatStreamEventTypes.AssistantStreaming), "Expected assistant-streaming.");
        AssertEx.True(events.Any(e => e.Type == ChatStreamEventTypes.AssistantDelta), "Expected assistant-delta.");
        var completed = events.Single(e => e.Type == ChatStreamEventTypes.AssistantCompleted);
        AssertEx.Equal("regenerated answer", completed.Content);

        // The regenerated variant is a COMPLETED sibling sharing one variant_group with the original.
        var variants = await persistence.ListMessageVariantsAsync(conversation.ConversationId, originalId);
        AssertEx.Equal(expected: 2, variants.Count);
        var groups = variants.Select(v => v.VariantGroupId).Distinct().ToList();
        AssertEx.Equal(expected: 1, groups.Count);
        AssertEx.True(groups[0] is not null, "The shared variant group id must be set.");

        var regenerated = variants.Single(v => v.MessageId == completed.MessageId);
        AssertEx.Equal(NodeChatMessageStatusValues.Completed, regenerated.Status);
        AssertEx.Equal("regenerated answer", regenerated.Content);
        AssertEx.Equal(originalId, regenerated.ParentMessageId);

        // The original is untouched (not overwritten) — regeneration is sibling, never in-place.
        var original = variants.Single(v => v.MessageId == originalId);
        AssertEx.Equal("four", original.Content);
        AssertEx.Equal(NodeChatMessageStatusValues.Completed, original.Status);
    }

    [Test]
    public async Task RegenerateAsync_FansAPendingApprovalOutToTheStream()
    {
        // The regenerate path subscribed four dispatcher events and not ApprovalRequestedChanged, so a regenerated turn
        // that called an approval-gated tool parked with no Approve/Deny card ever reaching the browser — the run then
        // sat until its timeout. Same defect the ask_user subscription in this file was added to fix, sibling event.
        await using var provider = await BuildProviderAsync("regeneration-approval.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);
        var (conversationId, originalId) = await SeedRegeneratableTurnAsync(persistence);

        var dispatcher = new RecordingWorkerEventDispatcher();
        var otherInvocationId = Guid.NewGuid();
        var runner = new RegenCompletingRunner(dispatcher,
            async invocationId =>
            {
                await dispatcher.ReportApprovalLifecycleAsync(new ApprovalLifecyclePayload
                {
                    InvocationId = invocationId,
                    RequestId = "approval-1",
                    CallId = "call-1",
                    ToolName = "run_command",
                    Description = "Run a command"
                });

                // A concurrent turn's approval must not leak into this stream: the handler filters on the run's own
                // request id, exactly as the other four do.
                await dispatcher.ReportApprovalLifecycleAsync(new ApprovalLifecyclePayload
                {
                    InvocationId = otherInvocationId,
                    RequestId = "approval-other",
                    CallId = "call-9",
                    ToolName = "run_command",
                    Description = "Run a command for another turn"
                });
            });

        var service = CreateService(persistence, dispatcher, runner);

        var events = new List<ChatStreamEvent>();
        await foreach (var streamEvent in service.RegenerateAsync(conversationId, originalId))
        {
            events.Add(streamEvent);
        }

        var approval = AssertEx.NotNull(events.SingleOrDefault(streamEvent => streamEvent.Type == ChatStreamEventTypes.ApprovalRequested));
        AssertEx.Equal("approval-1", approval.ApprovalRequestId);
        AssertEx.Equal("call-1", approval.ToolCallId);
        AssertEx.Equal("run_command", approval.ToolName);

        // The card is ordered before the terminal, so the browser can render it while the turn is still parked.
        AssertEx.True(approval.Sequence < events.Single(streamEvent => streamEvent.Type == ChatStreamEventTypes.AssistantCompleted).Sequence,
            "The approval must be sequenced before the terminal.");

        AssertEx.False(dispatcher.HasApprovalSubscribers, "The approval handler must be detached once the stream ends.");
    }

    /// <summary>A turn queued behind a benchmark measurement on the invocation slot says why it waits.</summary>
    [Test]
    public async Task RegenerateAsync_QueuedBehindABenchmarkMeasurement_SaysSo()
    {
        await using var provider = await BuildProviderAsync("regeneration-gpu-holder.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);
        var (conversationId, originalId) = await SeedRegeneratableTurnAsync(persistence);
        var gate = new GpuWorkGate();
        AssertEx.Succeeded(gate.TryBeginShared(GpuWorkKind.Benchmark, out var benchmark));
        using var benchmarkScope = benchmark;
        var dispatcher = new RecordingWorkerEventDispatcher();

        // A benchmark measurement runs under a conversation id no conversation has.
        await using var measurement = await dispatcher.ReportInvocationAssignedAsync(RuntimePackageBuilder.Valid().WithConversationId(Guid.NewGuid()).Build());
        var service = CreateService(persistence, dispatcher, new RegenCompletingRunner(dispatcher), gpuWorkGate: gate);

        var events = new List<ChatStreamEvent>();
        await foreach (var streamEvent in service.RegenerateAsync(conversationId, originalId))
        {
            events.Add(streamEvent);
        }

        var notice = AssertEx.NotNull(events.SingleOrDefault(streamEvent => streamEvent.Type == ChatStreamEventTypes.AssistantNotice
                                                                            && streamEvent.NoticeKind == nameof(TurnNoticeKind.QueuedBehindGpuWork)));
        AssertEx.Equal("This message was queued behind a running benchmark.", notice.NoticeMessage);
    }

    [Test]
    public async Task RegenerateAsync_WhenAWorkSessionStepHoldsTheSlot_SaysSo()
    {
        // The regenerate path queues on the same node slot as a send, so it names a work-session holder the same way.
        await using var provider = await BuildProviderAsync("regeneration-work-session-holder.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);
        var (conversationId, originalId) = await SeedRegeneratableTurnAsync(persistence);
        var holder = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Session transcript",
            UserId = "node",
            CreatedAtUtc = 10,
            Kind = NodeConversationKind.WorkSession
        });

        var dispatcher = new RecordingWorkerEventDispatcher();
        await using var holderLease = await dispatcher.ReportInvocationAssignedAsync(RuntimePackageBuilder.Valid().WithConversationId(holder.ConversationId).Build());
        var service = CreateService(persistence, dispatcher, new RegenCompletingRunner(dispatcher));

        var events = new List<ChatStreamEvent>();
        await foreach (var streamEvent in service.RegenerateAsync(conversationId, originalId))
        {
            events.Add(streamEvent);
        }

        var notice = AssertEx.NotNull(events.SingleOrDefault(streamEvent => streamEvent.Type == ChatStreamEventTypes.AssistantNotice
                                                                            && streamEvent.NoticeKind == nameof(TurnNoticeKind.QueuedBehindWorkSession)));
        AssertEx.Equal(holder.ConversationId.ToString(), notice.NoticeDetail);
    }

    [Test]
    public async Task RegenerateAsync_WhenTheTurnThrowsBeforeItsTasksExist_StillDetachesTheApprovalHandler()
    {
        // The handlers are attached before the first await inside the try, so a throw from the pre-task setup (a
        // client disconnect during GetEnableToolsAsync, a settings failure) must still reach the finally. Leaving them
        // attached leaks a handler on the singleton dispatcher for the whole process lifetime.
        await using var provider = await BuildProviderAsync("regeneration-approval-throw.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);
        var (conversationId, originalId) = await SeedRegeneratableTurnAsync(persistence);

        var dispatcher = new RecordingWorkerEventDispatcher();
        var runtimeSettings = StubNodeRuntimeSettings.Create().Build();
        runtimeSettings.GetEnableToolsAsync(Arg.Any<CancellationToken>())
                       .Returns<Task<bool>>(_ => throw new InvalidOperationException("node settings unavailable"));

        var service = CreateService(persistence, dispatcher, new RegenCompletingRunner(dispatcher), runtimeSettings);

        await AssertEx.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in service.RegenerateAsync(conversationId, originalId))
            {
                // The throw lands before the pump/runner tasks are created, so only the pre-run lifecycle events flow.
            }
        });

        AssertEx.False(dispatcher.HasApprovalSubscribers, "The approval handler must be detached even when the turn throws before its tasks exist.");
    }

    [Test]
    public async Task RegenerateAsync_IntoAConversationWhoseTurnIsParked_IsRefusedAsAParkedTurnConflict()
    {
        // A parked turn gives the slot back, so a regenerate here would run beside it; it is refused before anything is written.
        await using var provider = await BuildProviderAsync("regeneration-parked-turn.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);
        var (conversationId, originalId) = await SeedRegeneratableTurnAsync(persistence);
        var dispatcher = new RecordingWorkerEventDispatcher();
        await using var parkedLease = await dispatcher.ReportInvocationAssignedAsync(RuntimePackageBuilder.Valid().WithConversationId(conversationId).Build());
        var parked = AssertEx.NotNull(dispatcher.CurrentInvocation);
        parked.PendingApproval = new InvocationApprovalState
        {
            RequestId = "approval-1",
            Description = "A tool call requires approval.",
            RequestedAt = DateTimeOffset.UnixEpoch
        };
        AssertEx.True(dispatcher.ReleaseSlotForPark(parked.InvocationId));
        var service = CreateService(persistence, dispatcher, new RegenCompletingRunner(dispatcher));

        var exception = await AssertEx.ThrowsAsync<NodeChatTurnParkedException>(async () =>
        {
            await foreach (var _ in service.RegenerateAsync(conversationId, originalId))
            {
                // The refusal lands before the first event.
            }
        });

        AssertEx.Equal(conversationId, exception.ConversationId);
    }

    [Test]
    [Arguments(GraphWorkflowRunStatus.Running)]
    [Arguments(GraphWorkflowRunStatus.WaitingForApproval)]
    public async Task RegenerateAsync_WhenTheBoundWorkflowRunIsLive_RefusesBeforeMintingAVariant(GraphWorkflowRunStatus status)
    {
        // Same rule as a normal send: a live bound run owns the conversation, parked runs included.
        await using var provider = await BuildProviderAsync($"regeneration-workflow-live-{status}.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);
        var (conversationId, originalId) = await SeedRegeneratableTurnAsync(persistence);
        var dispatcher = new RecordingWorkerEventDispatcher();
        var service = CreateService(persistence, dispatcher, new RegenCompletingRunner(dispatcher),
            graphWorkflows: BoundRunStore(conversationId, status));

        var exception = await AssertEx.ThrowsAsync<NodeChatWorkflowRunLiveException>(async () =>
        {
            await foreach (var _ in service.RegenerateAsync(conversationId, originalId))
            {
                // The refusal lands before the first event.
            }
        });

        AssertEx.Equal(conversationId, exception.ConversationId);
        var conversation = AssertEx.NotNull(await persistence.GetConversationAsync(conversationId));
        AssertEx.Equal(expected: 2, conversation.Messages.Count, "no variant was minted.");
    }

    [Test]
    public async Task RegenerateAsync_WhenVariantTerminalAfterLease_ReportsTerminalAndClearsResume()
    {
        // The variant is finalized between the lease grant and the streaming mark. The Assigned state the lease
        // published must still reach a terminal, or a reload keeps resuming into a stream that never ends.
        await using var provider = await BuildProviderAsync("regeneration-terminal-after-lease.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);
        var (conversationId, originalId) = await SeedRegeneratableTurnAsync(persistence);
        var events = new List<ChatStreamEvent>();
        var dispatcher = new RecordingWorkerEventDispatcher
        {
            OnAssigned = async () =>
            {
                var queued = events.Single(static streamEvent => streamEvent.Type == ChatStreamEventTypes.AssistantQueued);
                await persistence.TerminalizeAssistantMessageAsync(new NodeChatTerminalizeMessageRequest
                {
                    Correlation = new NodeChatMessageCorrelation
                    {
                        ConversationId = conversationId,
                        MessageId = queued.MessageId,
                        RequestId = queued.RequestId
                    },
                    Status = NodeChatMessageStatusValues.Cancelled,
                    UpdatedAtUtc = 20,
                    Content = string.Empty,
                    Model = "rt:llamacpp/model-x"
                });
            }
        };
        var resumeRegistry = new InvocationResumeRegistry(dispatcher, TimeProvider.System, NullLogger<InvocationResumeRegistry>.Instance);
        var service = CreateService(persistence, dispatcher, new RegenCompletingRunner(dispatcher));

        await foreach (var streamEvent in service.RegenerateAsync(conversationId, originalId))
        {
            events.Add(streamEvent);
        }

        AssertEx.False(events.Exists(static streamEvent => streamEvent.Type == ChatStreamEventTypes.AssistantStreaming), "the model never ran.");
        AssertEx.Equal(InvocationStatus.Cancelled, AssertEx.NotNull(dispatcher.CurrentInvocation).Status, "the lease's Assigned state reached a terminal.");
        AssertEx.False(resumeRegistry.TryGetLiveInvocationIdForConversation(conversationId, out _), "nothing is left to resume into.");
    }

    // Seeds a completed user + assistant turn and returns the ids needed to regenerate that assistant answer.
    private static async Task<(Guid ConversationId, Guid OriginalMessageId)> SeedRegeneratableTurnAsync(NodeChatPersistenceService persistence)
    {
        var (conversation, originalId) = await SeedCompletedOriginalAsync(persistence);
        return (conversation.ConversationId, originalId);
    }

    [Test]
    public async Task RegenerateAsync_GroundsOnlyTheVisibleFilesBeforeKnowledgeAndTheOriginalQuestion()
    {
        await using var provider = await BuildProviderAsync("regenerate-files.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);
        var (id, original) = await SeedRegeneratableTurnAsync(persistence);
        var files = new FakeConversationUploadedFileStore();
        files.Add(id, "visible.md", "visible receipt " + new string('a', StoredNodeSettings.DefaultMaxInlinedAttachmentChars) + "trailing-marker");
        files.Add(id, "hidden.md", "other receipt");
        var visible = (await files.ListAsync(id, CancellationToken.None))[0].FileId;
        var dispatcher = new RecordingWorkerEventDispatcher();
        var runner = new RegenContextCapturingRunner(dispatcher);
        var scope = CreateKnowledgeScopeFactory(KnowledgeHit("Runbook", "knowledge hit", score: 0.94));
        var service = CreateServiceWithScopeFactory(persistence, runner, dispatcher, scope, files: files);

        var events = await service.RegenerateAsync(id, original, useKnowledgeBase: true, attachmentFileIds: [visible]).ToListAsync();

        AssertEx.Contains(events, item => item.NoticeKind == nameof(TurnNoticeKind.AttachmentsTruncated));
        var context = AssertEx.NotNull(runner.LastContext);
        AssertEx.Equal(3, context.Count);
        AssertEx.Equal(ConversationContextKind.Attachment, context[0].Kind);
        AssertEx.Contains(context[0].Content, "visible receipt");
        AssertEx.False(context[0].Content.Contains("trailing-marker", StringComparison.Ordinal));
        AssertEx.False(context.Any(item => item.Content.Contains("other receipt", StringComparison.Ordinal)));
        AssertEx.Equal(ConversationContextKind.Knowledge, context[1].Kind);
        AssertEx.Contains(context[1].Content, "knowledge hit");
        AssertEx.Equal("what is 2+2?", context[2].Content);
        AssertEx.True(context.Select(item => item.SortOrder).SequenceEqual([0, 1, 2]));

        _ = await service.RegenerateAsync(id, original).ToListAsync();
        AssertEx.Equal("what is 2+2?", AssertEx.NotNull(runner.LastContext).Single().Content);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task RegenerateAsync_RejectsMissingOrForeignAttachmentsBeforeSelectingOrMinting(bool foreign)
    {
        await using var provider = await BuildProviderAsync("regenerate-invalid-file.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);
        var (id, original) = await SeedRegeneratableTurnAsync(persistence);
        var files = new FakeConversationUploadedFileStore();
        var other = Guid.NewGuid();
        files.Add(other, "private.md", "different conversation");
        var fileId = foreign ? (await files.ListAsync(other, CancellationToken.None)).Single().FileId : Guid.NewGuid();
        var dispatcher = new RecordingWorkerEventDispatcher();
        var runner = new RegenContextCapturingRunner(dispatcher);
        var service = CreateServiceWithScopeFactory(persistence, runner, dispatcher, CreateScopeFactory(), files: files);
        var before = AssertEx.NotNull(await persistence.GetConversationAsync(id));

        var error = await AssertEx.ThrowsAsync<NodeChatInvalidRequestException>(async () =>
            await service.RegenerateAsync(id, original, selectedPath: new Dictionary<Guid, Guid>(), attachmentFileIds: [fileId]).ToListAsync());
        AssertEx.Contains(error.Message, fileId.ToString());
        var after = AssertEx.NotNull(await persistence.GetConversationAsync(id));
        AssertEx.Equal(before.LastSeenUtc, after.LastSeenUtc);
        AssertEx.Equal(2, after.Messages.Count);
        AssertEx.Null(runner.LastContext);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task RegenerateAsync_OnlySendsImagesToAVisionModel(bool vision)
    {
        await using var provider = await BuildProviderAsync("regenerate-image.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);
        var (id, original) = await SeedRegeneratableTurnAsync(persistence);
        var fileId = Guid.NewGuid();
        byte[] image = [1, 3, 5];
        var files = Substitute.For<IConversationUploadedFileStore>();
        IReadOnlyList<ConversationUploadedFileInfo> images =
        [
            new ConversationUploadedFileInfo
            {
                FileId = fileId,
                ConversationId = id,
                OriginalFileName = "photo.png",
                MimeType = "image/png",
                Extension = ".png",
                SizeBytes = image.Length,
                ExtractionStatus = DocumentExtractionStatus.Image,
                ExtractedChars = null,
                CreatedAtUtc = 0
            }
        ];
        files.ListAsync(id, Arg.Any<CancellationToken>()).Returns(images);
        files.ReadBytesAsync(id, fileId, Arg.Any<CancellationToken>()).Returns<ReadOnlyMemory<byte>?>(image);
        var dispatcher = new RecordingWorkerEventDispatcher();
        var runner = new RegenContextCapturingRunner(dispatcher);
        var service = CreateServiceWithScopeFactory(persistence, runner, dispatcher, CreateScopeFactory(), files: files, vision: vision);

        var events = await service.RegenerateAsync(id, original, attachmentFileIds: [fileId]).ToListAsync();
        var context = AssertEx.NotNull(runner.LastContext);
        AssertEx.Equal(vision ? 2 : 1, context.Count);
        AssertEx.Equal(!vision, events.Any(item => item.NoticeKind == nameof(TurnNoticeKind.AttachmentsNotSent)));
        if (vision)
        {
            AssertEx.True(AssertEx.NotNull(context[0].Images).Single().Data.Span.SequenceEqual(image));
        }
        else
        {
            await files.DidNotReceive().ReadBytesAsync(id, fileId, Arg.Any<CancellationToken>());
        }
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task RegenerateAsync_FileTools_RequireAndReleaseTheWorkspace(bool busy)
    {
        await using var provider = await BuildProviderAsync("regenerate-workspace.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);
        var (id, original) = await SeedRegeneratableTurnAsync(persistence);
        var files = new FakeConversationUploadedFileStore();
        files.Add(id, "report.md", "read through tools");
        var fileId = (await files.ListAsync(id, CancellationToken.None)).Single().FileId;
        var stager = Substitute.For<IConversationSandboxStager>();
        using var lease = new TrackingAgentHomeExecutionLease();
        await using var preparation = new ConversationSandboxPreparation(["attachments/report.md"], lease, isBusy: busy);
        stager.PrepareConversationAttachmentsAsync(id, Arg.Any<CancellationToken>()).Returns(preparation);
        var dispatcher = new RecordingWorkerEventDispatcher();
        var runner = new RegenContextCapturingRunner(dispatcher);
        var service = CreateServiceWithScopeFactory(persistence, runner, dispatcher, CreateScopeFactory(), files: files, stager: stager);

        var events = await service.RegenerateAsync(id, original, useLocalTools: true, attachmentFileIds: [fileId]).ToListAsync();
        await stager.Received(1).PrepareConversationAttachmentsAsync(id, Arg.Any<CancellationToken>());
        AssertEx.Equal(1, lease.DisposeCount);
        AssertEx.Equal(busy ? 0 : 1, lease.AmbientScopeEnterCount);
        AssertEx.Equal(lease.AmbientScopeEnterCount, lease.AmbientScopeDisposeCount);
        if (busy)
        {
            AssertEx.Null(runner.LastContext);
            AssertEx.Equal(ChatStreamEventTypes.AssistantFailed, events[^1].Type);
            var conversation = AssertEx.NotNull(await persistence.GetConversationAsync(id));
            AssertEx.Equal(NodeChatMessageStatusValues.Failed, conversation.Messages.Single(message => message.MessageId == events[^1].MessageId).Status);
        }
        else
        {
            var context = AssertEx.NotNull(runner.LastContext);
            AssertEx.Contains(context[0].Content, "attachments/report.md");
            AssertEx.False(context.Any(item => item.Content.Contains("read through tools", StringComparison.Ordinal)));
        }
    }

    private static NodeChatRegenerationService CreateService(NodeChatPersistenceService persistence,
        RecordingWorkerEventDispatcher dispatcher,
        IInvocationRunner runner,
        INodeRuntimeSettings? runtimeSettings = null,
        IGpuWorkGate? gpuWorkGate = null,
        IGraphWorkflowStore? graphWorkflows = null)
    {
        return new NodeChatRegenerationService(persistence,
            new ChatInvocationStatePump(ChatPumpTestFactory.Create(persistence), TimeProvider.System),
            new ChatTurnResolver(CreateAgentDefinitionResolver(), CreateAgentDefinitionStore(), CreateOrchestrationResolver(),
                CreateModelCapabilityResolver(),
                NullLogger<ChatTurnResolver>.Instance),
            new NodeChatMutationGuard(persistence),
            new LocalChatRuntimePackageBuilder(),
            runner,
            dispatcher,
            Options.Create(new LocalChatAgentOptions()),
            runtimeSettings ?? StubNodeRuntimeSettings.Create().Build(),
            new NodeChatStreamCancellationRegistry(),
            CreateOfferProvider(),
            CreateDefaultAgentProvider(),
            CreateNodeSettingsStore(),
            CreateLocalDefaultChatModelResolver(),
            CreateMemoryExtractionDispatcher(),
            Substitute.For<IConversationMaintenanceDispatcher>(),
            CreateTurnContextBuilder(),
            Substitute.For<IConversationSandboxStager>(),
            Options.Create(new ChatStreamBudgetOptions()),
            TimeProvider.System,
            new PermissiveToolApprovalPolicy(),
            graphWorkflows ?? Substitute.For<IGraphWorkflowStore>(),
            NullLogger<NodeChatRegenerationService>.Instance,
            gpuWorkGate ?? new GpuWorkGate());
    }

    [Test]
    public async Task RegenerateAsync_WhenPlainChatWithKnowledgeBase_GroundsAndRecordsSources()
    {
        // Parity with the send path (NodeChatStreamServiceTests): an opt-in regenerate retrieves KB hits,
        // inlines them as ONE fenced untrusted context block, and records their provenance as the variant's sources.
        await using var provider = await BuildProviderAsync("regeneration-kb-grounds.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);
        var (conversation, originalId) = await SeedCompletedOriginalAsync(persistence);

        var dispatcher = new RecordingWorkerEventDispatcher();
        var runner = new RegenContextCapturingRunner(dispatcher);
        var scopeFactory = CreateKnowledgeScopeFactory(KnowledgeHit("Runbook", "Restart the service with the eject command.", score: 0.91));
        var service = CreateServiceWithScopeFactory(persistence, runner, dispatcher, scopeFactory);

        ChatStreamEvent? completed = null;
        await foreach (var streamEvent in service.RegenerateAsync(conversation.ConversationId, originalId, reasoningEffort: null, useLocalTools: false, useKnowledgeBase: true))
        {
            if (streamEvent.Type == ChatStreamEventTypes.AssistantCompleted)
            {
                completed = streamEvent;
            }
        }

        // The fenced KB block reached the rerun's context, ahead of the conversation history.
        var context = AssertEx.NotNull(runner.LastContext);
        AssertEx.Contains(context, message => message.Content.Contains(KnowledgeChatContextComposer.Preamble, StringComparison.Ordinal));
        AssertEx.Contains(context, message => message.Content.Contains("Restart the service with the eject command.", StringComparison.Ordinal));

        // The inlined hits' provenance is persisted on the regenerated variant's metadata (the sources strip).
        var variantId = AssertEx.NotNull(completed).MessageId;
        var reloaded = await persistence.GetConversationAsync(conversation.ConversationId);
        var variant = AssertEx.NotNull(reloaded).Messages.Single(message => message.MessageId == variantId);
        var sources = AssertEx.NotNull(variant.Sources);
        AssertEx.Equal(expected: 1, sources.Count);
        AssertEx.Equal("Runbook", sources[0].Title);
    }

    [Test]
    [Arguments("project-a", "PROJECT-A")]
    [Arguments(null, null)]
    public async Task RegenerateAsync_CarriesTheSendsCollectionScope(string? picked, string? pinned)
    {
        // A rerun carries the same scope as a send: a hard pick grounds on it and fixes the tools; absent is All.
        await using var provider = await BuildProviderAsync($"regeneration-kb-scope-{pinned ?? "all"}.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);
        var (conversation, originalId) = await SeedCompletedOriginalAsync(persistence);
        var dispatcher = new RecordingWorkerEventDispatcher();
        var runner = new RegenContextCapturingRunner(dispatcher);
        var searchService = Substitute.For<IKnowledgeSearchService>();
        searchService.SearchAsync(Arg.Any<KnowledgeSearchRequest>(), Arg.Any<CancellationToken>())
                     .Returns(new KnowledgeSearchResult
                     {
                         Results = []
                     });
        var service = CreateServiceWithScopeFactory(persistence, runner, dispatcher, CreateScopeFactory(searchService));

        await foreach (var _ in service.RegenerateAsync(conversation.ConversationId,
                           originalId,
                           useKnowledgeBase: true,
                           knowledgeCollectionId: picked))
        {
            // Drained for the side effects: the grounding search and the run.
        }

        await searchService.Received(1)
                           .SearchAsync(Arg.Is<KnowledgeSearchRequest>(request => pinned == null ? request.AllCollections : !request.AllCollections && request.CollectionId == pinned),
                               Arg.Any<CancellationToken>());
        AssertEx.Equal<string?>(pinned, runner.PinnedCollectionInRun);
    }

    [Test]
    public async Task RegenerateAsync_WithAnInvalidKnowledgeCollection_IsRefusedBeforeTheRerunStarts()
    {
        await using var provider = await BuildProviderAsync("regeneration-kb-invalid-collection.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);
        var (conversation, originalId) = await SeedCompletedOriginalAsync(persistence);
        var dispatcher = new RecordingWorkerEventDispatcher();
        var runner = new RegenContextCapturingRunner(dispatcher);
        var service = CreateServiceWithScopeFactory(persistence, runner, dispatcher, CreateKnowledgeScopeFactory());

        var exception = AssertEx.Throws<NodeChatInvalidRequestException>(() =>
            _ = service.RegenerateAsync(conversation.ConversationId, originalId, useKnowledgeBase: true, knowledgeCollectionId: "a b"));

        AssertEx.Equal("The knowledge collection id is invalid.", exception.Message);
        AssertEx.Null(runner.LastContext, "A refused rerun never runs.");
    }

    [Test]
    [Arguments(127, false)]
    [Arguments(128, true)]
    [Arguments(131_072, true)]
    [Arguments(131_073, false)]
    public async Task RegenerateAsync_BoundsTheSentReasoningBudget_BeforeAnyVariantExists(int budgetTokens, bool accepted)
    {
        // The hub passes raw application sampling options, which never meet the conversation PATCH validator.
        await using var provider = await BuildProviderAsync($"regeneration-reasoning-budget-{budgetTokens}.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);
        var (conversation, originalId) = await SeedCompletedOriginalAsync(persistence);
        var dispatcher = new RecordingWorkerEventDispatcher();
        var runner = new RegenContextCapturingRunner(dispatcher);
        var service = CreateServiceWithScopeFactory(persistence, runner, dispatcher, CreateKnowledgeScopeFactory());
        var sampling = new SamplingOptions
        {
            ReasoningBudgetTokens = budgetTokens
        };

        if (!accepted)
        {
            var messagesBefore = AssertEx.NotNull(await persistence.GetConversationAsync(conversation.ConversationId)).Messages.Count;

            var exception = AssertEx.Throws<NodeChatInvalidRequestException>(() =>
                _ = service.RegenerateAsync(conversation.ConversationId, originalId, samplingOptions: sampling));

            AssertEx.Equal("Reasoning budget must be from 128 to 131072.", exception.Message);
            AssertEx.Null(runner.LastContext, "A refused rerun never runs.");
            AssertEx.Equal(messagesBefore, AssertEx.NotNull(await persistence.GetConversationAsync(conversation.ConversationId)).Messages.Count,
                "no sibling variant was written");
            return;
        }

        await foreach (var _ in service.RegenerateAsync(conversation.ConversationId, originalId, samplingOptions: sampling))
        {
            // Drained for the run.
        }

        AssertEx.NotNull(runner.LastContext, "an in-range budget reruns");
    }

    [Test]
    public async Task RegenerateAsync_WhenTheRunsSearchToolReturnsHits_RecordsThemAsTheVariantsSources()
    {
        // Parity with the send path: hits the rerun's search tool returned land on the regenerated variant.
        await using var provider = await BuildProviderAsync("regeneration-kb-tool-sources.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);
        var (conversation, originalId) = await SeedCompletedOriginalAsync(persistence);

        var dispatcher = new RecordingWorkerEventDispatcher();
        var toolHit = KnowledgeHit("Manual", "The eject command lives in the toolbar.", score: 0.5);
        var runner = new RegenContextCapturingRunner(dispatcher)
        {
            ToolHits = [toolHit, toolHit]
        };
        var service = CreateServiceWithScopeFactory(persistence, runner, dispatcher, CreateKnowledgeScopeFactory());

        ChatStreamEvent? completed = null;
        await foreach (var streamEvent in service.RegenerateAsync(conversation.ConversationId, originalId, reasoningEffort: null, useLocalTools: false, useKnowledgeBase: false))
        {
            if (streamEvent.Type == ChatStreamEventTypes.AssistantCompleted)
            {
                completed = streamEvent;
            }
        }

        var variantId = AssertEx.NotNull(completed).MessageId;
        var reloaded = await persistence.GetConversationAsync(conversation.ConversationId);
        var variant = AssertEx.NotNull(reloaded).Messages.Single(message => message.MessageId == variantId);
        var source = AssertEx.NotNull(variant.Sources).Single();
        AssertEx.Equal(toolHit.ChunkId, source.ChunkId);
        AssertEx.Equal("Manual", source.Title);
    }

    [Test]
    public async Task RegenerateAsync_WhenKnowledgeBaseRetrievalEmpty_ProceedsWithoutContextOrSources()
    {
        // Degrade gracefully (mirrors the send path): no matching chunks means no KB context and no sources on the
        // regenerated variant, but the rerun still completes.
        await using var provider = await BuildProviderAsync("regeneration-kb-empty.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);
        var (conversation, originalId) = await SeedCompletedOriginalAsync(persistence);

        var dispatcher = new RecordingWorkerEventDispatcher();
        var runner = new RegenContextCapturingRunner(dispatcher);
        var scopeFactory = CreateKnowledgeScopeFactory();
        var service = CreateServiceWithScopeFactory(persistence, runner, dispatcher, scopeFactory);

        ChatStreamEvent? completed = null;
        await foreach (var streamEvent in service.RegenerateAsync(conversation.ConversationId, originalId, reasoningEffort: null, useLocalTools: false, useKnowledgeBase: true))
        {
            if (streamEvent.Type == ChatStreamEventTypes.AssistantCompleted)
            {
                completed = streamEvent;
            }
        }

        var context = AssertEx.NotNull(runner.LastContext);
        AssertEx.False(context.Any(message => message.Content.Contains(KnowledgeChatContextComposer.Preamble, StringComparison.Ordinal)),
            "no KB context block must be composed when retrieval returns nothing.");
        var variantId = AssertEx.NotNull(completed).MessageId;
        var reloaded = await persistence.GetConversationAsync(conversation.ConversationId);
        var variant = AssertEx.NotNull(reloaded).Messages.Single(message => message.MessageId == variantId);
        AssertEx.Null(variant.Sources);
    }

    [Test]
    public async Task RegenerateAsync_WhenCloudEffectiveModelWithKnowledgeBase_WithholdsAndNotifiesByDefault()
    {
        // The KB egress gate mirrors the send path: a Codex cloud effective model must NOT receive KB context without the
        // operator opt-in. The rerun runs without KB context and the user gets a KnowledgeWithheld notice.
        var events = new List<ChatStreamEvent>();
        var context = await RegenerateWithKnowledgeAsync("regeneration-kb-cloud.sqlite", "gpt-5.6-sol", trustResolver: null, events, expectToolHistory: false);

        AssertEx.False(context.Any(message => message.Content.Contains(KnowledgeChatContextComposer.Preamble, StringComparison.Ordinal)),
            "the KB context block must not be composed for a cloud model without opt-in.");
        AssertEx.False(context.Any(message => message.Content.Contains("secret runbook body", StringComparison.Ordinal)),
            "a cloud model must not receive KB content without opt-in.");
        AssertEx.False(context.Any(message => message.Content.Contains("file receipt", StringComparison.Ordinal)));
        AssertEx.True(context.All(message => message.ToolExchanges is null));
        AssertEx.ContainsSingle(events, item => item.NoticeKind == nameof(TurnNoticeKind.ToolHistoryWithheld));
        AssertEx.Contains(events, item => item.NoticeKind == nameof(TurnNoticeKind.AttachmentsWithheld));
        AssertEx.Contains(events, streamEvent => streamEvent.Type == ChatStreamEventTypes.AssistantNotice
                                                 && streamEvent.NoticeKind == nameof(TurnNoticeKind.KnowledgeWithheld));
        AssertEx.Contains(events.First(streamEvent => streamEvent.NoticeKind == nameof(TurnNoticeKind.KnowledgeWithheld)).NoticeMessage,
            "grant local data on the model's external connection");
    }

    [Test]
    public async Task RegenerateAsync_WhenTheCloudModelsConnectionGrantsLocalData_GroundsOnKnowledgeWithTheSwitchOff()
    {
        var trustResolver = new FakeModelTrustResolver().Register("gateway",
            "qwen3",
            ExternalProviderLocality.Cloud,
            cloudGrants: new ExternalProviderCloudGrants
            {
                LocalData = true
            });

        var events = new List<ChatStreamEvent>();
        var context = await RegenerateWithKnowledgeAsync("regeneration-kb-granted.sqlite", "ext:gateway/qwen3", trustResolver, events, expectToolHistory: true);

        AssertEx.Equal("private result", context.SelectMany(message => message.ToolExchanges ?? []).Single().Result);
        AssertEx.False(events.Any(item => item.NoticeKind == nameof(TurnNoticeKind.ToolHistoryWithheld)));
        AssertEx.Contains(context, message => message.Content.Contains("secret runbook body", StringComparison.Ordinal));
        AssertEx.Contains(context, message => message.Content.Contains("file receipt", StringComparison.Ordinal));
        AssertEx.False(events.Any(item => item.NoticeKind == nameof(TurnNoticeKind.AttachmentsWithheld)));
        AssertEx.False(events.Any(streamEvent => streamEvent.NoticeKind == nameof(TurnNoticeKind.KnowledgeWithheld)),
            "the connection's grant stands in for AllowCloudModelAccess, so nothing was withheld");
    }

    // Regenerates a turn first answered by cloudModel, knowledge base on and AllowCloudModelAccess off; returns the rerun's context.
    private async Task<IReadOnlyList<ConversationMessageDto>> RegenerateWithKnowledgeAsync(string databaseName,
        string cloudModel,
        FakeModelTrustResolver? trustResolver,
        List<ChatStreamEvent> events,
        bool expectToolHistory)
    {
        await using var provider = await BuildProviderAsync(databaseName);
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);

        var conversation = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Regen",
            UserId = "node",
            CreatedAtUtc = 10
        });
        _ = await SeedUserTurnAsync(persistence, conversation.ConversationId, "check", 10);
        _ = await SeedAssistantTurnAsync(persistence, conversation.ConversationId, "checked", 10, "private result");
        await persistence.PersistUserMessageAsync(new NodeChatPersistUserMessageRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = Guid.NewGuid(),
            Content = "how do I restart the service?",
            CreatedAtUtc = 11
        });
        var originalId = Guid.NewGuid();
        var originalCorrelation = new NodeChatMessageCorrelation
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = Guid.NewGuid()
        };
        await persistence.CreateAssistantPlaceholderAsync(new NodeChatCreateAssistantPlaceholderRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = originalCorrelation.RequestId,
            CreatedAtUtc = 12,
            Model = cloudModel
        });
        await persistence.TerminalizeAssistantMessageAsync(new NodeChatTerminalizeMessageRequest
        {
            Correlation = originalCorrelation,
            Status = NodeChatMessageStatusValues.Completed,
            UpdatedAtUtc = 13,
            Content = "eject it",
            Model = cloudModel
        });

        var dispatcher = new RecordingWorkerEventDispatcher();
        var runner = new RegenContextCapturingRunner(dispatcher);
        var scopeFactory = CreateKnowledgeScopeFactory(KnowledgeHit("Runbook", "secret runbook body", score: 0.9));
        var files = new FakeConversationUploadedFileStore();
        files.Add(conversation.ConversationId, "receipt.md", "file receipt");
        var file = (await files.ListAsync(conversation.ConversationId, CancellationToken.None)).Single();
        var maintenance = Substitute.For<IConversationMaintenanceDispatcher>();
        var service = CreateServiceWithScopeFactory(persistence, runner, dispatcher, scopeFactory, allowCloudModelAccess: false, trustResolver, files, maintenance: maintenance);

        await foreach (var streamEvent in service.RegenerateAsync(conversation.ConversationId, originalId, useKnowledgeBase: true, attachmentFileIds: [file.FileId]))
        {
            events.Add(streamEvent);
        }

        maintenance.Received(1).Dispatch(Arg.Is<ConversationMaintenanceJob>(job => job.Kind == ConversationMaintenanceKind.Compact
                                                                                   && job.ConversationId == conversation.ConversationId
                                                                                   && job.IncludeToolHistory == expectToolHistory));
        return AssertEx.NotNull(runner.LastContext);
    }

    [Test]
    public async Task RegenerateAsync_WhenLocalDefaultOriginalAndNoChatModelInstalled_TerminalizesAsModelNotInstalled()
    {
        // Regenerating a "Local runtime default" turn (the original carried no explicit model) where the resolver finds
        // NO installed GGUF chat model must fail with FailureCategory.ModelNotInstalled — mirroring the send path — not
        // the generic Unexpected/ProviderUnreachable. The regenerate path is guarded too.
        await using var provider = await BuildProviderAsync("regeneration-no-chat-model.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);

        // Seed a completed local-default original turn: the placeholder + terminal carry NO model (request.Model null).
        var conversation = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Regen",
            UserId = "node",
            CreatedAtUtc = 10
        });
        await persistence.PersistUserMessageAsync(new NodeChatPersistUserMessageRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = Guid.NewGuid(),
            Content = "what is 2+2?",
            CreatedAtUtc = 11
        });
        var originalId = Guid.NewGuid();
        var originalCorrelation = new NodeChatMessageCorrelation
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = Guid.NewGuid()
        };
        await persistence.CreateAssistantPlaceholderAsync(new NodeChatCreateAssistantPlaceholderRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = originalCorrelation.RequestId,
            CreatedAtUtc = 12
        });
        await persistence.TerminalizeAssistantMessageAsync(new NodeChatTerminalizeMessageRequest
        {
            Correlation = originalCorrelation,
            Status = NodeChatMessageStatusValues.Completed,
            UpdatedAtUtc = 13,
            Content = "four"
        });

        var dispatcher = new RecordingWorkerEventDispatcher();
        var runner = new RegenCompletingRunner(dispatcher);
        var service = new NodeChatRegenerationService(persistence,
            new ChatInvocationStatePump(ChatPumpTestFactory.Create(persistence), TimeProvider.System),
            new ChatTurnResolver(CreateAgentDefinitionResolver(), CreateAgentDefinitionStore(), CreateOrchestrationResolver(),
                CreateModelCapabilityResolver(),
                NullLogger<ChatTurnResolver>.Instance),
            new NodeChatMutationGuard(persistence),
            new LocalChatRuntimePackageBuilder(),
            runner,
            dispatcher,
            Options.Create(new LocalChatAgentOptions()),
            StubNodeRuntimeSettings.Create().Build(),
            new NodeChatStreamCancellationRegistry(),
            CreateOfferProvider(),
            CreateDefaultAgentProvider(),
            CreateNodeSettingsStore(),
            // Resolver reports no installed GGUF chat model (null).
            CreateLocalDefaultChatModelResolver(resolved: null, echoPersistedDefault: false),
            CreateMemoryExtractionDispatcher(),
            Substitute.For<IConversationMaintenanceDispatcher>(),
            CreateTurnContextBuilder(),
            Substitute.For<IConversationSandboxStager>(),
            Options.Create(new ChatStreamBudgetOptions()),
            TimeProvider.System,
            new PermissiveToolApprovalPolicy(),
            Substitute.For<IGraphWorkflowStore>(),
            NullLogger<NodeChatRegenerationService>.Instance,
            new GpuWorkGate());

        var drained = 0;
        await foreach (var _ in service.RegenerateAsync(conversation.ConversationId, originalId))
        {
            drained++;
        }

        AssertEx.True(drained > 0, "Expected the regenerate to stream events.");
        AssertEx.NotNull(dispatcher.CurrentInvocation);
        AssertEx.Equal(FailureCategory.ModelNotInstalled, dispatcher.CurrentInvocation!.FailureCategory);
        AssertEx.Equal(InvocationStatus.Failed, dispatcher.CurrentInvocation.Status);
    }

    [Test]
    public async Task RegenerateAsync_WhenConversationBound_HydratesDefinitionPromptToolsAndVersion()
    {
        // End-to-end read-side proof: a conversation created WITH an agent_definition_id is read back through the real
        // persistence (GetConversationAsync selects the column), the resolver is consulted with that id, and the bound
        // projection reaches the regenerate runtime package. This guards the second hydration site against divergence.
        await using var provider = await BuildProviderAsync("regeneration-bound.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);
        var agentDefinitionId = Guid.NewGuid();

        var conversation = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Bound regen",
            UserId = "node",
            CreatedAtUtc = 10,
            AgentDefinitionId = agentDefinitionId
        });
        AssertEx.Equal(agentDefinitionId, conversation.AgentDefinitionId!.Value);

        await persistence.PersistUserMessageAsync(new NodeChatPersistUserMessageRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = Guid.NewGuid(),
            Content = "what is 2+2?",
            CreatedAtUtc = 11
        });
        var originalId = Guid.NewGuid();
        var originalCorrelation = new NodeChatMessageCorrelation
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = Guid.NewGuid()
        };
        await persistence.CreateAssistantPlaceholderAsync(new NodeChatCreateAssistantPlaceholderRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = originalCorrelation.RequestId,
            CreatedAtUtc = 12,
            Model = "rt:llamacpp/model-x"
        });
        await persistence.TerminalizeAssistantMessageAsync(new NodeChatTerminalizeMessageRequest
        {
            Correlation = originalCorrelation,
            Status = NodeChatMessageStatusValues.Completed,
            UpdatedAtUtc = 13,
            Content = "four",
            Model = "rt:llamacpp/model-x"
        });

        var dispatcher = new RecordingWorkerEventDispatcher();
        var runner = new RegenContextCapturingRunner(dispatcher);
        var boundTool = CreateLocalToolDto("Calculate", "{\"type\":\"object\"}");
        var resolver = Substitute.For<IAgentDefinitionResolver>();
        resolver.ResolveAsync(agentDefinitionId, Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
                .Returns(new ResolvedAgentRuntime("Bound persona prompt.", [boundTool], "qwen3:8b", "high", AgentDefinitionVersion: 9));

        var service = new NodeChatRegenerationService(persistence,
            new ChatInvocationStatePump(ChatPumpTestFactory.Create(persistence), TimeProvider.System),
            new ChatTurnResolver(resolver, CreateAgentDefinitionStore(), CreateOrchestrationResolver(), CreateModelCapabilityResolver(), NullLogger<ChatTurnResolver>.Instance),
            new NodeChatMutationGuard(persistence),
            new LocalChatRuntimePackageBuilder(),
            runner,
            dispatcher,
            Options.Create(new LocalChatAgentOptions
            {
                EnableTools = true
            }),
            StubNodeRuntimeSettings.Create().WithEnableTools(true).Build(),
            new NodeChatStreamCancellationRegistry(),
            CreateOfferProvider(CreateLocalToolDto("GetCurrentTime", "{\"type\":\"object\"}")),
            CreateDefaultAgentProvider(),
            CreateNodeSettingsStore(),
            CreateLocalDefaultChatModelResolver(),
            CreateMemoryExtractionDispatcher(),
            Substitute.For<IConversationMaintenanceDispatcher>(),
            CreateTurnContextBuilder(),
            Substitute.For<IConversationSandboxStager>(),
            Options.Create(new ChatStreamBudgetOptions()),
            TimeProvider.System,
            new PermissiveToolApprovalPolicy(),
            Substitute.For<IGraphWorkflowStore>(),
            NullLogger<NodeChatRegenerationService>.Instance,
            new GpuWorkGate());

        var drained = 0;
        await foreach (var _ in service.RegenerateAsync(conversation.ConversationId, originalId, useLocalTools: true))
        {
            drained++;
        }

        AssertEx.True(drained > 0, "Expected the regenerate to stream events.");
        // ResolvePrecedingUserTurnContent anchors the relevance-retrieval query to the user turn the
        // regenerate re-answers — here the seeded "what is 2+2?" — not just any string. This is the only direct
        // coverage of that variant-group-anchored query selection.
        await resolver.Received().ResolveAsync(agentDefinitionId, Arg.Any<string?>(), Arg.Is<string?>(query => query == "what is 2+2?"), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(),
            Arg.Any<CancellationToken>());
        AssertEx.Equal("Bound persona prompt.", runner.LastSystemPrompt);
        AssertEx.Equal(expected: 9, runner.LastAgentDefinitionVersion);
        AssertEx.Equal("high", runner.LastReasoningEffort);
        AssertEx.Equal(expected: 1, runner.LastAllowedTools.Count);
        AssertEx.Equal("Calculate", runner.LastAllowedTools[0].Name);
        AssertEx.True(runner.LastOrchestrationSpec is null, "A single-agent regenerate must carry no orchestration spec.");
    }

    [Test]
    public async Task RegenerateAsync_WhenConversationPlain_RerunsWithoutAgentToolsOrKnowledge()
    {
        // A plain conversation reruns plain even though its bound agent and the Default Assistant both resolve: the custom
        // prompt verbatim, no tools despite the toggle, no knowledge grounding, and the resolver is never consulted.
        await using var provider = await BuildProviderAsync("regeneration-plain.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);
        var (conversation, originalId) = await SeedCompletedOriginalAsync(persistence);
        await persistence.SetConversationPlainAsync(new NodeChatSetConversationPlainRequest
        {
            ConversationId = conversation.ConversationId,
            IsPlain = true,
            PlainSystemPrompt = "Plain lab prompt.",
            UpdatedAtUtc = 14
        });

        var dispatcher = new RecordingWorkerEventDispatcher();
        var runner = new RegenContextCapturingRunner(dispatcher);
        var defaultAgentId = Guid.NewGuid();
        var resolver = Substitute.For<IAgentDefinitionResolver>();
        resolver.ResolveAsync(Arg.Any<Guid?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
                .Returns(new ResolvedAgentRuntime("Persona prompt.", [CreateLocalToolDto("Calculate", "{\"type\":\"object\"}")], ModelProfile: null, ReasoningEffort: null,
                    AgentDefinitionVersion: 3));
        var turnContextBuilder = Substitute.For<IChatTurnContextBuilder>();

        var service = new NodeChatRegenerationService(persistence,
            new ChatInvocationStatePump(ChatPumpTestFactory.Create(persistence), TimeProvider.System),
            new ChatTurnResolver(resolver, CreateAgentDefinitionStore(), CreateOrchestrationResolver(), CreateModelCapabilityResolver(), NullLogger<ChatTurnResolver>.Instance),
            new NodeChatMutationGuard(persistence),
            new LocalChatRuntimePackageBuilder(),
            runner,
            dispatcher,
            Options.Create(new LocalChatAgentOptions
            {
                EnableTools = true
            }),
            StubNodeRuntimeSettings.Create().WithEnableTools(true).Build(),
            new NodeChatStreamCancellationRegistry(),
            CreateOfferProvider(CreateLocalToolDto("GetCurrentTime", "{\"type\":\"object\"}")),
            CreateDefaultAgentProvider(defaultAgentId),
            CreateNodeSettingsStore(),
            CreateLocalDefaultChatModelResolver(),
            CreateMemoryExtractionDispatcher(),
            Substitute.For<IConversationMaintenanceDispatcher>(),
            turnContextBuilder,
            Substitute.For<IConversationSandboxStager>(),
            Options.Create(new ChatStreamBudgetOptions()),
            TimeProvider.System,
            new PermissiveToolApprovalPolicy(),
            Substitute.For<IGraphWorkflowStore>(),
            NullLogger<NodeChatRegenerationService>.Instance,
            new GpuWorkGate());

        var drained = 0;
        await foreach (var _ in service.RegenerateAsync(conversation.ConversationId, originalId, useLocalTools: true, useKnowledgeBase: true))
        {
            drained++;
        }

        AssertEx.True(drained > 0, "Expected the regenerate to stream events.");
        AssertEx.Equal("Plain lab prompt.", runner.LastSystemPrompt);
        AssertEx.Empty(runner.LastAllowedTools, "A plain rerun offers no tools.");
        await resolver.DidNotReceiveWithAnyArgs().ResolveAsync(default(Guid?), default, default, default, default, default, default);
        await turnContextBuilder.DidNotReceiveWithAnyArgs().BuildKnowledgeContextAsync(default!, default!, default, default);
    }

    [Test]
    public async Task Regenerate_WhenOriginalCarriesConcreteModel_SuppressesAgentPin_StampsOriginalModel()
    {
        // Parity with the send path: the original turn recorded a CONCRETE model ("rt:llamacpp/model-x") — an explicit user pick —
        // while the bound agent pins its own ModelProfile ("gemma3:4b"). The explicit pick must win over the pin for
        // BOTH the rerun (package model) AND the variant's persisted attribution, and the resolver is told
        // honorModelProfile=false. The resolver mock mirrors the real resolver: a suppressed pin projects a null
        // ModelProfile so `resolved?.ModelProfile ?? activeModel` yields the original model.
        const string originalModel = "rt:llamacpp/model-x";
        await using var provider = await BuildProviderAsync("regeneration-effective-model.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);
        var agentDefinitionId = Guid.NewGuid();

        var conversation = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Effective-model regen",
            UserId = "node",
            CreatedAtUtc = 10,
            AgentDefinitionId = agentDefinitionId
        });
        await persistence.PersistUserMessageAsync(new NodeChatPersistUserMessageRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = Guid.NewGuid(),
            Content = "what is 2+2?",
            CreatedAtUtc = 11
        });
        var originalId = Guid.NewGuid();
        var originalCorrelation = new NodeChatMessageCorrelation
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = Guid.NewGuid()
        };
        await persistence.CreateAssistantPlaceholderAsync(new NodeChatCreateAssistantPlaceholderRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = originalCorrelation.RequestId,
            CreatedAtUtc = 12,
            Model = originalModel
        });
        await persistence.TerminalizeAssistantMessageAsync(new NodeChatTerminalizeMessageRequest
        {
            Correlation = originalCorrelation,
            Status = NodeChatMessageStatusValues.Completed,
            UpdatedAtUtc = 13,
            Content = "four",
            Model = originalModel
        });

        var dispatcher = new RecordingWorkerEventDispatcher();
        var runner = new RegenContextCapturingRunner(dispatcher);
        var resolver = Substitute.For<IAgentDefinitionResolver>();
        resolver.ResolveAsync(agentDefinitionId, Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
                .Returns(callInfo =>
                {
                    var honorModelProfile = callInfo.ArgAt<bool>(4);
                    return new ResolvedAgentRuntime("Pinned persona.", [], honorModelProfile ? "gemma3:4b" : null, ReasoningEffort: null, AgentDefinitionVersion: 9, agentDefinitionId, "Pinned Agent");
                });

        var service = new NodeChatRegenerationService(persistence,
            new ChatInvocationStatePump(ChatPumpTestFactory.Create(persistence), TimeProvider.System),
            new ChatTurnResolver(resolver, CreateAgentDefinitionStore(), CreateOrchestrationResolver(), CreateModelCapabilityResolver(), NullLogger<ChatTurnResolver>.Instance),
            new NodeChatMutationGuard(persistence),
            new LocalChatRuntimePackageBuilder(),
            runner,
            dispatcher,
            Options.Create(new LocalChatAgentOptions()),
            StubNodeRuntimeSettings.Create().Build(),
            new NodeChatStreamCancellationRegistry(),
            CreateOfferProvider(),
            CreateDefaultAgentProvider(),
            CreateNodeSettingsStore(),
            CreateLocalDefaultChatModelResolver(),
            CreateMemoryExtractionDispatcher(),
            Substitute.For<IConversationMaintenanceDispatcher>(),
            CreateTurnContextBuilder(),
            Substitute.For<IConversationSandboxStager>(),
            Options.Create(new ChatStreamBudgetOptions()),
            TimeProvider.System,
            new PermissiveToolApprovalPolicy(),
            Substitute.For<IGraphWorkflowStore>(),
            NullLogger<NodeChatRegenerationService>.Instance,
            new GpuWorkGate());

        var newVariantId = Guid.Empty;
        await foreach (var streamEvent in service.RegenerateAsync(conversation.ConversationId, originalId))
        {
            if (streamEvent.Type == ChatStreamEventTypes.AssistantPending)
            {
                newVariantId = streamEvent.MessageId;
            }
        }

        // The rerun executed on the original's explicit model, not the agent's pin.
        AssertEx.Equal(originalModel, runner.LastModelProfile);
        // The resolver was told to suppress the pin.
        await resolver.Received().ResolveAsync(agentDefinitionId, Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Is<bool>(honor => !honor), Arg.Any<bool>(),
            Arg.Any<CancellationToken>());
        // The persisted variant's attribution reflects the model that actually reran.
        var loaded = AssertEx.NotNull(await persistence.GetConversationAsync(conversation.ConversationId));
        var variant = loaded.Messages.Single(message => message.MessageId == newVariantId);
        AssertEx.Equal(originalModel, variant.Model);
    }

    [Test]
    public async Task Regenerate_ReusesOriginalTurnAgent()
    {
        // The regenerate reuses the ORIGINAL turn's recorded agent, NOT the conversation binding. The conversation is
        // bound to one agent; the original assistant turn was produced by a DIFFERENT agent (stamped on its metadata).
        // The resolver must be consulted with the original's agent id, and the variant must be stamped with the
        // re-resolved agent's name.
        await using var provider = await BuildProviderAsync("regeneration-reuses-original-agent.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);
        var conversationAgentId = Guid.NewGuid();
        var originalTurnAgentId = Guid.NewGuid();

        var conversation = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Reuse original agent",
            UserId = "node",
            CreatedAtUtc = 10,
            AgentDefinitionId = conversationAgentId
        });
        await persistence.PersistUserMessageAsync(new NodeChatPersistUserMessageRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = Guid.NewGuid(),
            Content = "what is 2+2?",
            CreatedAtUtc = 11
        });
        var originalId = Guid.NewGuid();
        var originalCorrelation = new NodeChatMessageCorrelation
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = Guid.NewGuid()
        };
        // The original assistant turn carries its own agent attribution (stamped at its send time).
        await persistence.CreateAssistantPlaceholderAsync(new NodeChatCreateAssistantPlaceholderRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = originalCorrelation.RequestId,
            CreatedAtUtc = 12,
            Model = "rt:llamacpp/model-x",
            AgentDefinitionId = originalTurnAgentId,
            AgentName = "Original Agent"
        });
        await persistence.TerminalizeAssistantMessageAsync(new NodeChatTerminalizeMessageRequest
        {
            Correlation = originalCorrelation,
            Status = NodeChatMessageStatusValues.Completed,
            UpdatedAtUtc = 13,
            Content = "four",
            Model = "rt:llamacpp/model-x"
        });

        var dispatcher = new RecordingWorkerEventDispatcher();
        var runner = new RegenContextCapturingRunner(dispatcher);
        var resolver = Substitute.For<IAgentDefinitionResolver>();
        // The agent was renamed since the original turn — the re-resolve picks up the fresh name.
        resolver.ResolveAsync(originalTurnAgentId, Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
                .Returns(new ResolvedAgentRuntime("Original persona.", [], "rt:llamacpp/model-x", ReasoningEffort: null, AgentDefinitionVersion: 5, originalTurnAgentId, "Renamed Original Agent"));

        var service = new NodeChatRegenerationService(persistence,
            new ChatInvocationStatePump(ChatPumpTestFactory.Create(persistence), TimeProvider.System),
            new ChatTurnResolver(resolver, CreateAgentDefinitionStore(), CreateOrchestrationResolver(), CreateModelCapabilityResolver(), NullLogger<ChatTurnResolver>.Instance),
            new NodeChatMutationGuard(persistence),
            new LocalChatRuntimePackageBuilder(),
            runner,
            dispatcher,
            Options.Create(new LocalChatAgentOptions()),
            StubNodeRuntimeSettings.Create().Build(),
            new NodeChatStreamCancellationRegistry(),
            CreateOfferProvider(),
            CreateDefaultAgentProvider(),
            CreateNodeSettingsStore(),
            CreateLocalDefaultChatModelResolver(),
            CreateMemoryExtractionDispatcher(),
            Substitute.For<IConversationMaintenanceDispatcher>(),
            CreateTurnContextBuilder(),
            Substitute.For<IConversationSandboxStager>(),
            Options.Create(new ChatStreamBudgetOptions()),
            TimeProvider.System,
            new PermissiveToolApprovalPolicy(),
            Substitute.For<IGraphWorkflowStore>(),
            NullLogger<NodeChatRegenerationService>.Instance,
            new GpuWorkGate());

        var newVariantId = Guid.Empty;
        await foreach (var streamEvent in service.RegenerateAsync(conversation.ConversationId, originalId))
        {
            if (streamEvent.Type == ChatStreamEventTypes.AssistantPending)
            {
                newVariantId = streamEvent.MessageId;
            }
        }

        // The original turn's agent drove the resolve, NOT the conversation binding.
        await resolver.Received().ResolveAsync(originalTurnAgentId, Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await resolver.DidNotReceive().ResolveAsync(conversationAgentId, Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());

        // The regenerated variant is stamped with the FRESH (re-resolved) agent name + the agent id.
        var loaded = AssertEx.NotNull(await persistence.GetConversationAsync(conversation.ConversationId));
        var variant = loaded.Messages.Single(message => message.MessageId == newVariantId);
        AssertEx.Equal(originalTurnAgentId, variant.AgentDefinitionId);
        AssertEx.Equal("Renamed Original Agent", variant.AgentName);
    }

    [Test]
    public async Task RegenerateAsync_WhenBoundToOrchestrator_CarriesOrchestrationSpecOnPackage()
    {
        // Orchestrator hydration symmetry: a regenerated turn on a conversation bound to a Kind=Orchestrator definition must
        // carry the SAME orchestration spec a fresh send would — a missed hydration here would make reruns diverge.
        await using var provider = await BuildProviderAsync("regeneration-orchestrator.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);
        var agentDefinitionId = Guid.NewGuid();

        var conversation = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Orchestrated regen",
            UserId = "node",
            CreatedAtUtc = 10,
            AgentDefinitionId = agentDefinitionId
        });
        await persistence.PersistUserMessageAsync(new NodeChatPersistUserMessageRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = Guid.NewGuid(),
            Content = "what is 2+2?",
            CreatedAtUtc = 11
        });
        var originalId = Guid.NewGuid();
        var originalCorrelation = new NodeChatMessageCorrelation
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = Guid.NewGuid()
        };
        await persistence.CreateAssistantPlaceholderAsync(new NodeChatCreateAssistantPlaceholderRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = originalCorrelation.RequestId,
            CreatedAtUtc = 12,
            Model = "rt:llamacpp/model-x"
        });
        await persistence.TerminalizeAssistantMessageAsync(new NodeChatTerminalizeMessageRequest
        {
            Correlation = originalCorrelation,
            Status = NodeChatMessageStatusValues.Completed,
            UpdatedAtUtc = 13,
            Content = "four",
            Model = "rt:llamacpp/model-x"
        });

        var dispatcher = new RecordingWorkerEventDispatcher();
        var runner = new RegenContextCapturingRunner(dispatcher);

        var store = Substitute.For<IAgentDefinitionStore>();
        store.GetByIdAsync(agentDefinitionId, Arg.Any<CancellationToken>()).Returns(CreateOrchestratorRecord(agentDefinitionId));
        // The chat-turn resolver now gates the orchestration reload on the resolved runtime's Kind (it reuses the
        // definition the resolver already loaded), so the resolver must surface Kind=Orchestrator for this bound agent.
        var agentDefinitionResolver = Substitute.For<IAgentDefinitionResolver>();
        agentDefinitionResolver.ResolveAsync(Arg.Any<Guid?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
                               .Returns(new ResolvedAgentRuntime("Orchestrator persona.", [], ModelProfile: null, ReasoningEffort: null, AgentDefinitionVersion: 4,
                                   agentDefinitionId, "Orchestrator", Kind: AgentDefinitionKind.Orchestrator));
        var orchestrationResolver = Substitute.For<IOrchestrationResolver>();
        var spec = CreateSampleSpec();
        orchestrationResolver.ResolveAsync(Arg.Any<AgentDefinitionRecord>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
                             .Returns(OrchestrationResolution.Compiled(new ResolvedOrchestration
                             {
                                 Spec = spec,
                                 ResolvedSystemPrompt = "Orchestrator prompt.",
                                 ModelProfile = "qwen3:8b",
                                 ReasoningEffort = null,
                                 AgentDefinitionVersion = 4,
                                 AnyParticipantNeedsCloudDataSwitch = false,
                                 FirstUngrantedCloudParticipantModel = null
                             }));

        var service = new NodeChatRegenerationService(persistence,
            new ChatInvocationStatePump(ChatPumpTestFactory.Create(persistence), TimeProvider.System),
            new ChatTurnResolver(agentDefinitionResolver, store, orchestrationResolver, CreateModelCapabilityResolver(), NullLogger<ChatTurnResolver>.Instance),
            new NodeChatMutationGuard(persistence),
            new LocalChatRuntimePackageBuilder(),
            runner,
            dispatcher,
            Options.Create(new LocalChatAgentOptions()),
            StubNodeRuntimeSettings.Create().Build(),
            new NodeChatStreamCancellationRegistry(),
            CreateOfferProvider(),
            CreateDefaultAgentProvider(),
            CreateNodeSettingsStore(),
            CreateLocalDefaultChatModelResolver(),
            CreateMemoryExtractionDispatcher(),
            Substitute.For<IConversationMaintenanceDispatcher>(),
            CreateTurnContextBuilder(),
            Substitute.For<IConversationSandboxStager>(),
            Options.Create(new ChatStreamBudgetOptions()),
            TimeProvider.System,
            new PermissiveToolApprovalPolicy(),
            Substitute.For<IGraphWorkflowStore>(),
            NullLogger<NodeChatRegenerationService>.Instance,
            new GpuWorkGate());

        var drained = 0;
        await foreach (var _ in service.RegenerateAsync(conversation.ConversationId, originalId))
        {
            drained++;
        }

        AssertEx.True(drained > 0, "Expected the regenerate to stream events.");
        AssertEx.NotNull(runner.LastOrchestrationSpec);
        AssertEx.Equal(spec.TriageParticipantKey, runner.LastOrchestrationSpec!.TriageParticipantKey);
        AssertEx.Equal(expected: 2, runner.LastOrchestrationSpec.Participants.Count);
    }

    [Test]
    public async Task RegenerateAsync_WhenOrchestrationParticipantsLostToolsToTheCloudSwitches_EmitsOneNoticeEvenWithoutAToolRequest()
    {
        // Send/regenerate parity for the orchestration case: participants' list, not the orchestrator's, and no tool request needed.
        await using var provider = await BuildProviderAsync("regeneration-orchestration-cloud-tools-withheld.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);
        var agentDefinitionId = Guid.NewGuid();
        var conversation = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Orchestrated cloud tools regen",
            UserId = "node",
            CreatedAtUtc = 10,
            AgentDefinitionId = agentDefinitionId
        });
        _ = await SeedUserTurnAsync(persistence, conversation.ConversationId, "check", 10);
        _ = await SeedAssistantTurnAsync(persistence, conversation.ConversationId, "checked", 10, "private result");
        _ = await SeedUserTurnAsync(persistence, conversation.ConversationId, "what is 2+2?", 11);
        var originalId = await SeedAssistantTurnAsync(persistence, conversation.ConversationId, "four", 12);

        var dispatcher = new RecordingWorkerEventDispatcher();
        var runner = new RegenContextCapturingRunner(dispatcher);
        var store = Substitute.For<IAgentDefinitionStore>();
        store.GetByIdAsync(agentDefinitionId, Arg.Any<CancellationToken>()).Returns(CreateOrchestratorRecord(agentDefinitionId));
        var agentDefinitionResolver = Substitute.For<IAgentDefinitionResolver>();
        agentDefinitionResolver.ResolveAsync(Arg.Any<Guid?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
                               .Returns(new ResolvedAgentRuntime("Orchestrator persona.", [], ModelProfile: null, ReasoningEffort: null, AgentDefinitionVersion: 4,
                                   agentDefinitionId, "Orchestrator", Kind: AgentDefinitionKind.Orchestrator,
                                   CloudWithheldTools:
                                   [
                                       new CloudWithheldTool
                                       {
                                           Name = "spawn_subagent",
                                           Switch = CloudToolSwitch.SubAgents
                                       }
                                   ]));
        var orchestrationResolver = Substitute.For<IOrchestrationResolver>();
        orchestrationResolver.ResolveAsync(Arg.Any<AgentDefinitionRecord>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
                             .Returns(OrchestrationResolution.Compiled(new ResolvedOrchestration
                             {
                                 Spec = CreateSampleSpec(),
                                 ResolvedSystemPrompt = "Orchestrator prompt.",
                                 ModelProfile = "rt:llamacpp/model-x",
                                 ReasoningEffort = null,
                                 AgentDefinitionVersion = 4,
                                 AnyParticipantNeedsCloudDataSwitch = true,
                                 FirstUngrantedCloudParticipantModel = "azure-specialist-deploy",
                                 CloudWithheldTools =
                                 [
                                     new CloudWithheldTool
                                     {
                                         Name = "mcp__weather__get_forecast",
                                         Switch = CloudToolSwitch.McpTools
                                     }
                                 ]
                             }));

        var service = new NodeChatRegenerationService(persistence,
            new ChatInvocationStatePump(ChatPumpTestFactory.Create(persistence), TimeProvider.System),
            new ChatTurnResolver(agentDefinitionResolver, store, orchestrationResolver, CreateModelCapabilityResolver(), NullLogger<ChatTurnResolver>.Instance),
            new NodeChatMutationGuard(persistence),
            new LocalChatRuntimePackageBuilder(),
            runner,
            dispatcher,
            Options.Create(new LocalChatAgentOptions()),
            StubNodeRuntimeSettings.Create().WithAllowCloudModelAccess(false).Build(),
            new NodeChatStreamCancellationRegistry(),
            CreateOfferProvider(),
            CreateDefaultAgentProvider(),
            CreateNodeSettingsStore(),
            CreateLocalDefaultChatModelResolver(),
            CreateMemoryExtractionDispatcher(),
            Substitute.For<IConversationMaintenanceDispatcher>(),
            CreateTurnContextBuilder(),
            Substitute.For<IConversationSandboxStager>(),
            Options.Create(new ChatStreamBudgetOptions()),
            TimeProvider.System,
            new PermissiveToolApprovalPolicy(),
            Substitute.For<IGraphWorkflowStore>(),
            NullLogger<NodeChatRegenerationService>.Instance,
            new GpuWorkGate());

        var events = new List<ChatStreamEvent>();
        await foreach (var streamEvent in service.RegenerateAsync(conversation.ConversationId, originalId, useLocalTools: false))
        {
            events.Add(streamEvent);
        }

        AssertEx.NotNull(runner.LastOrchestrationSpec);
        AssertEx.True(AssertEx.NotNull(runner.LastContext).All(message => message.ToolExchanges is null));
        AssertEx.ContainsSingle(events, item => item.NoticeKind == nameof(TurnNoticeKind.ToolHistoryWithheld));
        // One entry per notice, so this pins both "exactly one" and its Detail.
        var noticeDetails = events.Where(static streamEvent => streamEvent.Type == ChatStreamEventTypes.AssistantNotice
                                                               && streamEvent.NoticeKind == nameof(TurnNoticeKind.CloudToolsWithheld))
                                  .Select(static streamEvent => $"[{streamEvent.NoticeDetail}]");
        AssertEx.Equal("[mcp-tools]", string.Concat(noticeDetails));
    }

    [Test]
    public async Task RegenerateAsync_WhenOrchestrationDegrades_EmitsNoticeNamingTheReason()
    {
        // Send/regenerate parity: a rerun whose orchestration does not compile must tell the operator why, exactly as
        // the send path does — otherwise the same silent degrade reappears on every regenerate.
        await using var provider = await BuildProviderAsync("regeneration-orchestrator-degraded.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);
        var agentDefinitionId = Guid.NewGuid();

        var conversation = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Degraded regen",
            UserId = "node",
            CreatedAtUtc = 10,
            AgentDefinitionId = agentDefinitionId
        });
        await persistence.PersistUserMessageAsync(new NodeChatPersistUserMessageRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = Guid.NewGuid(),
            Content = "what is 2+2?",
            CreatedAtUtc = 11
        });
        var originalId = Guid.NewGuid();
        var originalCorrelation = new NodeChatMessageCorrelation
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = Guid.NewGuid()
        };
        await persistence.CreateAssistantPlaceholderAsync(new NodeChatCreateAssistantPlaceholderRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = originalCorrelation.RequestId,
            CreatedAtUtc = 12,
            Model = "rt:llamacpp/model-x"
        });
        await persistence.TerminalizeAssistantMessageAsync(new NodeChatTerminalizeMessageRequest
        {
            Correlation = originalCorrelation,
            Status = NodeChatMessageStatusValues.Completed,
            UpdatedAtUtc = 13,
            Content = "four",
            Model = "rt:llamacpp/model-x"
        });

        var dispatcher = new RecordingWorkerEventDispatcher();
        var runner = new RegenContextCapturingRunner(dispatcher);

        var store = Substitute.For<IAgentDefinitionStore>();
        store.GetByIdAsync(agentDefinitionId, Arg.Any<CancellationToken>()).Returns(CreateOrchestratorRecord(agentDefinitionId));
        var agentDefinitionResolver = Substitute.For<IAgentDefinitionResolver>();
        agentDefinitionResolver.ResolveAsync(Arg.Any<Guid?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
                               .Returns(new ResolvedAgentRuntime("Orchestrator persona.", [], ModelProfile: null, ReasoningEffort: null, AgentDefinitionVersion: 4,
                                   agentDefinitionId, "Orchestrator", Kind: AgentDefinitionKind.Orchestrator));
        var orchestrationResolver = Substitute.For<IOrchestrationResolver>();
        orchestrationResolver.ResolveAsync(Arg.Any<AgentDefinitionRecord>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
                             .Returns(OrchestrationResolution.Degraded(OrchestrationDegradationReason.ModelNotToolCapable, "the model for this turn cannot call tools"));

        var service = new NodeChatRegenerationService(persistence,
            new ChatInvocationStatePump(ChatPumpTestFactory.Create(persistence), TimeProvider.System),
            new ChatTurnResolver(agentDefinitionResolver, store, orchestrationResolver, CreateModelCapabilityResolver(), NullLogger<ChatTurnResolver>.Instance),
            new NodeChatMutationGuard(persistence),
            new LocalChatRuntimePackageBuilder(),
            runner,
            dispatcher,
            Options.Create(new LocalChatAgentOptions()),
            StubNodeRuntimeSettings.Create().Build(),
            new NodeChatStreamCancellationRegistry(),
            CreateOfferProvider(),
            CreateDefaultAgentProvider(),
            CreateNodeSettingsStore(),
            CreateLocalDefaultChatModelResolver(),
            CreateMemoryExtractionDispatcher(),
            Substitute.For<IConversationMaintenanceDispatcher>(),
            CreateTurnContextBuilder(),
            Substitute.For<IConversationSandboxStager>(),
            Options.Create(new ChatStreamBudgetOptions()),
            TimeProvider.System,
            new PermissiveToolApprovalPolicy(),
            Substitute.For<IGraphWorkflowStore>(),
            NullLogger<NodeChatRegenerationService>.Instance,
            new GpuWorkGate());

        var events = new List<ChatStreamEvent>();
        await foreach (var streamEvent in service.RegenerateAsync(conversation.ConversationId, originalId))
        {
            events.Add(streamEvent);
        }

        AssertEx.True(runner.LastOrchestrationSpec is null, "a degraded resolution must leave the rerun single-agent.");
        var notice = events.First(streamEvent => streamEvent.NoticeKind == nameof(TurnNoticeKind.OrchestrationDegraded));
        AssertEx.Contains(notice.NoticeMessage, "the model for this turn cannot call tools");
        AssertEx.Contains(notice.NoticeMessage, "ran as a single agent");
    }

    [Test]
    public async Task RegenerateAsync_WhenAgentPlaybookWithheld_EmitsOnePlaybookWithheldNoticeNamingTheModel()
    {
        // Send/regenerate parity: a rerun that withholds playbook memory from a cloud model says so, exactly as the send
        // path does. A DEGRADED orchestrator runs its own persona, so its own flag is the one reported.
        await using var provider = await BuildProviderAsync("regeneration-playbook-withheld.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);
        var agentDefinitionId = Guid.NewGuid();

        var conversation = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Playbook regen",
            UserId = "node",
            CreatedAtUtc = 10,
            AgentDefinitionId = agentDefinitionId
        });
        await persistence.PersistUserMessageAsync(new NodeChatPersistUserMessageRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = Guid.NewGuid(),
            Content = "what is 2+2?",
            CreatedAtUtc = 11
        });
        var originalId = Guid.NewGuid();
        var originalCorrelation = new NodeChatMessageCorrelation
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = Guid.NewGuid()
        };
        await persistence.CreateAssistantPlaceholderAsync(new NodeChatCreateAssistantPlaceholderRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = originalCorrelation.RequestId,
            CreatedAtUtc = 12,
            Model = "rt:llamacpp/model-x"
        });
        await persistence.TerminalizeAssistantMessageAsync(new NodeChatTerminalizeMessageRequest
        {
            Correlation = originalCorrelation,
            Status = NodeChatMessageStatusValues.Completed,
            UpdatedAtUtc = 13,
            Content = "four",
            Model = "rt:llamacpp/model-x"
        });

        var dispatcher = new RecordingWorkerEventDispatcher();
        var runner = new RegenContextCapturingRunner(dispatcher);

        var store = Substitute.For<IAgentDefinitionStore>();
        store.GetByIdAsync(agentDefinitionId, Arg.Any<CancellationToken>()).Returns(CreateOrchestratorRecord(agentDefinitionId));
        var agentDefinitionResolver = Substitute.For<IAgentDefinitionResolver>();
        agentDefinitionResolver.ResolveAsync(Arg.Any<Guid?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
                               .Returns(new ResolvedAgentRuntime("Orchestrator persona.", [], ModelProfile: "qwen3:8b", ReasoningEffort: null, AgentDefinitionVersion: 4,
                                   agentDefinitionId, "Orchestrator", Kind: AgentDefinitionKind.Orchestrator, PlaybookWithheld: true));
        var orchestrationResolver = Substitute.For<IOrchestrationResolver>();
        orchestrationResolver.ResolveAsync(Arg.Any<AgentDefinitionRecord>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
                             .Returns(OrchestrationResolution.Degraded(OrchestrationDegradationReason.ModelNotToolCapable, "the model for this turn cannot call tools"));

        var service = new NodeChatRegenerationService(persistence,
            new ChatInvocationStatePump(ChatPumpTestFactory.Create(persistence), TimeProvider.System),
            new ChatTurnResolver(agentDefinitionResolver, store, orchestrationResolver, CreateModelCapabilityResolver(), NullLogger<ChatTurnResolver>.Instance),
            new NodeChatMutationGuard(persistence),
            new LocalChatRuntimePackageBuilder(),
            runner,
            dispatcher,
            Options.Create(new LocalChatAgentOptions()),
            StubNodeRuntimeSettings.Create().Build(),
            new NodeChatStreamCancellationRegistry(),
            CreateOfferProvider(),
            CreateDefaultAgentProvider(),
            CreateNodeSettingsStore(),
            CreateLocalDefaultChatModelResolver(),
            CreateMemoryExtractionDispatcher(),
            Substitute.For<IConversationMaintenanceDispatcher>(),
            CreateTurnContextBuilder(),
            Substitute.For<IConversationSandboxStager>(),
            Options.Create(new ChatStreamBudgetOptions()),
            TimeProvider.System,
            new PermissiveToolApprovalPolicy(),
            Substitute.For<IGraphWorkflowStore>(),
            NullLogger<NodeChatRegenerationService>.Instance,
            new GpuWorkGate());

        var events = new List<ChatStreamEvent>();
        await foreach (var streamEvent in service.RegenerateAsync(conversation.ConversationId, originalId))
        {
            events.Add(streamEvent);
        }

        AssertEx.ContainsSingle(events,
            streamEvent => streamEvent.Type == ChatStreamEventTypes.AssistantNotice && streamEvent.NoticeKind == nameof(TurnNoticeKind.PlaybookWithheld),
            "a rerun raises at most one playbook-withheld notice");
        AssertEx.Equal("qwen3:8b", events.First(streamEvent => streamEvent.NoticeKind == nameof(TurnNoticeKind.PlaybookWithheld)).NoticeDetail);
    }

    [Test]
    public async Task RegenerateAsync_WhenTheBoundAgentDefinitionIsGone_EmitsOneAgentUnavailableNotice()
    {
        // Send/regenerate parity: a rerun of a conversation whose bound agent was deleted says so.
        await using var provider = await BuildProviderAsync("regeneration-agent-unavailable.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);
        var agentDefinitionId = Guid.NewGuid();

        var conversation = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Deleted agent regen",
            UserId = "node",
            CreatedAtUtc = 10,
            AgentDefinitionId = agentDefinitionId
        });
        await persistence.PersistUserMessageAsync(new NodeChatPersistUserMessageRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = Guid.NewGuid(),
            Content = "what is 2+2?",
            CreatedAtUtc = 11
        });
        var originalId = Guid.NewGuid();
        var originalCorrelation = new NodeChatMessageCorrelation
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = Guid.NewGuid()
        };
        await persistence.CreateAssistantPlaceholderAsync(new NodeChatCreateAssistantPlaceholderRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = originalCorrelation.RequestId,
            CreatedAtUtc = 12,
            Model = "rt:llamacpp/model-x"
        });
        await persistence.TerminalizeAssistantMessageAsync(new NodeChatTerminalizeMessageRequest
        {
            Correlation = originalCorrelation,
            Status = NodeChatMessageStatusValues.Completed,
            UpdatedAtUtc = 13,
            Content = "four",
            Model = "rt:llamacpp/model-x"
        });

        var dispatcher = new RecordingWorkerEventDispatcher();
        var runner = new RegenContextCapturingRunner(dispatcher);

        var store = Substitute.For<IAgentDefinitionStore>();
        var agentDefinitionResolver = Substitute.For<IAgentDefinitionResolver>();
        agentDefinitionResolver.ResolveAsync(Arg.Any<Guid?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
                               .Returns((ResolvedAgentRuntime?)null);
        var orchestrationResolver = Substitute.For<IOrchestrationResolver>();

        var service = new NodeChatRegenerationService(persistence,
            new ChatInvocationStatePump(ChatPumpTestFactory.Create(persistence), TimeProvider.System),
            new ChatTurnResolver(agentDefinitionResolver, store, orchestrationResolver, CreateModelCapabilityResolver(), NullLogger<ChatTurnResolver>.Instance),
            new NodeChatMutationGuard(persistence),
            new LocalChatRuntimePackageBuilder(),
            runner,
            dispatcher,
            Options.Create(new LocalChatAgentOptions()),
            StubNodeRuntimeSettings.Create().Build(),
            new NodeChatStreamCancellationRegistry(),
            CreateOfferProvider(),
            CreateDefaultAgentProvider(),
            CreateNodeSettingsStore(),
            CreateLocalDefaultChatModelResolver(),
            CreateMemoryExtractionDispatcher(),
            Substitute.For<IConversationMaintenanceDispatcher>(),
            CreateTurnContextBuilder(),
            Substitute.For<IConversationSandboxStager>(),
            Options.Create(new ChatStreamBudgetOptions()),
            TimeProvider.System,
            new PermissiveToolApprovalPolicy(),
            Substitute.For<IGraphWorkflowStore>(),
            NullLogger<NodeChatRegenerationService>.Instance,
            new GpuWorkGate());

        var events = new List<ChatStreamEvent>();
        await foreach (var streamEvent in service.RegenerateAsync(conversation.ConversationId, originalId))
        {
            events.Add(streamEvent);
        }

        AssertEx.ContainsSingle(events,
            streamEvent => streamEvent.Type == ChatStreamEventTypes.AssistantNotice && streamEvent.NoticeKind == nameof(TurnNoticeKind.AgentUnavailable),
            "a rerun raises one agent-unavailable notice");
        AssertEx.Equal(agentDefinitionId.ToString(), events.First(streamEvent => streamEvent.NoticeKind == nameof(TurnNoticeKind.AgentUnavailable)).NoticeDetail);
    }

    [Test]
    public async Task RegenerateAsync_WhenConversationUnbound_RegeneratesWithDefaultPromptAndVersion()
    {
        // Parity with the stream-side unbound test (NodeChatStreamServiceTests): an unbound conversation must
        // regenerate with today's literals — the embedded LoadResolvedSystemPrompt and AgentDefinitionVersion 1 — and
        // the resolver must be consulted with a NULL binding (the default-persona contract).
        await using var provider = await BuildProviderAsync("regeneration-unbound.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);

        var conversation = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Unbound regen",
            UserId = "node",
            CreatedAtUtc = 10
        });
        AssertEx.True(conversation.AgentDefinitionId is null, "The seeded conversation must be unbound.");

        await persistence.PersistUserMessageAsync(new NodeChatPersistUserMessageRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = Guid.NewGuid(),
            Content = "what is 2+2?",
            CreatedAtUtc = 11
        });
        var originalId = Guid.NewGuid();
        var originalCorrelation = new NodeChatMessageCorrelation
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = Guid.NewGuid()
        };
        await persistence.CreateAssistantPlaceholderAsync(new NodeChatCreateAssistantPlaceholderRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = originalCorrelation.RequestId,
            CreatedAtUtc = 12,
            Model = "rt:llamacpp/model-x"
        });
        await persistence.TerminalizeAssistantMessageAsync(new NodeChatTerminalizeMessageRequest
        {
            Correlation = originalCorrelation,
            Status = NodeChatMessageStatusValues.Completed,
            UpdatedAtUtc = 13,
            Content = "four",
            Model = "rt:llamacpp/model-x"
        });

        var dispatcher = new RecordingWorkerEventDispatcher();
        var runner = new RegenContextCapturingRunner(dispatcher);
        var resolver = CreateAgentDefinitionResolver();

        var service = new NodeChatRegenerationService(persistence,
            new ChatInvocationStatePump(ChatPumpTestFactory.Create(persistence), TimeProvider.System),
            new ChatTurnResolver(resolver, CreateAgentDefinitionStore(), CreateOrchestrationResolver(), CreateModelCapabilityResolver(), NullLogger<ChatTurnResolver>.Instance),
            new NodeChatMutationGuard(persistence),
            new LocalChatRuntimePackageBuilder(),
            runner,
            dispatcher,
            Options.Create(new LocalChatAgentOptions()),
            StubNodeRuntimeSettings.Create().Build(),
            new NodeChatStreamCancellationRegistry(),
            CreateOfferProvider(),
            CreateDefaultAgentProvider(),
            CreateNodeSettingsStore(),
            CreateLocalDefaultChatModelResolver(),
            CreateMemoryExtractionDispatcher(),
            Substitute.For<IConversationMaintenanceDispatcher>(),
            CreateTurnContextBuilder(),
            Substitute.For<IConversationSandboxStager>(),
            Options.Create(new ChatStreamBudgetOptions()),
            TimeProvider.System,
            new PermissiveToolApprovalPolicy(),
            Substitute.For<IGraphWorkflowStore>(),
            NullLogger<NodeChatRegenerationService>.Instance,
            new GpuWorkGate());

        var drained = 0;
        await foreach (var _ in service.RegenerateAsync(conversation.ConversationId, originalId))
        {
            drained++;
        }

        AssertEx.True(drained > 0, "Expected the regenerate to stream events.");
        await resolver.Received().ResolveAsync(agentDefinitionId: null, Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
        AssertEx.Equal(expected: 1, runner.LastAgentDefinitionVersion);
        AssertEx.NotNullOrEmpty(runner.LastSystemPrompt);
    }

    [Test]
    [Arguments(true, true, true)]
    [Arguments(false, true, false)]
    [Arguments(true, false, false)]
    public async Task RegenerateAsync_OnANonToolModel_SaysToolsWereWithheldOnlyWhenToolsWereAsked(bool useLocalTools, bool nodeToolsEnabled, bool expectNotice)
    {
        // Send/regenerate parity for ToolsWithheld: the notice fires only when the client asked AND the node engine is on.
        await using var provider = await BuildProviderAsync($"regeneration-tools-withheld-{useLocalTools}-{nodeToolsEnabled}.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);
        var conversation = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Tools withheld regen",
            UserId = "node",
            CreatedAtUtc = 10
        });
        await persistence.PersistUserMessageAsync(new NodeChatPersistUserMessageRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = Guid.NewGuid(),
            Content = "what is 2+2?",
            CreatedAtUtc = 11
        });
        var originalId = Guid.NewGuid();
        var originalCorrelation = new NodeChatMessageCorrelation
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = Guid.NewGuid()
        };
        await persistence.CreateAssistantPlaceholderAsync(new NodeChatCreateAssistantPlaceholderRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = originalCorrelation.RequestId,
            CreatedAtUtc = 12,
            Model = "rt:llamacpp/model-x"
        });
        await persistence.TerminalizeAssistantMessageAsync(new NodeChatTerminalizeMessageRequest
        {
            Correlation = originalCorrelation,
            Status = NodeChatMessageStatusValues.Completed,
            UpdatedAtUtc = 13,
            Content = "four",
            Model = "rt:llamacpp/model-x"
        });

        var dispatcher = new RecordingWorkerEventDispatcher();
        var runner = new RegenContextCapturingRunner(dispatcher);

        var service = new NodeChatRegenerationService(persistence,
            new ChatInvocationStatePump(ChatPumpTestFactory.Create(persistence), TimeProvider.System),
            new ChatTurnResolver(CreateAgentDefinitionResolver(), CreateAgentDefinitionStore(), CreateOrchestrationResolver(),
                CreateModelCapabilityResolver(gguf: CreateGgufModelCapabilityResolver(new GgufModelCapabilities(SupportsThinking: false, SupportsTools: false, SupportsVision: false))),
                NullLogger<ChatTurnResolver>.Instance),
            new NodeChatMutationGuard(persistence),
            new LocalChatRuntimePackageBuilder(),
            runner,
            dispatcher,
            Options.Create(new LocalChatAgentOptions
            {
                EnableTools = true
            }),
            StubNodeRuntimeSettings.Create().WithEnableTools(nodeToolsEnabled).Build(),
            new NodeChatStreamCancellationRegistry(),
            CreateOfferProvider(CreateLocalToolDto("Calculate", "{\"type\":\"object\"}")),
            CreateDefaultAgentProvider(),
            CreateNodeSettingsStore(),
            CreateLocalDefaultChatModelResolver(),
            CreateMemoryExtractionDispatcher(),
            Substitute.For<IConversationMaintenanceDispatcher>(),
            CreateTurnContextBuilder(),
            Substitute.For<IConversationSandboxStager>(),
            Options.Create(new ChatStreamBudgetOptions()),
            TimeProvider.System,
            new PermissiveToolApprovalPolicy(),
            Substitute.For<IGraphWorkflowStore>(),
            NullLogger<NodeChatRegenerationService>.Instance,
            new GpuWorkGate());

        var events = new List<ChatStreamEvent>();
        await foreach (var streamEvent in service.RegenerateAsync(conversation.ConversationId, originalId, useLocalTools: useLocalTools))
        {
            events.Add(streamEvent);
        }

        AssertEx.Empty(runner.LastAllowedTools);
        AssertEx.Equal(expectNotice ? 1 : 0,
            events.Count(streamEvent => streamEvent.Type == ChatStreamEventTypes.AssistantNotice && streamEvent.NoticeKind == nameof(TurnNoticeKind.ToolsWithheld)));
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task RegenerateAsync_WhenAToolTurnLostToolsToTheCloudSwitches_SaysSoOnceWithTheSwitchCodes(bool providerReportsWithheld)
    {
        // Send/regenerate parity for CloudToolsWithheld: the same notice, from the same ChatTurnResolution helper.
        await using var provider = await BuildProviderAsync($"regeneration-cloud-tools-withheld-{providerReportsWithheld}.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);
        var conversation = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Cloud tools withheld regen",
            UserId = "node",
            CreatedAtUtc = 10
        });
        await persistence.PersistUserMessageAsync(new NodeChatPersistUserMessageRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = Guid.NewGuid(),
            Content = "what is 2+2?",
            CreatedAtUtc = 11
        });
        var originalId = Guid.NewGuid();
        var originalCorrelation = new NodeChatMessageCorrelation
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = Guid.NewGuid()
        };
        await persistence.CreateAssistantPlaceholderAsync(new NodeChatCreateAssistantPlaceholderRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = originalCorrelation.RequestId,
            CreatedAtUtc = 12,
            Model = "rt:llamacpp/model-x"
        });
        await persistence.TerminalizeAssistantMessageAsync(new NodeChatTerminalizeMessageRequest
        {
            Correlation = originalCorrelation,
            Status = NodeChatMessageStatusValues.Completed,
            UpdatedAtUtc = 13,
            Content = "four",
            Model = "rt:llamacpp/model-x"
        });

        var dispatcher = new RecordingWorkerEventDispatcher();
        var runner = new RegenContextCapturingRunner(dispatcher);
        var offerProvider = CreateOfferProvider(CreateLocalToolDto("Calculate", "{\"type\":\"object\"}"));
        offerProvider.GetCloudWithheldToolsAsync(Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<ExternalProviderCloudGrants?>(), Arg.Any<CancellationToken>())
                     .Returns(Task.FromResult<IReadOnlyList<CloudWithheldTool>>(providerReportsWithheld
                         ?
                         [
                             new CloudWithheldTool
                             {
                                 Name = "spawn_subagent",
                                 Switch = CloudToolSwitch.SubAgents
                             },
                             new CloudWithheldTool
                             {
                                 Name = "web_fetch",
                                 Switch = CloudToolSwitch.WebTools
                             },
                             new CloudWithheldTool
                             {
                                 Name = "mcp__weather__get_forecast",
                                 Switch = CloudToolSwitch.McpTools
                             }
                         ]
                         : []));

        var service = new NodeChatRegenerationService(persistence,
            new ChatInvocationStatePump(ChatPumpTestFactory.Create(persistence), TimeProvider.System),
            new ChatTurnResolver(CreateAgentDefinitionResolver(), CreateAgentDefinitionStore(), CreateOrchestrationResolver(),
                CreateModelCapabilityResolver(gguf: CreateGgufModelCapabilityResolver(new GgufModelCapabilities(SupportsThinking: false, SupportsTools: true, SupportsVision: false))),
                NullLogger<ChatTurnResolver>.Instance),
            new NodeChatMutationGuard(persistence),
            new LocalChatRuntimePackageBuilder(),
            runner,
            dispatcher,
            Options.Create(new LocalChatAgentOptions
            {
                EnableTools = true
            }),
            StubNodeRuntimeSettings.Create().WithEnableTools(true).Build(),
            new NodeChatStreamCancellationRegistry(),
            offerProvider,
            CreateDefaultAgentProvider(),
            CreateNodeSettingsStore(),
            CreateLocalDefaultChatModelResolver(),
            CreateMemoryExtractionDispatcher(),
            Substitute.For<IConversationMaintenanceDispatcher>(),
            CreateTurnContextBuilder(),
            Substitute.For<IConversationSandboxStager>(),
            Options.Create(new ChatStreamBudgetOptions()),
            TimeProvider.System,
            new PermissiveToolApprovalPolicy(),
            Substitute.For<IGraphWorkflowStore>(),
            NullLogger<NodeChatRegenerationService>.Instance,
            new GpuWorkGate());

        var events = new List<ChatStreamEvent>();
        await foreach (var streamEvent in service.RegenerateAsync(conversation.ConversationId, originalId, useLocalTools: true))
        {
            events.Add(streamEvent);
        }

        AssertEx.NotEmpty(runner.LastAllowedTools);
        // One entry per notice, so this pins both "exactly one" and its Detail.
        var noticeDetails = events.Where(static streamEvent => streamEvent.Type == ChatStreamEventTypes.AssistantNotice
                                                               && streamEvent.NoticeKind == nameof(TurnNoticeKind.CloudToolsWithheld))
                                  .Select(static streamEvent => $"[{streamEvent.NoticeDetail}]");
        AssertEx.Equal(providerReportsWithheld ? "[mcp-tools, web-tools]" : "", string.Concat(noticeDetails));
    }

    [Test]
    public async Task RegenerateAsync_WhenToolLifecycleReported_StreamsToolCallEvents()
    {
        await using var provider = await BuildProviderAsync("regeneration-tool-lifecycle.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);

        var conversation = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Regen",
            UserId = "node",
            CreatedAtUtc = 10
        });
        await persistence.PersistUserMessageAsync(new NodeChatPersistUserMessageRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = Guid.NewGuid(),
            Content = "what is the weather?",
            CreatedAtUtc = 11
        });
        var originalId = Guid.NewGuid();
        var originalCorrelation = new NodeChatMessageCorrelation
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = Guid.NewGuid()
        };
        await persistence.CreateAssistantPlaceholderAsync(new NodeChatCreateAssistantPlaceholderRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = originalCorrelation.RequestId,
            CreatedAtUtc = 12,
            Model = "rt:llamacpp/model-x"
        });
        await persistence.TerminalizeAssistantMessageAsync(new NodeChatTerminalizeMessageRequest
        {
            Correlation = originalCorrelation,
            Status = NodeChatMessageStatusValues.Completed,
            UpdatedAtUtc = 13,
            Content = "cloudy",
            Model = "rt:llamacpp/model-x"
        });

        var dispatcher = new RecordingWorkerEventDispatcher();
        var runner = new RegenToolEmittingRunner(dispatcher);
        var service = new NodeChatRegenerationService(persistence,
            new ChatInvocationStatePump(ChatPumpTestFactory.Create(persistence), TimeProvider.System),
            new ChatTurnResolver(CreateAgentDefinitionResolver(), CreateAgentDefinitionStore(), CreateOrchestrationResolver(),
                CreateModelCapabilityResolver(),
                NullLogger<ChatTurnResolver>.Instance),
            new NodeChatMutationGuard(persistence),
            new LocalChatRuntimePackageBuilder(),
            runner,
            dispatcher,
            Options.Create(new LocalChatAgentOptions()),
            StubNodeRuntimeSettings.Create().Build(),
            new NodeChatStreamCancellationRegistry(),
            CreateOfferProvider(),
            CreateDefaultAgentProvider(),
            CreateNodeSettingsStore(),
            CreateLocalDefaultChatModelResolver(),
            CreateMemoryExtractionDispatcher(),
            Substitute.For<IConversationMaintenanceDispatcher>(),
            CreateTurnContextBuilder(),
            Substitute.For<IConversationSandboxStager>(),
            Options.Create(new ChatStreamBudgetOptions()),
            TimeProvider.System,
            new PermissiveToolApprovalPolicy(),
            Substitute.For<IGraphWorkflowStore>(),
            NullLogger<NodeChatRegenerationService>.Instance,
            new GpuWorkGate());

        var events = new List<ChatStreamEvent>();
        await foreach (var streamEvent in service.RegenerateAsync(conversation.ConversationId, originalId, useLocalTools: true))
        {
            events.Add(streamEvent);
        }

        // Regenerate streams the tool-call lifecycle symmetric with the send path: requested then completed.
        var requested = events.Single(streamEvent => streamEvent.Type == ChatStreamEventTypes.ToolCallRequested);
        AssertEx.Equal("call-1", requested.ToolCallId);
        AssertEx.Equal("weather", requested.ToolName);
        AssertEx.Equal("{\"city\":\"berlin\"}", requested.Arguments);
        AssertEx.Equal(expected: false, requested.RequiresApproval);
        AssertEx.Equal(NodeChatMessageStatusValues.Streaming, requested.Status);

        var completed = events.Single(streamEvent => streamEvent.Type == ChatStreamEventTypes.ToolCallCompleted);
        AssertEx.Equal("call-1", completed.ToolCallId);
        AssertEx.Equal("weather", completed.ToolName);
        AssertEx.Equal("sunny", completed.Result);
        AssertEx.Equal(expected: false, completed.IsError);

        var requestedIndex = events.FindIndex(streamEvent => streamEvent.Type == ChatStreamEventTypes.ToolCallRequested);
        var completedIndex = events.FindIndex(streamEvent => streamEvent.Type == ChatStreamEventTypes.ToolCallCompleted);
        AssertEx.True(requestedIndex < completedIndex, "tool-call-requested must precede tool-call-completed.");
        AssertEx.True(events[requestedIndex].Sequence < events[completedIndex].Sequence, "Sequence must be monotonic.");
    }

    [Test]
    public async Task RegenerateAsync_AppliesOperatorMaxMessageRequestTimeoutToRuntimePackage()
    {
        // Send-path parity: the operator's node-level "Maximum message request timeout" (900s here) must bound a
        // regenerated turn too. A null timeout block in the package would let the builder's own default
        // cut long reruns off with FailureCategory=Timeout. 900 is deliberately NOT the default, so this still fails
        // if the wiring is dropped. Tool-call/stream-idle keep their defaults.
        await using var provider = await BuildProviderAsync("regeneration-node-timeout.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);

        var conversation = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Regen",
            UserId = "node",
            CreatedAtUtc = 10
        });
        await persistence.PersistUserMessageAsync(new NodeChatPersistUserMessageRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = Guid.NewGuid(),
            Content = "what time is it?",
            CreatedAtUtc = 11
        });
        var originalId = Guid.NewGuid();
        var originalCorrelation = new NodeChatMessageCorrelation
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = Guid.NewGuid()
        };
        await persistence.CreateAssistantPlaceholderAsync(new NodeChatCreateAssistantPlaceholderRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = originalCorrelation.RequestId,
            CreatedAtUtc = 12,
            Model = "rt:llamacpp/model-x"
        });
        await persistence.TerminalizeAssistantMessageAsync(new NodeChatTerminalizeMessageRequest
        {
            Correlation = originalCorrelation,
            Status = NodeChatMessageStatusValues.Completed,
            UpdatedAtUtc = 13,
            Content = "noon",
            Model = "rt:llamacpp/model-x"
        });

        var dispatcher = new RecordingWorkerEventDispatcher();
        var capturingRunner = new RegenContextCapturingRunner(dispatcher);
        var service = new NodeChatRegenerationService(persistence,
            new ChatInvocationStatePump(ChatPumpTestFactory.Create(persistence), TimeProvider.System),
            new ChatTurnResolver(CreateAgentDefinitionResolver(), CreateAgentDefinitionStore(), CreateOrchestrationResolver(),
                CreateModelCapabilityResolver(),
                NullLogger<ChatTurnResolver>.Instance),
            new NodeChatMutationGuard(persistence),
            new LocalChatRuntimePackageBuilder(),
            capturingRunner,
            dispatcher,
            Options.Create(new LocalChatAgentOptions()),
            StubNodeRuntimeSettings.Create().Build(),
            new NodeChatStreamCancellationRegistry(),
            CreateOfferProvider(),
            CreateDefaultAgentProvider(),
            CreateNodeSettingsStore(maxMessageRequestTimeoutSeconds: 900),
            CreateLocalDefaultChatModelResolver(),
            CreateMemoryExtractionDispatcher(),
            Substitute.For<IConversationMaintenanceDispatcher>(),
            CreateTurnContextBuilder(),
            Substitute.For<IConversationSandboxStager>(),
            Options.Create(new ChatStreamBudgetOptions()),
            TimeProvider.System,
            new PermissiveToolApprovalPolicy(),
            Substitute.For<IGraphWorkflowStore>(),
            NullLogger<NodeChatRegenerationService>.Instance,
            new GpuWorkGate());

        var streamed = new List<ChatStreamEvent>();
        await foreach (var streamEvent in service.RegenerateAsync(conversation.ConversationId, originalId))
        {
            streamed.Add(streamEvent);
        }

        AssertEx.True(streamed.Count > 0, "Expected the regenerate to stream events.");
        AssertEx.NotNull(capturingRunner.LastTimeouts);
        AssertEx.Equal(expected: 900, capturingRunner.LastTimeouts!.InvocationTimeoutSeconds);
        AssertEx.Equal(expected: 30, capturingRunner.LastTimeouts.ToolCallTimeoutSeconds);
        AssertEx.Equal(expected: 60, capturingRunner.LastTimeouts.StreamIdleTimeoutSeconds);

        // Send-path parity for the browser's stream watchdog: the queued + streaming events carry the same ceiling the
        // package runs under, so a regenerated turn's client-side deadline is derived, not a fixed constant.
        AssertEx.ContainsSingle(streamed,
            streamEvent => streamEvent.Type == ChatStreamEventTypes.AssistantQueued && streamEvent.InvocationTimeoutSeconds == 900);
        AssertEx.ContainsSingle(streamed,
            streamEvent => streamEvent.Type == ChatStreamEventTypes.AssistantStreaming && streamEvent.InvocationTimeoutSeconds == 900);
    }

    [Test]
    public async Task RegenerateAsync_WhenLocalToolsEnabled_OffersCatalogToolsInRuntimePackage()
    {
        await using var provider = await BuildProviderAsync("regeneration-offer-tools.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);

        var conversation = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Regen",
            UserId = "node",
            CreatedAtUtc = 10
        });
        await persistence.PersistUserMessageAsync(new NodeChatPersistUserMessageRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = Guid.NewGuid(),
            Content = "what time is it?",
            CreatedAtUtc = 11
        });
        var originalId = Guid.NewGuid();
        var originalCorrelation = new NodeChatMessageCorrelation
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = Guid.NewGuid()
        };
        await persistence.CreateAssistantPlaceholderAsync(new NodeChatCreateAssistantPlaceholderRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = originalCorrelation.RequestId,
            CreatedAtUtc = 12,
            Model = "rt:llamacpp/model-x"
        });
        await persistence.TerminalizeAssistantMessageAsync(new NodeChatTerminalizeMessageRequest
        {
            Correlation = originalCorrelation,
            Status = NodeChatMessageStatusValues.Completed,
            UpdatedAtUtc = 13,
            Content = "noon",
            Model = "rt:llamacpp/model-x"
        });

        var dispatcher = new RecordingWorkerEventDispatcher();
        var capturingRunner = new RegenContextCapturingRunner(dispatcher);
        var offerProvider = CreateOfferProvider(CreateLocalToolDto("GetCurrentTime", "{\"type\":\"object\"}"),
            CreateLocalToolDto("Calculate", "{\"type\":\"object\"}"));
        var service = new NodeChatRegenerationService(persistence,
            new ChatInvocationStatePump(ChatPumpTestFactory.Create(persistence), TimeProvider.System),
            new ChatTurnResolver(CreateAgentDefinitionResolver(), CreateAgentDefinitionStore(), CreateOrchestrationResolver(),
                CreateModelCapabilityResolver(),
                NullLogger<ChatTurnResolver>.Instance),
            new NodeChatMutationGuard(persistence),
            new LocalChatRuntimePackageBuilder(),
            capturingRunner,
            dispatcher,
            Options.Create(new LocalChatAgentOptions
            {
                EnableTools = true
            }),
            StubNodeRuntimeSettings.Create().WithEnableTools(true).Build(),
            new NodeChatStreamCancellationRegistry(),
            offerProvider,
            CreateDefaultAgentProvider(),
            CreateNodeSettingsStore(),
            CreateLocalDefaultChatModelResolver(),
            CreateMemoryExtractionDispatcher(),
            Substitute.For<IConversationMaintenanceDispatcher>(),
            CreateTurnContextBuilder(),
            Substitute.For<IConversationSandboxStager>(),
            Options.Create(new ChatStreamBudgetOptions()),
            TimeProvider.System,
            new PermissiveToolApprovalPolicy(),
            Substitute.For<IGraphWorkflowStore>(),
            NullLogger<NodeChatRegenerationService>.Instance,
            new GpuWorkGate());

        var drained = 0;
        await foreach (var _ in service.RegenerateAsync(conversation.ConversationId, originalId, useLocalTools: true))
        {
            drained++;
        }

        AssertEx.True(drained > 0, "Expected the regenerate to stream events.");
        AssertEx.Equal(expected: 2, capturingRunner.LastAllowedTools.Count);
        AssertEx.Contains(capturingRunner.LastAllowedTools, tool => tool.Name == "GetCurrentTime");
        AssertEx.Contains(capturingRunner.LastAllowedTools, tool => tool.Name == "Calculate");
        foreach (var tool in capturingRunner.LastAllowedTools)
        {
            AssertEx.Equal(ToolLocation.ClientLocal, tool.Location);
            AssertEx.NotNullOrEmpty(tool.ParameterSchema);
        }
    }

    [Test]
    public async Task RegenerateAsync_WhenLocalToolsDisabled_OffersNoTools()
    {
        await using var provider = await BuildProviderAsync("regeneration-no-offer-tools.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);

        var conversation = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Regen",
            UserId = "node",
            CreatedAtUtc = 10
        });
        await persistence.PersistUserMessageAsync(new NodeChatPersistUserMessageRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = Guid.NewGuid(),
            Content = "what time is it?",
            CreatedAtUtc = 11
        });
        var originalId = Guid.NewGuid();
        var originalCorrelation = new NodeChatMessageCorrelation
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = Guid.NewGuid()
        };
        await persistence.CreateAssistantPlaceholderAsync(new NodeChatCreateAssistantPlaceholderRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = originalCorrelation.RequestId,
            CreatedAtUtc = 12,
            Model = "rt:llamacpp/model-x"
        });
        await persistence.TerminalizeAssistantMessageAsync(new NodeChatTerminalizeMessageRequest
        {
            Correlation = originalCorrelation,
            Status = NodeChatMessageStatusValues.Completed,
            UpdatedAtUtc = 13,
            Content = "noon",
            Model = "rt:llamacpp/model-x"
        });

        var dispatcher = new RecordingWorkerEventDispatcher();
        var capturingRunner = new RegenContextCapturingRunner(dispatcher);
        var offerProvider = CreateOfferProvider(CreateLocalToolDto("GetCurrentTime", "{\"type\":\"object\"}"),
            CreateLocalToolDto("Calculate", "{\"type\":\"object\"}"));
        var service = new NodeChatRegenerationService(persistence,
            new ChatInvocationStatePump(ChatPumpTestFactory.Create(persistence), TimeProvider.System),
            new ChatTurnResolver(CreateAgentDefinitionResolver(), CreateAgentDefinitionStore(), CreateOrchestrationResolver(),
                CreateModelCapabilityResolver(),
                NullLogger<ChatTurnResolver>.Instance),
            new NodeChatMutationGuard(persistence),
            new LocalChatRuntimePackageBuilder(),
            capturingRunner,
            dispatcher,
            Options.Create(new LocalChatAgentOptions
            {
                EnableTools = true
            }),
            StubNodeRuntimeSettings.Create().WithEnableTools(true).Build(),
            new NodeChatStreamCancellationRegistry(),
            offerProvider,
            CreateDefaultAgentProvider(),
            CreateNodeSettingsStore(),
            CreateLocalDefaultChatModelResolver(),
            CreateMemoryExtractionDispatcher(),
            Substitute.For<IConversationMaintenanceDispatcher>(),
            CreateTurnContextBuilder(),
            Substitute.For<IConversationSandboxStager>(),
            Options.Create(new ChatStreamBudgetOptions()),
            TimeProvider.System,
            new PermissiveToolApprovalPolicy(),
            Substitute.For<IGraphWorkflowStore>(),
            NullLogger<NodeChatRegenerationService>.Instance,
            new GpuWorkGate());

        var drained = 0;
        await foreach (var _ in service.RegenerateAsync(conversation.ConversationId, originalId, useLocalTools: false))
        {
            drained++;
        }

        AssertEx.True(drained > 0, "Expected the regenerate to stream events.");
        AssertEx.Empty(capturingRunner.LastAllowedTools);
    }

    [Test]
    public async Task RegenerateAsync_OfVariant_ExcludesAllSiblingAssistantAnswersFromContext()
    {
        await using var provider = await BuildProviderAsync("regeneration-variant-context.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);

        var conversation = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Regen",
            UserId = "node",
            CreatedAtUtc = 10
        });
        var userMessageId = Guid.NewGuid();
        await persistence.PersistUserMessageAsync(new NodeChatPersistUserMessageRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = userMessageId,
            Content = "what is 2+2?",
            CreatedAtUtc = 11
        });
        var originalId = Guid.NewGuid();
        var originalCorrelation = new NodeChatMessageCorrelation
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = Guid.NewGuid()
        };
        await persistence.CreateAssistantPlaceholderAsync(new NodeChatCreateAssistantPlaceholderRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = originalCorrelation.RequestId,
            CreatedAtUtc = 12,
            Model = "rt:llamacpp/model-x"
        });
        await persistence.TerminalizeAssistantMessageAsync(new NodeChatTerminalizeMessageRequest
        {
            Correlation = originalCorrelation,
            Status = NodeChatMessageStatusValues.Completed,
            UpdatedAtUtc = 13,
            Content = "four",
            Model = "rt:llamacpp/model-x"
        });

        // First regenerate makes variant B (a sibling of the original whose parent is the ORIGINAL assistant turn).
        var dispatcher = new RecordingWorkerEventDispatcher();
        var capturingRunner = new RegenContextCapturingRunner(dispatcher);
        var service = new NodeChatRegenerationService(persistence,
            new ChatInvocationStatePump(ChatPumpTestFactory.Create(persistence), TimeProvider.System),
            new ChatTurnResolver(CreateAgentDefinitionResolver(), CreateAgentDefinitionStore(), CreateOrchestrationResolver(),
                CreateModelCapabilityResolver(),
                NullLogger<ChatTurnResolver>.Instance),
            new NodeChatMutationGuard(persistence),
            new LocalChatRuntimePackageBuilder(),
            capturingRunner,
            dispatcher,
            Options.Create(new LocalChatAgentOptions()),
            StubNodeRuntimeSettings.Create().Build(),
            new NodeChatStreamCancellationRegistry(),
            CreateOfferProvider(),
            CreateDefaultAgentProvider(),
            CreateNodeSettingsStore(),
            CreateLocalDefaultChatModelResolver(),
            CreateMemoryExtractionDispatcher(),
            Substitute.For<IConversationMaintenanceDispatcher>(),
            CreateTurnContextBuilder(),
            Substitute.For<IConversationSandboxStager>(),
            Options.Create(new ChatStreamBudgetOptions()),
            TimeProvider.System,
            new PermissiveToolApprovalPolicy(),
            Substitute.For<IGraphWorkflowStore>(),
            NullLogger<NodeChatRegenerationService>.Instance,
            new GpuWorkGate());

        ChatStreamEvent? firstCompleted = null;
        await foreach (var streamEvent in service.RegenerateAsync(conversation.ConversationId, originalId))
        {
            if (streamEvent.Type == ChatStreamEventTypes.AssistantCompleted)
            {
                firstCompleted = streamEvent;
            }
        }

        AssertEx.True(firstCompleted is not null, "Expected the first regenerate to complete.");
        var variantBId = firstCompleted!.MessageId;

        // Now regenerate the VARIANT (B). Its parent_message_id points at the prior ASSISTANT answer, not the
        // user turn, so without a parent-walk the cutoff would include an assistant answer it should replace.
        var drained = 0;
        await foreach (var _ in service.RegenerateAsync(conversation.ConversationId, variantBId))
        {
            drained++;
        }

        AssertEx.True(drained > 0, "Expected the variant regenerate to stream events.");

        // The context handed to the runner for the variant regenerate must contain ONLY the user turn — no
        // assistant answer (original or sibling variant) may leak in.
        var contextForVariant = AssertEx.NotNull(capturingRunner.LastContext);
        AssertEx.True(contextForVariant.All(m => m.Role == MessageRole.User), "No assistant answer may appear in a variant-regenerate context.");
        AssertEx.Equal(expected: 1, contextForVariant.Count);
        AssertEx.Equal(userMessageId, contextForVariant[0].Id);
    }

    [Test]
    public async Task RegenerateAsync_MarksAnEarlierFailedRequestButNeverTheOneItAnswers()
    {
        // A failed turn's user request stays in the history, and unmarked the model answers IT instead of the
        // message after it. Marked in every rerun that sits after it; never in the rerun OF that failed turn.
        await using var provider = await BuildProviderAsync("regeneration-failed-turn-context.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);
        var agentDefinitionId = Guid.NewGuid();
        var conversation = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Regen",
            UserId = "node",
            CreatedAtUtc = 10,
            AgentDefinitionId = agentDefinitionId
        });

        async Task<(Guid UserId, Guid AssistantId)> TurnAsync(string question, string status, string answer, long at)
        {
            var userId = Guid.NewGuid();
            await persistence.PersistUserMessageAsync(new NodeChatPersistUserMessageRequest
            {
                ConversationId = conversation.ConversationId,
                MessageId = userId,
                Content = question,
                CreatedAtUtc = at
            });
            var correlation = new NodeChatMessageCorrelation
            {
                ConversationId = conversation.ConversationId,
                MessageId = Guid.NewGuid(),
                RequestId = Guid.NewGuid()
            };
            await persistence.CreateAssistantPlaceholderAsync(new NodeChatCreateAssistantPlaceholderRequest
            {
                ConversationId = conversation.ConversationId,
                MessageId = correlation.MessageId,
                RequestId = correlation.RequestId,
                CreatedAtUtc = at + 1,
                Model = "rt:llamacpp/model-x"
            });
            await persistence.TerminalizeAssistantMessageAsync(new NodeChatTerminalizeMessageRequest
            {
                Correlation = correlation,
                Status = status,
                UpdatedAtUtc = at + 2,
                Content = answer,
                Model = "rt:llamacpp/model-x"
            });
            return (userId, correlation.MessageId);
        }

        var (failedUserId, failedAssistantId) = await TurnAsync("write an essay about rivers", NodeChatMessageStatusValues.Failed, "Rivers are", at: 11);
        var (_, laterAssistantId) = await TurnAsync("Say only: ok", NodeChatMessageStatusValues.Completed, "ok", at: 21);

        // A bound agent that mines memory, so the extraction turns are observable: the notice is prompt-only.
        var resolver = Substitute.For<IAgentDefinitionResolver>();
        resolver.ResolveAsync(agentDefinitionId, Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
                .Returns(new ResolvedAgentRuntime("Bound persona prompt.", [], "qwen3:8b", ReasoningEffort: null, AgentDefinitionVersion: 9, agentDefinitionId, "Memory Agent", PlaybookEnabled: true,
                    MemoryExtractionEnabled: true));
        var extractionRuns = new List<MemoryExtractionRunInput>();
        var extractionDispatcher = Substitute.For<IMemoryExtractionDispatcher>();
        extractionDispatcher.Dispatch(Arg.Any<MemoryExtractionDispatchContext>(), Arg.Do<MemoryExtractionRunInput>(extractionRuns.Add));

        var dispatcher = new RecordingWorkerEventDispatcher();
        var capturingRunner = new RegenContextCapturingRunner(dispatcher);
        var service = new NodeChatRegenerationService(persistence,
            new ChatInvocationStatePump(ChatPumpTestFactory.Create(persistence), TimeProvider.System),
            new ChatTurnResolver(resolver, CreateAgentDefinitionStore(), CreateOrchestrationResolver(),
                CreateModelCapabilityResolver(),
                NullLogger<ChatTurnResolver>.Instance),
            new NodeChatMutationGuard(persistence),
            new LocalChatRuntimePackageBuilder(),
            capturingRunner,
            dispatcher,
            Options.Create(new LocalChatAgentOptions()),
            StubNodeRuntimeSettings.Create().Build(),
            new NodeChatStreamCancellationRegistry(),
            CreateOfferProvider(),
            CreateDefaultAgentProvider(),
            CreateNodeSettingsStore(),
            CreateLocalDefaultChatModelResolver(),
            extractionDispatcher,
            Substitute.For<IConversationMaintenanceDispatcher>(),
            CreateTurnContextBuilder(),
            Substitute.For<IConversationSandboxStager>(),
            Options.Create(new ChatStreamBudgetOptions()),
            TimeProvider.System,
            new PermissiveToolApprovalPolicy(),
            Substitute.For<IGraphWorkflowStore>(),
            NullLogger<NodeChatRegenerationService>.Instance,
            new GpuWorkGate());

        await foreach (var _ in service.RegenerateAsync(conversation.ConversationId, laterAssistantId))
        {
            // Drained so the runner sees the context.
        }

        var laterContext = AssertEx.NotNull(capturingRunner.LastContext);
        AssertEx.Equal(expected: 2, laterContext.Count, "The failed partial answer is never sent.");
        AssertEx.Equal(failedUserId, laterContext[0].Id);
        AssertEx.Equal($"write an essay about rivers\n\n{ConversationContextBuilder.UnansweredNotice}", laterContext[0].Content);
        AssertEx.Equal("Say only: ok", laterContext[1].Content);
        var mined = AssertEx.NotNull(extractionRuns.LastOrDefault()).UserTurns.Select(static turn => turn.Content).ToArray();
        AssertEx.True(mined.Contains("write an essay about rivers"), "The failed request is still a real user turn to mine.");
        AssertEx.True(mined.All(static content => !content.Contains(ConversationContextBuilder.UnansweredNotice, StringComparison.Ordinal)),
            "Memory extraction mines what the user wrote, never the prompt-only notice.");

        await foreach (var _ in service.RegenerateAsync(conversation.ConversationId, failedAssistantId))
        {
            // Drained so the runner sees the context.
        }

        var rerunContext = AssertEx.NotNull(capturingRunner.LastContext);
        AssertEx.Equal(expected: 1, rerunContext.Count);
        AssertEx.Equal("write an essay about rivers", rerunContext[0].Content, "The request a rerun answers is not unanswered.");
    }

    /// <summary>
    ///     Regenerating an EARLY turn AFTER later turns exist mints a sibling whose PHYSICAL sequence lands past those
    ///     later turns. Selecting it and then regenerating a LATER turn must keep that answer in context at the early
    ///     position: the cutoff filter runs in anchor space, so a raw `Sequence &lt;= cutoff` comparison would drop the
    ///     first exchange's answer from the rerun entirely.
    /// </summary>
    [Test]
    public async Task RegenerateAsync_WhenALateMintedSiblingOfAnEarlyTurnIsSelected_KeepsItInContextAtTheEarlyPosition()
    {
        await using var provider = await BuildProviderAsync("regeneration-late-sibling-anchor.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);

        var conversation = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Regen",
            UserId = "node",
            CreatedAtUtc = 10
        });
        var conversationId = conversation.ConversationId;

        // U1 A1 U2 A2 U3 A3.
        var userOneId = await SeedUserTurnAsync(persistence, conversationId, "u-one", createdAtUtc: 11);
        var answerOneId = await SeedAssistantTurnAsync(persistence, conversationId, "a-one", createdAtUtc: 12, "deselected");
        var userTwoId = await SeedUserTurnAsync(persistence, conversationId, "u-two", createdAtUtc: 13);
        var answerTwoId = await SeedAssistantTurnAsync(persistence, conversationId, "a-two", createdAtUtc: 14);
        var userThreeId = await SeedUserTurnAsync(persistence, conversationId, "u-three", createdAtUtc: 15);
        var answerThreeId = await SeedAssistantTurnAsync(persistence, conversationId, "a-three", createdAtUtc: 16);

        var dispatcher = new RecordingWorkerEventDispatcher();
        var firstService = CreateService(persistence, dispatcher, new RegenToolEmittingRunner(dispatcher));

        // Regenerate the FIRST answer: the sibling is minted with the next free sequence, i.e. past every later turn.
        ChatStreamEvent? completed = null;
        await foreach (var streamEvent in firstService.RegenerateAsync(conversationId, answerOneId))
        {
            if (streamEvent.Type == ChatStreamEventTypes.AssistantCompleted)
            {
                completed = streamEvent;
            }
        }

        AssertEx.True(completed is not null, "Expected the first regenerate to complete.");
        var lateSiblingId = completed!.MessageId;

        var seeded = AssertEx.NotNull(await persistence.GetConversationAsync(conversationId));
        var lateSibling = seeded.Messages.Single(message => message.MessageId == lateSiblingId);
        var lastAnswerSequence = seeded.Messages.Single(message => message.MessageId == answerThreeId).Sequence;
        AssertEx.True(lateSibling.Sequence > lastAnswerSequence,
            "The regenerated sibling must take a physical sequence PAST the later turns — that is the trap under test.");
        AssertEx.True(lateSibling.VariantGroupId is not null, "A regenerated answer must join its original's variant group.");

        // Select the new sibling as the group's active revision, exactly as the UI does after a regenerate.
        await persistence.SetSelectedPathAsync(new NodeChatSetSelectedPathRequest
        {
            ConversationId = conversationId,
            SelectedPath = new Dictionary<Guid, Guid>
            {
                [lateSibling.VariantGroupId!.Value] = lateSiblingId
            },
            UpdatedAtUtc = 20
        });

        var capturingRunner = new RegenContextCapturingRunner(dispatcher);
        var service = CreateService(persistence, dispatcher, capturingRunner);
        var drained = 0;
        await foreach (var _ in service.RegenerateAsync(conversationId, answerThreeId))
        {
            drained++;
        }

        AssertEx.True(drained > 0, "Expected the second regenerate to stream events.");

        var context = AssertEx.NotNull(capturingRunner.LastContext);
        AssertEx.Equal(expected: 5, context.Count);
        AssertEx.Equal(userOneId, context[0].Id);
        var exchange = AssertEx.NotNull(context[1].ToolExchanges).Single();
        AssertEx.Equal("weather", exchange.Name);
        AssertEx.Equal("sunny", exchange.Result);
        AssertEx.Equal(1, context.Sum(message => message.ToolExchanges?.Count ?? 0));
        AssertEx.Equal(lateSiblingId, context[1].Id, "The selected late sibling must sit at its group's EARLY position, right after the question it answers.");
        AssertEx.Equal(userTwoId, context[2].Id);
        AssertEx.Equal(answerTwoId, context[3].Id);
        AssertEx.Equal(userThreeId, context[4].Id);
        AssertEx.True(context.All(message => message.Id != answerOneId && message.Id != answerThreeId),
            "Neither the deselected sibling nor the answer being replaced may appear.");
    }

    [Test]
    public async Task RegenerateAsync_ReplaysOnlyTheCappedAncestorPairWithNewCallsDisabled()
    {
        await using var provider = await BuildProviderAsync("regeneration-history.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);
        var conversation = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "History",
            UserId = "node",
            CreatedAtUtc = 10
        });
        var id = conversation.ConversationId;
        _ = await SeedUserTurnAsync(persistence, id, "old", 11);
        var old = await SeedAssistantTurnAsync(persistence, id, "saved", 12, "covered");
        _ = await SeedUserTurnAsync(persistence, id, "clock", 13);
        var clock = await SeedAssistantTurnAsync(persistence, id, string.Empty, 14, "12:34:56 UTC" + new string('x', 3000));
        var question = await SeedUserTurnAsync(persistence, id, "copy the timestamp", 15);
        var target = await SeedAssistantTurnAsync(persistence, id, "replaced answer", 16, "target");
        _ = await SeedUserTurnAsync(persistence, id, "later", 17);
        _ = await SeedAssistantTurnAsync(persistence, id, "later answer", 18, "future");
        var stored = AssertEx.NotNull(await persistence.GetConversationAsync(id));
        await persistence.SetCompactionSummaryAsync(new NodeChatSetCompactionSummaryRequest
        {
            ConversationId = id,
            Summary = "old synopsis",
            CoversToSequence = stored.Messages.Single(message => message.MessageId == old).Sequence,
            UpdatedAtUtc = 19
        });

        var dispatcher = new RecordingWorkerEventDispatcher();
        var runner = new RegenContextCapturingRunner(dispatcher);
        var service = CreateService(persistence, dispatcher, runner);
        await foreach (var item in service.RegenerateAsync(id, target, useLocalTools: false))
        {
            AssertEx.False(item.NoticeKind == nameof(TurnNoticeKind.ToolHistoryWithheld));
            AssertEx.False(item.Type == ChatStreamEventTypes.ToolCallRequested);
        }

        var context = AssertEx.NotNull(runner.LastContext);
        AssertEx.Equal(question, context[^1].Id);
        AssertEx.Equal(clock, context[^2].Id);
        AssertEx.Empty(runner.LastAllowedTools);
        var sent = ConversationContextBuilder.Build(stored with
            {
                Messages = [.. stored.Messages.Where(message => message.MessageId == clock)]
            },
            stored.Messages.Single(message => message.MessageId == question), selectedPath: null, attachmentContext: null, includeToolHistory: true);
        var expected = AssertEx.NotNull(AssertEx.NotNull(sent[0].ToolExchanges).Single().Result);
        var messages = InvocationRunner.BuildChatMessages(AssertEx.NotNull(runner.LastPackage));
        var parts = messages.SelectMany(message => message.Contents).ToList();
        var call = parts.OfType<FunctionCallContent>().Single();
        var result = parts.OfType<FunctionResultContent>().Single();
        AssertEx.Equal("GetCurrentTime", call.Name);
        AssertEx.Equal(clock.ToString(), call.CallId);
        AssertEx.Equal(call.CallId, result.CallId);
        AssertEx.Equal(expected, result.Result as string);
        AssertEx.Contains(expected, "12:34:56 UTC");
        AssertEx.Contains(expected, "[truncated:");
        AssertEx.False(messages.Any(message => message.Text.Contains("replaced answer", StringComparison.Ordinal)));
    }

    [Test]
    [Arguments(NodeChatMessageStatusValues.Failed, true)]
    [Arguments(NodeChatMessageStatusValues.Failed, false)]
    [Arguments(NodeChatMessageStatusValues.Cancelled, true)]
    [Arguments(NodeChatMessageStatusValues.Cancelled, false)]
    public async Task RegenerateAsync_WhenAnEarlierAnswerStopped_ReplaysOnlyPermittedCompletedExchanges(string status, bool allowed)
    {
        await using var provider = await BuildProviderAsync("regeneration-stopped.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);
        var conversation = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Regen",
            UserId = "node",
            CreatedAtUtc = 10
        });
        var id = conversation.ConversationId;
        var failed = status == NodeChatMessageStatusValues.Failed;
        var prompt = await SeedUserTurnAsync(persistence, id, "clock", 11);
        var answer = await SeedAssistantTurnAsync(persistence, id, failed ? "partial" : string.Empty, 12, "completed", status);
        var question = await SeedUserTurnAsync(persistence, id, "follow up", 13);
        var target = await SeedAssistantTurnAsync(persistence, id, "reply", 14, model: allowed ? "rt:llamacpp/model-x" : "gpt-5.6-sol");

        var dispatcher = new RecordingWorkerEventDispatcher();
        var runner = new RegenContextCapturingRunner(dispatcher);
        var service = CreateServiceWithScopeFactory(persistence, runner, dispatcher, CreateScopeFactory(), allowCloudModelAccess: false);
        var withheld = 0;
        await foreach (var item in service.RegenerateAsync(id, target))
        {
            if (item.NoticeKind == nameof(TurnNoticeKind.ToolHistoryWithheld))
            {
                withheld++;
            }
        }

        AssertEx.Equal(allowed ? 0 : 1, withheld);
        var context = AssertEx.NotNull(runner.LastContext);
        AssertEx.Equal(question, context[^1].Id);
        AssertEx.Equal(failed || allowed, context.Any(message => message.Id == prompt));
        if (failed)
        {
            AssertEx.Equal($"clock\n\n{ConversationContextBuilder.UnansweredNotice}", context[0].Content);
        }

        if (allowed)
        {
            var replay = context.Single(message => message.Id == answer);
            AssertEx.Equal(string.Empty, replay.Content);
            AssertEx.Equal("completed", AssertEx.NotNull(replay.ToolExchanges).Single().Result);
        }
        else
        {
            AssertEx.True(context.All(message => message.Id != answer && message.ToolExchanges is null));
        }
    }

    private static async Task<Guid> SeedUserTurnAsync(NodeChatPersistenceService persistence, Guid conversationId, string content, long createdAtUtc)
    {
        var messageId = Guid.NewGuid();
        await persistence.PersistUserMessageAsync(new NodeChatPersistUserMessageRequest
        {
            ConversationId = conversationId,
            MessageId = messageId,
            Content = content,
            CreatedAtUtc = createdAtUtc
        });
        return messageId;
    }

    private static async Task<Guid> SeedAssistantTurnAsync(NodeChatPersistenceService persistence, Guid conversationId, string content, long createdAtUtc, string? toolResult = null,
        string status = NodeChatMessageStatusValues.Completed, string model = "rt:llamacpp/model-x")
    {
        var messageId = Guid.NewGuid();
        var correlation = new NodeChatMessageCorrelation
        {
            ConversationId = conversationId,
            MessageId = messageId,
            RequestId = Guid.NewGuid()
        };
        await persistence.CreateAssistantPlaceholderAsync(new NodeChatCreateAssistantPlaceholderRequest
        {
            ConversationId = conversationId,
            MessageId = messageId,
            RequestId = correlation.RequestId,
            CreatedAtUtc = createdAtUtc,
            Model = model
        });
        await persistence.TerminalizeAssistantMessageAsync(new NodeChatTerminalizeMessageRequest
        {
            Correlation = correlation,
            Status = status,
            UpdatedAtUtc = createdAtUtc,
            Content = content,
            Parts = toolResult is null
                ? null
                :
                [
                    new NodeChatMessagePart(NodeChatMessagePartKinds.Tool, Sequence: 0, ToolCallId: messageId.ToString(),
                        Name: "GetCurrentTime", State: NodeChatToolPartStates.Received, Args: "{}", Result: toolResult)
                ],
            Model = model
        });
        return messageId;
    }

    [Test]
    public async Task RegenerateAsync_ThreadsSamplingOptionsIntoRuntimePackage()
    {
        // Parity with the send path: the developer-gated per-turn sampling overrides were dropped on the floor by the
        // regenerate hub path, so a rerun silently ignored the temperature/seed the original send used.
        await using var provider = await BuildProviderAsync("regeneration-sampling.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);
        var (conversationId, originalId) = await SeedRegeneratableTurnAsync(persistence);

        var dispatcher = new RecordingWorkerEventDispatcher();
        var capturingRunner = new RegenContextCapturingRunner(dispatcher);
        var service = CreateService(persistence, dispatcher, capturingRunner);

        var sampling = new SamplingOptions
        {
            Temperature = 0.25f,
            Seed = "1234"
        };

        var drained = 0;
        await foreach (var _ in service.RegenerateAsync(conversationId, originalId, samplingOptions: sampling))
        {
            drained++;
        }

        AssertEx.True(drained > 0, "Expected the regenerate to stream events.");
        var carried = AssertEx.NotNull(capturingRunner.LastSamplingOptions);
        AssertEx.Equal(expected: 0.25f, carried.Temperature);
        AssertEx.Equal("1234", carried.Seed);
    }

    [Test]
    public async Task RegenerateAsync_ThreadsTheWebReviewModeIntoRuntimePackage()
    {
        await using var provider = await BuildProviderAsync("regeneration-web-auto.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);
        var (conversationId, originalId) = await SeedRegeneratableTurnAsync(persistence);
        var dispatcher = new RecordingWorkerEventDispatcher();
        var capturingRunner = new RegenContextCapturingRunner(dispatcher);
        var service = CreateService(persistence, dispatcher, capturingRunner);

        _ = await service.RegenerateAsync(conversationId, originalId, autoAcceptWebContent: true).ToListAsync();

        AssertEx.True(capturingRunner.LastAutoAcceptWebContent, "a regenerated turn keeps the conversation's web review mode");
    }

    [Test]
    public async Task RegenerateAsync_WhenNoSamplingOptionsSupplied_LeavesRuntimePackageSamplingNull()
    {
        // The no-override path must stay byte-identical to before the threading landed (the package's config hash
        // feeds runtime reuse).
        await using var provider = await BuildProviderAsync("regeneration-sampling-default.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);
        var (conversationId, originalId) = await SeedRegeneratableTurnAsync(persistence);

        var dispatcher = new RecordingWorkerEventDispatcher();
        var capturingRunner = new RegenContextCapturingRunner(dispatcher);
        var service = CreateService(persistence, dispatcher, capturingRunner);

        var drained = 0;
        await foreach (var _ in service.RegenerateAsync(conversationId, originalId))
        {
            drained++;
        }

        AssertEx.True(drained > 0, "Expected the regenerate to stream events.");
        AssertEx.True(capturingRunner.LastSamplingOptions is null, "A regenerate with no overrides must carry no sampling block.");
    }

    [Test]
    public async Task RegenerateAsync_WhenTheConversationIsCompacted_SendsTheSynopsisInPlaceOfTheCoveredHistory()
    {
        // The regenerate path must not ignore the conversation's compaction synopsis and re-send every covered
        // message verbatim — the exact context the synopsis exists to replace, and a context-window blow-up on a
        // conversation that was compacted precisely because it no longer fit.
        await using var provider = await BuildProviderAsync("regeneration-compaction.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);

        var conversation = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Regen",
            UserId = "node",
            CreatedAtUtc = 10
        });
        var oldUserId = Guid.NewGuid();
        await persistence.PersistUserMessageAsync(new NodeChatPersistUserMessageRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = oldUserId,
            Content = "ancient question",
            CreatedAtUtc = 11
        });
        var oldAssistantId = Guid.NewGuid();
        var oldCorrelation = new NodeChatMessageCorrelation
        {
            ConversationId = conversation.ConversationId,
            MessageId = oldAssistantId,
            RequestId = Guid.NewGuid()
        };
        await persistence.CreateAssistantPlaceholderAsync(new NodeChatCreateAssistantPlaceholderRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = oldAssistantId,
            RequestId = oldCorrelation.RequestId,
            CreatedAtUtc = 12,
            Model = "rt:llamacpp/model-x"
        });
        await persistence.TerminalizeAssistantMessageAsync(new NodeChatTerminalizeMessageRequest
        {
            Correlation = oldCorrelation,
            Status = NodeChatMessageStatusValues.Completed,
            UpdatedAtUtc = 13,
            Content = "ancient answer",
            Model = "rt:llamacpp/model-x"
        });

        var recentUserId = Guid.NewGuid();
        await persistence.PersistUserMessageAsync(new NodeChatPersistUserMessageRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = recentUserId,
            Content = "what is 2+2?",
            CreatedAtUtc = 14
        });
        var originalId = Guid.NewGuid();
        var originalCorrelation = new NodeChatMessageCorrelation
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = Guid.NewGuid()
        };
        await persistence.CreateAssistantPlaceholderAsync(new NodeChatCreateAssistantPlaceholderRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = originalCorrelation.RequestId,
            CreatedAtUtc = 15,
            Model = "rt:llamacpp/model-x"
        });
        await persistence.TerminalizeAssistantMessageAsync(new NodeChatTerminalizeMessageRequest
        {
            Correlation = originalCorrelation,
            Status = NodeChatMessageStatusValues.Completed,
            UpdatedAtUtc = 16,
            Content = "four",
            Model = "rt:llamacpp/model-x"
        });

        // Compact everything up to (and including) the older assistant answer — the sequence the persistence layer
        // actually assigned it, so the test does not hard-code the numbering.
        var seeded = AssertEx.NotNull(await persistence.GetConversationAsync(conversation.ConversationId));
        var coveredSequence = seeded.Messages.Single(message => message.MessageId == oldAssistantId).Sequence;
        await persistence.SetCompactionSummaryAsync(new NodeChatSetCompactionSummaryRequest
        {
            ConversationId = conversation.ConversationId,
            Summary = "ancient synopsis",
            CoversToSequence = coveredSequence,
            UpdatedAtUtc = 17
        });

        var dispatcher = new RecordingWorkerEventDispatcher();
        var capturingRunner = new RegenContextCapturingRunner(dispatcher);
        var service = CreateService(persistence, dispatcher, capturingRunner);

        var drained = 0;
        await foreach (var _ in service.RegenerateAsync(conversation.ConversationId, originalId))
        {
            drained++;
        }

        AssertEx.True(drained > 0, "Expected the regenerate to stream events.");

        // ONE synthetic synopsis message stands in for the covered turns, followed only by the uncovered user turn
        // the rerun is answering.
        var context = AssertEx.NotNull(capturingRunner.LastContext);
        AssertEx.Equal(expected: 2, context.Count);
        AssertEx.Equal(MessageRole.User, context[0].Role);
        AssertEx.True(context[0].Content.Contains("ancient synopsis", StringComparison.Ordinal), "The synopsis must be sent in place of the covered history.");
        AssertEx.Equal(expected: 0, context[0].SortOrder);
        AssertEx.Equal(recentUserId, context[1].Id);
        AssertEx.True(context.All(message => message.Id != oldUserId && message.Id != oldAssistantId), "Covered messages must not be re-sent verbatim.");
    }

    [Test]
    public async Task RegenerateAsync_RendersTheDistilledStateAsOfItsCutoff_NeverFactsFromTheAnswerBeingReplaced()
    {
        // The state block rides inside the synopsis message; distillation may have advanced it through the very answer
        // being regenerated, so it is rendered as of the regeneration cutoff like the synopsis watermark is checked.
        await using var provider = await BuildProviderAsync("regeneration-state-cutoff.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);

        var conversation = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Regen",
            UserId = "node",
            CreatedAtUtc = 10
        });
        await persistence.PersistUserMessageAsync(new NodeChatPersistUserMessageRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = Guid.NewGuid(),
            Content = "ancient question",
            CreatedAtUtc = 11
        });
        var oldAssistantId = Guid.NewGuid();
        var oldCorrelation = new NodeChatMessageCorrelation
        {
            ConversationId = conversation.ConversationId,
            MessageId = oldAssistantId,
            RequestId = Guid.NewGuid()
        };
        await persistence.CreateAssistantPlaceholderAsync(new NodeChatCreateAssistantPlaceholderRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = oldAssistantId,
            RequestId = oldCorrelation.RequestId,
            CreatedAtUtc = 12,
            Model = "rt:llamacpp/model-x"
        });
        await persistence.TerminalizeAssistantMessageAsync(new NodeChatTerminalizeMessageRequest
        {
            Correlation = oldCorrelation,
            Status = NodeChatMessageStatusValues.Completed,
            UpdatedAtUtc = 13,
            Content = "ancient answer",
            Model = "rt:llamacpp/model-x"
        });
        await persistence.PersistUserMessageAsync(new NodeChatPersistUserMessageRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = Guid.NewGuid(),
            Content = "what is 2+2?",
            CreatedAtUtc = 14
        });
        var originalId = Guid.NewGuid();
        var originalCorrelation = new NodeChatMessageCorrelation
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = Guid.NewGuid()
        };
        await persistence.CreateAssistantPlaceholderAsync(new NodeChatCreateAssistantPlaceholderRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = originalCorrelation.RequestId,
            CreatedAtUtc = 15,
            Model = "rt:llamacpp/model-x"
        });
        await persistence.TerminalizeAssistantMessageAsync(new NodeChatTerminalizeMessageRequest
        {
            Correlation = originalCorrelation,
            Status = NodeChatMessageStatusValues.Completed,
            UpdatedAtUtc = 16,
            Content = "four",
            Model = "rt:llamacpp/model-x"
        });

        var seeded = AssertEx.NotNull(await persistence.GetConversationAsync(conversation.ConversationId));
        var coveredSequence = seeded.Messages.Single(message => message.MessageId == oldAssistantId).Sequence;
        var replacedSequence = seeded.Messages.Single(message => message.MessageId == originalId).Sequence;
        await persistence.SetCompactionSummaryAsync(new NodeChatSetCompactionSummaryRequest
        {
            ConversationId = conversation.ConversationId,
            Summary = "ancient synopsis",
            CoversToSequence = coveredSequence,
            UpdatedAtUtc = 17
        });
        // Distillation ran through the answer being regenerated: one fact from the covered span, one from that answer.
        await persistence.SetConversationStateAsync(new NodeChatSetConversationStateRequest
        {
            ConversationId = conversation.ConversationId,
            State = ConversationStateSerializer.Serialize(new ConversationStateDocument
            {
                NextEntryNumber = 3,
                Entries =
                [
                    new ConversationStateEntry
                    {
                        Id = "e1",
                        Category = ConversationStateCategory.Fact,
                        Value = "ancient fact",
                        SourceSequences = [coveredSequence],
                        CreatedAtSequence = replacedSequence
                    },
                    new ConversationStateEntry
                    {
                        Id = "e2",
                        Category = ConversationStateCategory.Fact,
                        Value = "the answer was four",
                        SourceSequences = [replacedSequence],
                        CreatedAtSequence = replacedSequence
                    }
                ]
            }),
            CoversToSequence = replacedSequence,
            UpdatedAtUtc = 18
        });

        var dispatcher = new RecordingWorkerEventDispatcher();
        var capturingRunner = new RegenContextCapturingRunner(dispatcher);
        var service = CreateService(persistence, dispatcher, capturingRunner);

        var drained = 0;
        await foreach (var _ in service.RegenerateAsync(conversation.ConversationId, originalId))
        {
            drained++;
        }

        AssertEx.True(drained > 0, "Expected the regenerate to stream events.");
        var context = AssertEx.NotNull(capturingRunner.LastContext);
        AssertEx.True(context[0].Content.Contains("[e1] ancient fact", StringComparison.Ordinal), "State from the covered span is injected with the synopsis.");
        AssertEx.False(context[0].Content.Contains("the answer was four", StringComparison.Ordinal),
            "A fact distilled from the answer being regenerated must not steer its replacement.");
    }

    [Test]
    public async Task RegenerateAsync_WithASelectedPathSwitch_DoesNotSendTheSynopsisTheSwitchCleared()
    {
        // Persisting a request-supplied selection CLEARS the conversation's compaction synopsis (the synopsis was built
        // on the previously-selected path). Reading the conversation DTO BEFORE that write would make the rerun
        // splice the now-deleted synopsis in and drop the very messages it claims to cover — the branch switch
        // would silently rewrite the model's view of the conversation.
        await using var provider = await BuildProviderAsync("regeneration-compaction-path-switch.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);

        var conversation = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Regen",
            UserId = "node",
            CreatedAtUtc = 10
        });
        var oldUserId = Guid.NewGuid();
        await persistence.PersistUserMessageAsync(new NodeChatPersistUserMessageRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = oldUserId,
            Content = "ancient question",
            CreatedAtUtc = 11
        });
        var oldAssistantId = Guid.NewGuid();
        var oldCorrelation = new NodeChatMessageCorrelation
        {
            ConversationId = conversation.ConversationId,
            MessageId = oldAssistantId,
            RequestId = Guid.NewGuid()
        };
        await persistence.CreateAssistantPlaceholderAsync(new NodeChatCreateAssistantPlaceholderRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = oldAssistantId,
            RequestId = oldCorrelation.RequestId,
            CreatedAtUtc = 12,
            Model = "rt:llamacpp/model-x"
        });
        await persistence.TerminalizeAssistantMessageAsync(new NodeChatTerminalizeMessageRequest
        {
            Correlation = oldCorrelation,
            Status = NodeChatMessageStatusValues.Completed,
            UpdatedAtUtc = 13,
            Content = "ancient answer",
            Model = "rt:llamacpp/model-x"
        });

        var recentUserId = Guid.NewGuid();
        await persistence.PersistUserMessageAsync(new NodeChatPersistUserMessageRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = recentUserId,
            Content = "what is 2+2?",
            CreatedAtUtc = 14
        });
        var originalId = Guid.NewGuid();
        var originalCorrelation = new NodeChatMessageCorrelation
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = Guid.NewGuid()
        };
        await persistence.CreateAssistantPlaceholderAsync(new NodeChatCreateAssistantPlaceholderRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = originalCorrelation.RequestId,
            CreatedAtUtc = 15,
            Model = "rt:llamacpp/model-x"
        });
        await persistence.TerminalizeAssistantMessageAsync(new NodeChatTerminalizeMessageRequest
        {
            Correlation = originalCorrelation,
            Status = NodeChatMessageStatusValues.Completed,
            UpdatedAtUtc = 16,
            Content = "four",
            Model = "rt:llamacpp/model-x"
        });

        var seeded = AssertEx.NotNull(await persistence.GetConversationAsync(conversation.ConversationId));
        var coveredSequence = seeded.Messages.Single(message => message.MessageId == oldAssistantId).Sequence;
        await persistence.SetCompactionSummaryAsync(new NodeChatSetCompactionSummaryRequest
        {
            ConversationId = conversation.ConversationId,
            Summary = "ancient synopsis",
            CoversToSequence = coveredSequence,
            UpdatedAtUtc = 17
        });

        var dispatcher = new RecordingWorkerEventDispatcher();
        var capturingRunner = new RegenContextCapturingRunner(dispatcher);
        var service = CreateService(persistence, dispatcher, capturingRunner);

        var drained = 0;
        // Any request-supplied selection map takes the persist-then-clear branch; this map selects no variant itself.
        await foreach (var _ in service.RegenerateAsync(conversation.ConversationId, originalId, selectedPath: new Dictionary<Guid, Guid>()))
        {
            drained++;
        }

        AssertEx.True(drained > 0, "Expected the regenerate to stream events.");

        var context = AssertEx.NotNull(capturingRunner.LastContext);
        AssertEx.False(context.Any(message => message.Content.Contains("ancient synopsis", StringComparison.Ordinal)),
            "The path switch cleared the synopsis, so the rerun must not send it.");
        AssertEx.True(context.Any(message => message.Id == oldUserId), "The history the cleared synopsis covered must be sent verbatim again.");
        AssertEx.True(context.Any(message => message.Id == recentUserId), "The answered user turn must still be sent.");
    }

    [Test]
    [Arguments("rt:llamacpp/model-x")]
    [Arguments("gpt-5.6-sol")]
    public async Task RegenerateAsync_WhenTheSynopsisCoversTheAnsweredUserTurn_KeepsTheVerbatimHistory(string model)
    {
        // Guard on the splice: a synopsis that reaches the very user turn the rerun is answering would leave the model
        // with a summary and no question, so that case keeps the pre-cutoff history verbatim and sends no synopsis.
        await using var provider = await BuildProviderAsync("regeneration-compaction-covers-cutoff.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);

        var conversation = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Regen",
            UserId = "node",
            CreatedAtUtc = 10
        });
        _ = await SeedUserTurnAsync(persistence, conversation.ConversationId, "check", 10);
        var ancestorId = await SeedAssistantTurnAsync(persistence, conversation.ConversationId, "checked", 10, "covered result");
        var userMessageId = await SeedUserTurnAsync(persistence, conversation.ConversationId, "what is 2+2?", 11);
        var originalId = await SeedAssistantTurnAsync(persistence, conversation.ConversationId, "four", 12, model: model);

        var seeded = AssertEx.NotNull(await persistence.GetConversationAsync(conversation.ConversationId));
        var userSequence = seeded.Messages.Single(message => message.MessageId == userMessageId).Sequence;
        await persistence.SetCompactionSummaryAsync(new NodeChatSetCompactionSummaryRequest
        {
            ConversationId = conversation.ConversationId,
            Summary = "covers everything",
            CoversToSequence = userSequence,
            UpdatedAtUtc = 14
        });

        var dispatcher = new RecordingWorkerEventDispatcher();
        var capturingRunner = new RegenContextCapturingRunner(dispatcher);
        var service = CreateServiceWithScopeFactory(persistence, capturingRunner, dispatcher, CreateScopeFactory(), allowCloudModelAccess: false);

        var drained = 0;
        await foreach (var item in service.RegenerateAsync(conversation.ConversationId, originalId))
        {
            AssertEx.False(item.NoticeKind == nameof(TurnNoticeKind.ToolHistoryWithheld));
            drained++;
        }

        AssertEx.True(drained > 0, "Expected the regenerate to stream events.");
        var context = AssertEx.NotNull(capturingRunner.LastContext);
        AssertEx.Equal(expected: 3, context.Count);
        AssertEx.Equal(ancestorId, context[1].Id);
        AssertEx.Equal(userMessageId, context[2].Id);
        AssertEx.True(context.All(message => message.ToolExchanges is null));
        AssertEx.False(context.Any(message => message.Content.Contains("covers everything", StringComparison.Ordinal)),
            "A synopsis reaching the answered user turn must not replace it.");
    }

    [Test]
    public async Task RegenerateAsync_ThreadsReasoningEffortIntoRuntimePackage()
    {
        await using var provider = await BuildProviderAsync("regeneration-reasoning.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);

        var conversation = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Regen",
            UserId = "node",
            CreatedAtUtc = 10
        });
        await persistence.PersistUserMessageAsync(new NodeChatPersistUserMessageRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = Guid.NewGuid(),
            Content = "what is 2+2?",
            CreatedAtUtc = 11
        });
        var originalId = Guid.NewGuid();
        var originalCorrelation = new NodeChatMessageCorrelation
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = Guid.NewGuid()
        };
        await persistence.CreateAssistantPlaceholderAsync(new NodeChatCreateAssistantPlaceholderRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = originalCorrelation.RequestId,
            CreatedAtUtc = 12,
            Model = "rt:llamacpp/model-x"
        });
        await persistence.TerminalizeAssistantMessageAsync(new NodeChatTerminalizeMessageRequest
        {
            Correlation = originalCorrelation,
            Status = NodeChatMessageStatusValues.Completed,
            UpdatedAtUtc = 13,
            Content = "four",
            Model = "rt:llamacpp/model-x"
        });

        var dispatcher = new RecordingWorkerEventDispatcher();
        var capturingRunner = new RegenContextCapturingRunner(dispatcher);
        var service = new NodeChatRegenerationService(persistence,
            new ChatInvocationStatePump(ChatPumpTestFactory.Create(persistence), TimeProvider.System),
            new ChatTurnResolver(CreateAgentDefinitionResolver(), CreateAgentDefinitionStore(), CreateOrchestrationResolver(),
                CreateModelCapabilityResolver(),
                NullLogger<ChatTurnResolver>.Instance),
            new NodeChatMutationGuard(persistence),
            new LocalChatRuntimePackageBuilder(),
            capturingRunner,
            dispatcher,
            Options.Create(new LocalChatAgentOptions()),
            StubNodeRuntimeSettings.Create().Build(),
            new NodeChatStreamCancellationRegistry(),
            CreateOfferProvider(),
            CreateDefaultAgentProvider(),
            CreateNodeSettingsStore(),
            CreateLocalDefaultChatModelResolver(),
            CreateMemoryExtractionDispatcher(),
            Substitute.For<IConversationMaintenanceDispatcher>(),
            CreateTurnContextBuilder(),
            Substitute.For<IConversationSandboxStager>(),
            Options.Create(new ChatStreamBudgetOptions()),
            TimeProvider.System,
            new PermissiveToolApprovalPolicy(),
            Substitute.For<IGraphWorkflowStore>(),
            NullLogger<NodeChatRegenerationService>.Instance,
            new GpuWorkGate());

        var drained = 0;
        await foreach (var _ in service.RegenerateAsync(conversation.ConversationId, originalId, "high"))
        {
            drained++;
        }

        AssertEx.True(drained > 0, "Expected the regenerate to stream events.");
        AssertEx.Equal("high", capturingRunner.LastReasoningEffort);
    }

    [Test]
    public async Task RegenerateAsync_WhenReasoningEffortOmitted_LeavesRuntimePackageReasoningNull()
    {
        await using var provider = await BuildProviderAsync("regeneration-reasoning-default.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);

        var conversation = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Regen",
            UserId = "node",
            CreatedAtUtc = 10
        });
        await persistence.PersistUserMessageAsync(new NodeChatPersistUserMessageRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = Guid.NewGuid(),
            Content = "what is 2+2?",
            CreatedAtUtc = 11
        });
        var originalId = Guid.NewGuid();
        var originalCorrelation = new NodeChatMessageCorrelation
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = Guid.NewGuid()
        };
        await persistence.CreateAssistantPlaceholderAsync(new NodeChatCreateAssistantPlaceholderRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = originalCorrelation.RequestId,
            CreatedAtUtc = 12,
            Model = "rt:llamacpp/model-x"
        });
        await persistence.TerminalizeAssistantMessageAsync(new NodeChatTerminalizeMessageRequest
        {
            Correlation = originalCorrelation,
            Status = NodeChatMessageStatusValues.Completed,
            UpdatedAtUtc = 13,
            Content = "four",
            Model = "rt:llamacpp/model-x"
        });

        var dispatcher = new RecordingWorkerEventDispatcher();
        var capturingRunner = new RegenContextCapturingRunner(dispatcher);
        var service = new NodeChatRegenerationService(persistence,
            new ChatInvocationStatePump(ChatPumpTestFactory.Create(persistence), TimeProvider.System),
            new ChatTurnResolver(CreateAgentDefinitionResolver(), CreateAgentDefinitionStore(), CreateOrchestrationResolver(),
                CreateModelCapabilityResolver(),
                NullLogger<ChatTurnResolver>.Instance),
            new NodeChatMutationGuard(persistence),
            new LocalChatRuntimePackageBuilder(),
            capturingRunner,
            dispatcher,
            Options.Create(new LocalChatAgentOptions()),
            StubNodeRuntimeSettings.Create().Build(),
            new NodeChatStreamCancellationRegistry(),
            CreateOfferProvider(),
            CreateDefaultAgentProvider(),
            CreateNodeSettingsStore(),
            CreateLocalDefaultChatModelResolver(),
            CreateMemoryExtractionDispatcher(),
            Substitute.For<IConversationMaintenanceDispatcher>(),
            CreateTurnContextBuilder(),
            Substitute.For<IConversationSandboxStager>(),
            Options.Create(new ChatStreamBudgetOptions()),
            TimeProvider.System,
            new PermissiveToolApprovalPolicy(),
            Substitute.For<IGraphWorkflowStore>(),
            NullLogger<NodeChatRegenerationService>.Instance,
            new GpuWorkGate());

        var drained = 0;
        await foreach (var _ in service.RegenerateAsync(conversation.ConversationId, originalId))
        {
            drained++;
        }

        AssertEx.True(drained > 0, "Expected the regenerate to stream events.");
        AssertEx.True(capturingRunner.LastContext is not null, "Expected the invocation runner to observe the package.");
        AssertEx.True(capturingRunner.LastReasoningEffort is null, "Expected reasoning effort to default to null.");
    }

    [Test]
    public async Task RegenerateAsync_WhenOriginRemote_ThrowsReadOnly()
    {
        await using var provider = await BuildProviderAsync("regeneration-remote.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);

        var conversationId = Guid.NewGuid();
        await persistence.EnsureConversationAsync(new NodeChatEnsureConversationRequest
        {
            ConversationId = conversationId,
            Title = "Remote",
            UserId = "client-node",
            CreatedAtUtc = 10,
            Origin = NodeChatOriginValues.Remote
        });

        var dispatcher = new RecordingWorkerEventDispatcher();
        var service = new NodeChatRegenerationService(persistence,
            new ChatInvocationStatePump(ChatPumpTestFactory.Create(persistence), TimeProvider.System),
            new ChatTurnResolver(CreateAgentDefinitionResolver(), CreateAgentDefinitionStore(), CreateOrchestrationResolver(),
                CreateModelCapabilityResolver(),
                NullLogger<ChatTurnResolver>.Instance),
            new NodeChatMutationGuard(persistence),
            new LocalChatRuntimePackageBuilder(),
            new RegenCompletingRunner(dispatcher),
            dispatcher,
            Options.Create(new LocalChatAgentOptions()),
            StubNodeRuntimeSettings.Create().Build(),
            new NodeChatStreamCancellationRegistry(),
            CreateOfferProvider(),
            CreateDefaultAgentProvider(),
            CreateNodeSettingsStore(),
            CreateLocalDefaultChatModelResolver(),
            CreateMemoryExtractionDispatcher(),
            Substitute.For<IConversationMaintenanceDispatcher>(),
            CreateTurnContextBuilder(),
            Substitute.For<IConversationSandboxStager>(),
            Options.Create(new ChatStreamBudgetOptions()),
            TimeProvider.System,
            new PermissiveToolApprovalPolicy(),
            Substitute.For<IGraphWorkflowStore>(),
            NullLogger<NodeChatRegenerationService>.Instance,
            new GpuWorkGate());

        await AssertEx.ThrowsAsync<NodeChatReadOnlyConversationException>(async () =>
        {
            var drained = 0;
            await foreach (var _ in service.RegenerateAsync(conversationId, Guid.NewGuid()))
            {
                drained++;
            }

            AssertEx.Equal(expected: 0, drained);
        });
    }

    [Test]
    public async Task RegenerateAsync_WhenTheConversationIsUnknown_ThrowsTheTypedNotFound()
    {
        // The type is the contract: LocalChatHub matches on it to forward a legible sentence, where a bare
        // InvalidOperationException reaches the browser as SignalR's generic "An unexpected error occurred".
        await using var provider = await BuildProviderAsync("regeneration-missing-conversation.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);
        var service = CreateMinimalRegenerationService(persistence);

        _ = await AssertEx.ThrowsAsync<NodeChatConversationNotFoundException>(async () =>
        {
            await foreach (var _ in service.RegenerateAsync(Guid.NewGuid(), Guid.NewGuid()))
            {
                // Nothing is ever yielded.
            }
        });
    }

    [Test]
    public async Task RegenerateAsync_WhenTheOriginalMessageIsUnknown_ThrowsTheTypedNotFound()
    {
        await using var provider = await BuildProviderAsync("regeneration-missing-message.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);
        var conversation = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Regen",
            UserId = "node",
            CreatedAtUtc = 10
        });
        var service = CreateMinimalRegenerationService(persistence);

        _ = await AssertEx.ThrowsAsync<NodeChatMessageNotFoundException>(async () =>
        {
            await foreach (var _ in service.RegenerateAsync(conversation.ConversationId, Guid.NewGuid()))
            {
                // Nothing is ever yielded.
            }
        });
    }

    // The regenerate rejects before any runner/dispatcher work, so the collaborators past persistence never run.
    private static NodeChatRegenerationService CreateMinimalRegenerationService(NodeChatPersistenceService persistence)
    {
        var dispatcher = new RecordingWorkerEventDispatcher();
        return new NodeChatRegenerationService(persistence,
            new ChatInvocationStatePump(ChatPumpTestFactory.Create(persistence), TimeProvider.System),
            new ChatTurnResolver(CreateAgentDefinitionResolver(), CreateAgentDefinitionStore(), CreateOrchestrationResolver(),
                CreateModelCapabilityResolver(),
                NullLogger<ChatTurnResolver>.Instance),
            new NodeChatMutationGuard(persistence),
            new LocalChatRuntimePackageBuilder(),
            new RegenCompletingRunner(dispatcher),
            dispatcher,
            Options.Create(new LocalChatAgentOptions()),
            StubNodeRuntimeSettings.Create().Build(),
            new NodeChatStreamCancellationRegistry(),
            CreateOfferProvider(),
            CreateDefaultAgentProvider(),
            CreateNodeSettingsStore(),
            CreateLocalDefaultChatModelResolver(),
            CreateMemoryExtractionDispatcher(),
            Substitute.For<IConversationMaintenanceDispatcher>(),
            CreateTurnContextBuilder(),
            Substitute.For<IConversationSandboxStager>(),
            Options.Create(new ChatStreamBudgetOptions()),
            TimeProvider.System,
            new PermissiveToolApprovalPolicy(),
            Substitute.For<IGraphWorkflowStore>(),
            NullLogger<NodeChatRegenerationService>.Instance,
            new GpuWorkGate());
    }


    [Test]
    public async Task RegenerateAsync_WhenOriginalModelIsCodexCloudModel_OffersToolsAndSkipsGgufResolution()
    {
        // Parity with NodeChatStreamServiceTests.SendMessageAsync_WhenActiveModelIsCodexCloudModel_*: regenerating a
        // turn whose original model is a Codex cloud id must resolve capabilities from the Codex matrix (thinking on +
        // tools per V0=true), NOT the GGUF capability resolver — which is never consulted for the Codex id, and the
        // requested local tool offer IS honored (regression guard for the regen-path Codex gate).
        await using var provider = await BuildProviderAsync("regeneration-codex-capabilities.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);

        const string CodexModel = "gpt-5.6-sol";
        var conversation = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Codex regen",
            UserId = "node",
            CreatedAtUtc = 10
        });
        await persistence.PersistUserMessageAsync(new NodeChatPersistUserMessageRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = Guid.NewGuid(),
            Content = "what is 2+2?",
            CreatedAtUtc = 11
        });
        var originalId = Guid.NewGuid();
        var originalCorrelation = new NodeChatMessageCorrelation
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = Guid.NewGuid()
        };
        // The original assistant turn was produced by the Codex cloud model, so the regenerate resolves that model.
        await persistence.CreateAssistantPlaceholderAsync(new NodeChatCreateAssistantPlaceholderRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = originalCorrelation.RequestId,
            CreatedAtUtc = 12,
            Model = CodexModel
        });
        await persistence.TerminalizeAssistantMessageAsync(new NodeChatTerminalizeMessageRequest
        {
            Correlation = originalCorrelation,
            Status = NodeChatMessageStatusValues.Completed,
            UpdatedAtUtc = 13,
            Content = "four",
            Model = CodexModel
        });

        var dispatcher = new RecordingWorkerEventDispatcher();
        var runner = new RegenCompletingRunner(dispatcher);
        var offerProvider = CreateOfferProvider();
        var gguf = CreateGgufModelCapabilityResolver(new GgufModelCapabilities(SupportsThinking: false, SupportsTools: false, SupportsVision: false));
        var service = new NodeChatRegenerationService(persistence,
            new ChatInvocationStatePump(ChatPumpTestFactory.Create(persistence), TimeProvider.System),
            new ChatTurnResolver(CreateAgentDefinitionResolver(), CreateAgentDefinitionStore(), CreateOrchestrationResolver(),
                CreateModelCapabilityResolver(gguf: gguf),
                NullLogger<ChatTurnResolver>.Instance),
            new NodeChatMutationGuard(persistence),
            new LocalChatRuntimePackageBuilder(),
            runner,
            dispatcher,
            Options.Create(new LocalChatAgentOptions
            {
                EnableTools = true
            }),
            StubNodeRuntimeSettings.Create().WithEnableTools(true).Build(),
            new NodeChatStreamCancellationRegistry(),
            offerProvider,
            CreateDefaultAgentProvider(),
            CreateNodeSettingsStore(),
            CreateLocalDefaultChatModelResolver(),
            CreateMemoryExtractionDispatcher(),
            Substitute.For<IConversationMaintenanceDispatcher>(),
            CreateTurnContextBuilder(),
            Substitute.For<IConversationSandboxStager>(),
            Options.Create(new ChatStreamBudgetOptions()),
            TimeProvider.System,
            new PermissiveToolApprovalPolicy(),
            Substitute.For<IGraphWorkflowStore>(),
            NullLogger<NodeChatRegenerationService>.Instance,
            new GpuWorkGate());

        var drained = 0;
        await foreach (var _ in service.RegenerateAsync(conversation.ConversationId, originalId, useLocalTools: true))
        {
            drained++;
        }

        AssertEx.True(drained > 0, "Expected the regenerate to stream events.");

        // The GGUF resolver is never consulted for a Codex model id — capabilities come from the Codex matrix.
        await gguf.DidNotReceive().ResolveOrNullAsync(CodexModel, Arg.Any<CancellationToken>());

        // Tool calling is enabled for all Codex ids (V0=true), so the requested local tool offer is honored on
        // regenerate. It is requested with isCloudModel: true so the knowledge-tool provider-locality gate applies.
        _ = offerProvider.Received().GetOfferedToolsAsync(CodexModel, true, Arg.Any<ExternalProviderCloudGrants?>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task RegenerateAsync_WhenOnlyClientTokenCancelledMidStream_RunReachesTerminalAndVariantCompletes()
    {
        // A SignalR disconnect cancels ONLY the client cancellationToken (the SSE forward loop), never the
        // run/pump. The run must keep going on the unlinked runCancellation and the variant must persist Completed —
        // never Cancelled/Interrupted from the client connection dropping. This matches the send path; linking
        // the run CTS to the client token would cancel it unconditionally.
        await using var provider = await BuildProviderAsync("regeneration-client-cancel.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);
        var (conversation, originalId) = await SeedCompletedOriginalAsync(persistence);

        var dispatcher = new RecordingWorkerEventDispatcher();
        var runner = new RegenGatedCompletingRunner(dispatcher);
        var service = CreateService(persistence, runner, dispatcher, new NodeChatStreamCancellationRegistry());

        using var clientCts = new CancellationTokenSource();
        var newVariantId = Guid.Empty;
        var consumer = Task.Run(async () =>
        {
            try
            {
                await foreach (var streamEvent in service.RegenerateAsync(conversation.ConversationId, originalId, cancellationToken: clientCts.Token))
                {
                    if (streamEvent.Type == ChatStreamEventTypes.AssistantPending)
                    {
                        newVariantId = streamEvent.MessageId;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Expected: the client token cancelled the SSE forward loop. The run/pump keep going underneath.
            }
        });

        await runner.Started;
        // The client "disconnects" mid-stream, then the run is allowed to finish.
        await clientCts.CancelAsync();
        runner.Release();
        await consumer;

        var loaded = AssertEx.NotNull(await persistence.GetConversationAsync(conversation.ConversationId));
        var variant = loaded.Messages.Single(message => message.MessageId == newVariantId);
        AssertEx.Equal(NodeChatMessageStatusValues.Completed, variant.Status);
        AssertEx.Equal("gated answer done", variant.Content);
    }

    [Test]
    public async Task RegenerateAsync_WhenTornDownBeforeOwnership_TerminalizesVariantInterrupted()
    {
        // A disconnect BEFORE run ownership is established (the enumerator is disposed after the Pending
        // frame but before the pump/runner exist) must terminalize the variant Interrupted via the shared
        // PreOwnershipTerminalizationGuard — not leave it stranded Pending/Queued until the restart reaper.
        await using var provider = await BuildProviderAsync("regeneration-preownership.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);
        var (conversation, originalId) = await SeedCompletedOriginalAsync(persistence);

        var dispatcher = new RecordingWorkerEventDispatcher();
        var runner = new RegenGatedCompletingRunner(dispatcher);
        var service = CreateService(persistence, runner, dispatcher, new NodeChatStreamCancellationRegistry());

        var enumerator = service.RegenerateAsync(conversation.ConversationId, originalId).GetAsyncEnumerator();
        Guid newVariantId;
        try
        {
            AssertEx.True(await enumerator.MoveNextAsync(), "Expected the first (Pending) frame.");
            AssertEx.Equal(ChatStreamEventTypes.AssistantPending, enumerator.Current.Type);
            newVariantId = enumerator.Current.MessageId;
        }
        finally
        {
            // Dispose while suspended at the Pending yield — before OwnershipEstablished — so the pre-ownership guard runs.
            await enumerator.DisposeAsync();
        }

        var loaded = AssertEx.NotNull(await persistence.GetConversationAsync(conversation.ConversationId));
        var variant = loaded.Messages.Single(message => message.MessageId == newVariantId);
        AssertEx.Equal(NodeChatMessageStatusValues.Interrupted, variant.Status);
    }

    [Test]
    public async Task RegenerateAsync_WhenUserCancelsThroughRegistry_TerminalizesVariantCancelled()
    {
        // Regression guard: a genuine user Stop (routed through the cancellation registry) must still cancel
        // the run — user-cancel is kept while the run is decoupled from the client connection.
        await using var provider = await BuildProviderAsync("regeneration-user-cancel.sqlite");
        var persistence = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);
        var (conversation, originalId) = await SeedCompletedOriginalAsync(persistence);

        var dispatcher = new RecordingWorkerEventDispatcher();
        var runner = new RegenGatedCompletingRunner(dispatcher);
        var registry = new NodeChatStreamCancellationRegistry();
        var service = CreateService(persistence, runner, dispatcher, registry);

        var newVariantId = Guid.Empty;
        var requestId = Guid.Empty;
        var consumer = Task.Run(async () =>
        {
            try
            {
                await foreach (var streamEvent in service.RegenerateAsync(conversation.ConversationId, originalId))
                {
                    if (streamEvent.Type == ChatStreamEventTypes.AssistantPending)
                    {
                        newVariantId = streamEvent.MessageId;
                        requestId = streamEvent.RequestId;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // A user cancel may surface as an OCE depending on drain timing; the persisted terminal is authoritative.
            }
        });

        await runner.Started;
        AssertEx.True(registry.TryCancel(new NodeChatMessageCorrelation
        {
            ConversationId = conversation.ConversationId,
            MessageId = newVariantId,
            RequestId = requestId
        }), "The active stream must be found and cancelled.");
        await consumer;

        var loaded = AssertEx.NotNull(await persistence.GetConversationAsync(conversation.ConversationId));
        var variant = loaded.Messages.Single(message => message.MessageId == newVariantId);
        AssertEx.Equal(NodeChatMessageStatusValues.Cancelled, variant.Status);
    }

    // Seeds a conversation with one completed user + assistant turn (the "original" to regenerate) carrying an explicit
    // model, so the regenerate resolves that model and does not touch the local-default resolver.
    private static async Task<(NodeChatConversationDto Conversation, Guid OriginalId)> SeedCompletedOriginalAsync(NodeChatPersistenceService persistence)
    {
        var conversation = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Regen",
            UserId = "node",
            CreatedAtUtc = 10
        });
        await persistence.PersistUserMessageAsync(new NodeChatPersistUserMessageRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = Guid.NewGuid(),
            Content = "what is 2+2?",
            CreatedAtUtc = 11
        });
        var originalId = Guid.NewGuid();
        var originalCorrelation = new NodeChatMessageCorrelation
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = Guid.NewGuid()
        };
        await persistence.CreateAssistantPlaceholderAsync(new NodeChatCreateAssistantPlaceholderRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = originalId,
            RequestId = originalCorrelation.RequestId,
            CreatedAtUtc = 12,
            Model = "rt:llamacpp/model-x"
        });
        await persistence.TerminalizeAssistantMessageAsync(new NodeChatTerminalizeMessageRequest
        {
            Correlation = originalCorrelation,
            Status = NodeChatMessageStatusValues.Completed,
            UpdatedAtUtc = 13,
            Content = "four",
            Model = "rt:llamacpp/model-x"
        });
        return (conversation, originalId);
    }

    private static NodeChatRegenerationService CreateService(NodeChatPersistenceService persistence,
        IInvocationRunner runner,
        RecordingWorkerEventDispatcher dispatcher,
        NodeChatStreamCancellationRegistry registry)
    {
        return new NodeChatRegenerationService(persistence,
            new ChatInvocationStatePump(ChatPumpTestFactory.Create(persistence), TimeProvider.System),
            new ChatTurnResolver(CreateAgentDefinitionResolver(), CreateAgentDefinitionStore(), CreateOrchestrationResolver(),
                CreateModelCapabilityResolver(),
                NullLogger<ChatTurnResolver>.Instance),
            new NodeChatMutationGuard(persistence),
            new LocalChatRuntimePackageBuilder(),
            runner,
            dispatcher,
            Options.Create(new LocalChatAgentOptions()),
            StubNodeRuntimeSettings.Create().Build(),
            registry,
            CreateOfferProvider(),
            CreateDefaultAgentProvider(),
            CreateNodeSettingsStore(),
            CreateLocalDefaultChatModelResolver(),
            CreateMemoryExtractionDispatcher(),
            Substitute.For<IConversationMaintenanceDispatcher>(),
            CreateTurnContextBuilder(),
            Substitute.For<IConversationSandboxStager>(),
            Options.Create(new ChatStreamBudgetOptions()),
            TimeProvider.System,
            new PermissiveToolApprovalPolicy(),
            Substitute.For<IGraphWorkflowStore>(),
            NullLogger<NodeChatRegenerationService>.Instance,
            new GpuWorkGate());
    }

    private Task<ServiceProvider> BuildProviderAsync(string fileName) =>
        NodeChatTestProvider.BuildAsync(Path.Combine(_rootPath, fileName), pooled: true);

    // Builds a regeneration service wired with the given scope factory (KB retrieval path) and cloud-egress opt-in,
    // mirroring the inline construction the other regen tests use. cloud-vs-local is chosen by the original turn's model.
    private static NodeChatRegenerationService CreateServiceWithScopeFactory(NodeChatPersistenceService persistence,
        IInvocationRunner runner,
        RecordingWorkerEventDispatcher dispatcher,
        IServiceScopeFactory scopeFactory,
        bool allowCloudModelAccess = false,
        FakeModelTrustResolver? trustResolver = null,
        IConversationUploadedFileStore? files = null,
        IConversationSandboxStager? stager = null,
        bool vision = false,
        IConversationMaintenanceDispatcher? maintenance = null)
    {
        return new NodeChatRegenerationService(persistence,
            new ChatInvocationStatePump(ChatPumpTestFactory.Create(persistence), TimeProvider.System),
            new ChatTurnResolver(CreateAgentDefinitionResolver(), CreateAgentDefinitionStore(), CreateOrchestrationResolver(),
                CreateModelCapabilityResolver(CreateGgufModelCapabilityResolver(new GgufModelCapabilities(SupportsThinking: true, SupportsTools: true, SupportsVision: vision)),
                    trustResolver: trustResolver),
                NullLogger<ChatTurnResolver>.Instance),
            new NodeChatMutationGuard(persistence),
            new LocalChatRuntimePackageBuilder(),
            runner,
            dispatcher,
            Options.Create(new LocalChatAgentOptions()),
            StubNodeRuntimeSettings.Create().WithAllowCloudModelAccess(allowCloudModelAccess).WithEnableTools(stager is not null).Build(),
            new NodeChatStreamCancellationRegistry(),
            stager is null ? CreateOfferProvider() : CreateOfferProvider(CreateLocalToolDto(CoderToolDefinition.ReadFileToolName, "{\"type\":\"object\"}")),
            CreateDefaultAgentProvider(),
            CreateNodeSettingsStore(),
            CreateLocalDefaultChatModelResolver(),
            CreateMemoryExtractionDispatcher(),
            maintenance ?? Substitute.For<IConversationMaintenanceDispatcher>(),
            CreateTurnContextBuilder(files, scopeFactory: scopeFactory),
            stager ?? Substitute.For<IConversationSandboxStager>(),
            Options.Create(new ChatStreamBudgetOptions()),
            TimeProvider.System,
            new PermissiveToolApprovalPolicy(),
            Substitute.For<IGraphWorkflowStore>(),
            NullLogger<NodeChatRegenerationService>.Instance,
            new GpuWorkGate());
    }

    private static OrchestrationSpec CreateSampleSpec()
    {
        return new OrchestrationSpec
        {
            TriageParticipantKey = "a",
            MaxTurnsPerAgent = 6,
            ReturnToPrevious = false,
            Participants =
            [
                new OrchestrationSpecParticipant
                {
                    Key = "a",
                    Name = "Triage",
                    Instructions = "Triage.",
                    ModelId = "qwen3:8b",
                    Tools = []
                },
                new OrchestrationSpecParticipant
                {
                    Key = "b",
                    Name = "Specialist",
                    Instructions = "Specialist.",
                    ModelId = "qwen3:8b",
                    Tools = []
                }
            ],
            Edges =
            [
                new OrchestrationSpecEdge
                {
                    FromKey = "a",
                    ToKey = "b"
                }
            ]
        };
    }

    private static AllowedToolDto CreateLocalToolDto(string name, string parameterSchema)
    {
        return new AllowedToolDto
        {
            Id = Guid.NewGuid(),
            Name = name,
            Location = ToolLocation.ClientLocal,
            ParameterSchema = parameterSchema,
            RequiresApproval = false
        };
    }

    // beforeStreaming lets a test raise dispatcher traffic (an approval, a notice) from INSIDE the run, which is the
    // only point at which the service's handlers are subscribed. Optional, so every existing construction is unchanged.
    private sealed class RegenCompletingRunner : InvocationRunnerStub
    {
        private readonly RecordingWorkerEventDispatcher _dispatcher;
        private readonly Func<Guid, Task>? _beforeStreaming;

        public RegenCompletingRunner(RecordingWorkerEventDispatcher dispatcher, Func<Guid, Task>? beforeStreaming = null)
        {
            _dispatcher = dispatcher;
            _beforeStreaming = beforeStreaming;
        }

        public override async Task RunAsync(InvocationExecutionContext context, CancellationToken cancellationToken = default)
        {
            if (_beforeStreaming is not null)
            {
                await _beforeStreaming(context.Package.InvocationId);
            }

            await _dispatcher.ReportInvocationStreamChunkAsync(context.Package.InvocationId, "regenerated answer");
            await _dispatcher.ReportInvocationCompletedAsync(context.Package.InvocationId, inputTokens: 5, outputTokens: 2, totalTokens: 7, reasoningTokens: 0);
        }
    }

    private sealed class RegenContextCapturingRunner : InvocationRunnerStub
    {
        private readonly RecordingWorkerEventDispatcher _dispatcher;

        public RegenContextCapturingRunner(RecordingWorkerEventDispatcher dispatcher)
        {
            _dispatcher = dispatcher;
        }

        // The conversation context handed to the most recent invocation; the test asserts the variant
        // regenerate never includes a sibling assistant answer.
        public IReadOnlyList<ConversationMessageDto>? LastContext { get; private set; }
        public RuntimePackage? LastPackage { get; private set; }

        // The reasoning effort carried on the runtime package; the test asserts the regenerate honors the
        // current reasoning selection threaded from the hub.
        public string? LastReasoningEffort { get; private set; }

        // The offer list carried on the runtime package; the test asserts the local tool catalog reaches the
        // runtime package on regenerate only when the client opted in.
        public IReadOnlyList<AllowedToolDto> LastAllowedTools { get; private set; } = [];

        // The system prompt and agent-definition version carried on the runtime package; the binding test asserts a
        // bound definition's persona + version reach the regenerate path (a missed hydration site = divergent reruns).
        public string? LastSystemPrompt { get; private set; }
        public int LastAgentDefinitionVersion { get; private set; }

        // The model the runtime package ran on; the effective-model tests assert the dropdown pick / pin precedence.
        public string? LastModelProfile { get; private set; }
        public OrchestrationSpec? LastOrchestrationSpec { get; private set; }

        // The timeout block carried on the runtime package; the node-settings test asserts the operator's
        // "Maximum message request timeout" reaches a regenerated turn too, not just the send path.
        public TimeoutSettings? LastTimeouts { get; private set; }

        // The per-turn sampling overrides carried on the runtime package; the sampling tests assert the developer-mode
        // knobs reach a regenerated turn too, and that an override-free rerun still carries none.
        public SamplingOptions? LastSamplingOptions { get; private set; }

        public bool LastAutoAcceptWebContent { get; private set; }

        // Hits the run records the way search_knowledge_base does inside the tool loop.
        public IReadOnlyList<KnowledgeSearchHit> ToolHits { get; init; } = [];

        // The collection the knowledge-base tools were fixed to while the rerun executed.
        public string? PinnedCollectionInRun { get; private set; }

        public override async Task RunAsync(InvocationExecutionContext context, CancellationToken cancellationToken = default)
        {
            foreach (var hit in ToolHits)
            {
                TurnKnowledgeSourceCollector.Add(hit);
            }

            PinnedCollectionInRun = TurnKnowledgeSourceCollector.PinnedCollectionId;
            LastAutoAcceptWebContent = context.Package.AutoAcceptWebContent;
            LastPackage = context.Package;
            LastContext = context.Package.ConversationContext;
            LastReasoningEffort = context.Package.ReasoningEffort;
            LastAllowedTools = context.Package.AllowedTools;
            LastSystemPrompt = context.Package.ResolvedSystemPrompt;
            LastAgentDefinitionVersion = context.Package.AgentDefinitionVersion;
            LastModelProfile = context.Package.ModelProfile;
            LastOrchestrationSpec = context.Package.OrchestrationSpec;
            LastTimeouts = context.Package.Timeouts;
            LastSamplingOptions = context.Package.SamplingOptions;
            await _dispatcher.ReportTurnContextWindowAsync(context.Package.InvocationId, contextCapacityTokens: 8192, reservedOutputTokens: 1024);
            await _dispatcher.ReportInvocationStreamChunkAsync(context.Package.InvocationId, "regenerated answer");
            await _dispatcher.ReportInvocationCompletedAsync(context.Package.InvocationId, inputTokens: 5, outputTokens: 2, totalTokens: 7, reasoningTokens: 0);
        }
    }

    private sealed class RegenToolEmittingRunner : InvocationRunnerStub
    {
        private readonly RecordingWorkerEventDispatcher _dispatcher;

        public RegenToolEmittingRunner(RecordingWorkerEventDispatcher dispatcher)
        {
            _dispatcher = dispatcher;
        }

        public override async Task RunAsync(InvocationExecutionContext context, CancellationToken cancellationToken = default)
        {
            await _dispatcher.ReportToolCallLifecycleAsync(new ToolCallLifecyclePayload
            {
                InvocationId = context.Package.InvocationId,
                ToolCallId = "call-1",
                ToolName = "weather",
                Phase = ToolCallLifecyclePhase.Requested,
                Arguments = "{\"city\":\"berlin\"}",
                RequiresApproval = false
            });
            await _dispatcher.ReportToolCallLifecycleAsync(new ToolCallLifecyclePayload
            {
                InvocationId = context.Package.InvocationId,
                ToolCallId = "call-1",
                ToolName = "weather",
                Phase = ToolCallLifecyclePhase.Completed,
                Result = "sunny",
                IsError = false
            });
            await _dispatcher.ReportInvocationStreamChunkAsync(context.Package.InvocationId, "regenerated answer");
            await _dispatcher.ReportInvocationCompletedAsync(context.Package.InvocationId, inputTokens: 5, outputTokens: 2, totalTokens: 7, reasoningTokens: 0);
        }
    }

    // Streams one chunk, signals Started, then blocks until Release() (or the run token cancels — honoring a genuine
    // user cancel), then finishes Completed. Lets a test interleave a client-token cancel / teardown / user cancel with
    // an in-flight run.
    private sealed class RegenGatedCompletingRunner : InvocationRunnerStub
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly RecordingWorkerEventDispatcher _dispatcher;

        public RegenGatedCompletingRunner(RecordingWorkerEventDispatcher dispatcher)
        {
            _dispatcher = dispatcher;
        }

        public Task Started => _started.Task;

        public void Release()
        {
            _release.TrySetResult();
        }

        public override async Task RunAsync(InvocationExecutionContext context, CancellationToken cancellationToken = default)
        {
            await _dispatcher.ReportInvocationStreamChunkAsync(context.Package.InvocationId, "gated answer");
            _started.TrySetResult();

            // Honor a genuine user cancel (runCancellation) while blocked; a client-token disconnect never reaches here.
            await _release.Task.WaitAsync(cancellationToken);

            await _dispatcher.ReportInvocationStreamChunkAsync(context.Package.InvocationId, " done");
            await _dispatcher.ReportInvocationCompletedAsync(context.Package.InvocationId, inputTokens: 5, outputTokens: 2, totalTokens: 7, reasoningTokens: 0);
        }
    }
}
