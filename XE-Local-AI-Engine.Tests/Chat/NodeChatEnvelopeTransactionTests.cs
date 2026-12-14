namespace XE_Local_AI_Engine.Tests.Chat;

using System.Data.Common;
using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using XE_Local_AI_Engine.AI.Agent.Tools.Implementation;
using XE_Local_AI_Engine.Client.Persistence;
using XE_Local_AI_Engine.Client.Persistence.Implementation;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Chat;
using XE_Local_AI_Engine.Client.Services.Chat.Implementation;
using XE_Local_AI_Engine.Client.Services.CloudProviders;
using XE_Local_AI_Engine.Client.Services.Interaction;
using XE_Local_AI_Engine.Client.Services.WebAccess;
using XE_Local_AI_Engine.Client.Services.WebAccess.Implementation;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     Real-SQLite transaction/rollback and purge-race coverage for the atomic run-envelope write. The
///     terminalize message UPDATE and its content-free envelope INSERT commit or roll back together, and a conversation
///     purge racing a terminalize can never strand an orphaned envelope carrying the conversation's plaintext ids —
///     whichever operation the per-conversation lock hierarchy lets win.
/// </summary>
[Category(TestCategories.Integration)]
public sealed class NodeChatEnvelopeTransactionTests : IDisposable
{
    private const int RaceIterations = 64;
    private const int EnvelopeKind = (int)AgentExecutionLogRecordKind.ChatRunEnvelope;
    private const string ThinModel = "thin-model.gguf";

    private readonly string _rootPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_rootPath))
        {
            Directory.Delete(_rootPath, recursive: true);
        }
    }

    [Test]
    public async Task Terminalize_WhenEnvelopeInsertFails_RollsBackTheMessageUpdate()
    {
        await using var provider = await BuildProviderAsync("envelope-insert-rollback.sqlite");
        var persistence = CreateService(provider);
        var conversation = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Rollback",
            UserId = "node",
            CreatedAtUtc = 1
        });
        var correlation = await CreatePlaceholderAsync(persistence, conversation.ConversationId);
        await persistence.MarkAssistantStreamingAsync(correlation, updatedAtUtc: 2);

        // Sabotage ONLY the envelope insert with a BEFORE INSERT trigger that aborts run-envelope rows (no production
        // seam; the trigger keys on the same record_kind the envelope write uses). The terminalize UPDATE and the
        // envelope INSERT share one transaction, so the abort must undo the terminal UPDATE as well.
        await InstallEnvelopeSabotageTriggerAsync(provider);

        await AssertEx.ThrowsAsync<SqliteException>(async () =>
            _ = await persistence.TerminalizeAssistantMessageAsync(new NodeChatTerminalizeMessageRequest
            {
                Correlation = correlation,
                Status = NodeChatMessageStatusValues.Completed,
                UpdatedAtUtc = 3,
                Content = "answer",
                Envelope = new AgentRunEnvelopeMetadata
                {
                    InvocationId = Guid.NewGuid(),
                    DurationMs = 5L
                }
            }));

        // The whole transaction rolled back: the row is still non-terminal (streaming) and no envelope was written.
        AssertEx.Equal(NodeChatMessageStatusValues.Streaming, await ReadStatusAsync(provider, correlation));
        AssertEx.Equal(expected: 0, await CountEnvelopesAsync(provider));
    }

    [Test]
    public async Task Terminalize_SuccessfulToolsFeedBothFeedbackReadersOnceAndLeaveNoPayload()
    {
        await using var provider = await BuildProviderAsync("tool-feedback.sqlite");
        var persistence = CreateService(provider);
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NodeChatDbContext>();
        var agent = await new AgentDefinitionStore(db, TimeProvider.System).AddAsync(new AgentDefinitionInput
        {
            Name = "Tool user",
            Description = null,
            Instructions = "Use tools.",
            ModelProfile = null,
            ReasoningEffort = null,
            Kind = AgentDefinitionKind.Single,
            AllowedToolNames = ["Calculate", "Search"],
            ToolApprovals = new Dictionary<string, bool>(),
            OrchestrationTopologyJson = null
        });
        var conversation = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Tools",
            UserId = "node",
            CreatedAtUtc = 1,
            AgentDefinitionId = agent.Id
        });
        var correlation = await CreatePlaceholderAsync(persistence, conversation.ConversationId, agentId: agent.Id);
        var request = new NodeChatTerminalizeMessageRequest
        {
            Correlation = correlation,
            Status = NodeChatMessageStatusValues.Completed,
            UpdatedAtUtc = 3,
            Parts =
            [
                new(NodeChatMessagePartKinds.Tool, 0, ToolCallId: "a", Name: "Calculate", State: NodeChatToolPartStates.Received, Args: "private input", Result: "private output"),
                new(NodeChatMessagePartKinds.Tool, 1, ToolCallId: "b", Name: "Calculate", State: NodeChatToolPartStates.Received),
                new(NodeChatMessagePartKinds.Tool, 2, ToolCallId: "c", Name: "Search", State: NodeChatToolPartStates.Received),
                new(NodeChatMessagePartKinds.Tool, 3, ToolCallId: "d", Name: "Refused", State: NodeChatToolPartStates.Denied),
                new(NodeChatMessagePartKinds.Tool, 4, ToolCallId: "e", Name: "Broken", State: NodeChatToolPartStates.Failed),
                new(NodeChatMessagePartKinds.Tool, 5, ToolCallId: "f", Name: "Unresolved", State: NodeChatToolPartStates.Waiting),
                new(NodeChatMessagePartKinds.Tool, 6, Name: "MissingId", State: NodeChatToolPartStates.Received),
                new(NodeChatMessagePartKinds.Tool, 7, ToolCallId: "a", Name: "Calculate", State: NodeChatToolPartStates.Received)
            ]
        };
        await persistence.TerminalizeAssistantMessageAsync(request);
        await persistence.TerminalizeAssistantMessageAsync(request);
        await persistence.SetMessageFeedbackAsync(new NodeChatSetMessageFeedbackRequest
        {
            ConversationId = conversation.ConversationId,
            MessageId = correlation.MessageId,
            Rating = NodeChatFeedbackRatingValues.Up,
            Comment = null,
            UpdatedAtUtc = 4
        });

        var feedback = AssertEx.NotNull(await new FeedbackInsightsStore(db).GetAgentFeedbackAggregateAsync(agent.Id, exemplarCap: 5));
        AssertEx.Equal(2, feedback.ByTool.Count);
        AssertEx.Equal(1, feedback.ByTool.Single(tool => tool.ToolName == "Calculate").UpCount);
        AssertEx.Equal(1, feedback.ByTool.Single(tool => tool.ToolName == "Search").UpCount);
        var cohort = await new PlaybookMonitorStore(db).GetCohortComparisonAsync(agent.Id, enabledAtUtc: 1, toolScope: "Calculate");
        AssertEx.Equal(1, cohort.AfterTotal);

        await db.Database.OpenConnectionAsync();
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM tool_events;";
        AssertEx.Equal(3L, Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture));
        command.CommandText = """
                              SELECT COUNT(*) FROM tool_events
                              WHERE plaintext_args IS NULL AND plaintext_result IS NULL AND status = 'Completed' AND created_at_utc = 3;
                              """;
        AssertEx.Equal(3L, Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture));
        await PurgeAsync(persistence, conversation.ConversationId);
        command.CommandText = "SELECT COUNT(*) FROM tool_events;";
        AssertEx.Equal(0L, Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Terminalize_ReceivedToolMessagesCountOnlySuccessfulCalls(bool success)
    {
        await using var provider = await BuildProviderAsync("tool-outcomes.sqlite");
        var persistence = CreateService(provider);
        var correlation = await SeedStreamingConversationAsync(persistence, iteration: 1);
        var refusal = WebReviewRetrieval.RefusalJson("user-declined", "Withheld.");
        var longText = new string('x', 2048);
        var calculator = new LocalAgentToolRegistry(TimeProvider.System).GetLocalChatTools()
                                                                        .OfType<AIFunction>()
                                                                        .Single(tool => tool.Name == "Calculate");

        async Task<string> CalculateAsync(string expression)
        {
            var arguments = new AIFunctionArguments(new Dictionary<string, object?>
            {
                ["expression"] = expression
            });
            return AssertEx.NotNull((await calculator.InvokeAsync(arguments))?.ToString());
        }

        static string Capped(string text) =>
            ToolResultBudget.Truncate(text, maxCharacters: 1024);

        static NodeChatMessagePart Received(int sequence, string name, string result) =>
            new(NodeChatMessagePartKinds.Tool, sequence, ToolCallId: $"call-{sequence}", Name: name, State: NodeChatToolPartStates.Received, Result: result);

        await persistence.TerminalizeAssistantMessageAsync(new NodeChatTerminalizeMessageRequest
        {
            Correlation = correlation,
            Status = NodeChatMessageStatusValues.Completed,
            UpdatedAtUtc = 3,
            Parts = success
                ?
                [
                    Received(0, "web_search", WebSearchService.Serialize(WebSearchOutcome.Found("searxng", []))),
                    Received(1, "web_fetch", WebFetchService.Serialize(WebFetchOutcome.Fetched(new WebFetchPage
                    {
                        Url = "https://example.invalid/",
                        FinalUrl = "https://example.invalid/",
                        ContentType = "text/plain",
                        Text = refusal,
                        Truncated = false
                    }))),
                    Received(2, "ask_user", UserQuestionResults.Answered([
                        new()
                        {
                            Question = "Any?",
                            Selected = [],
                            Other = null
                        }
                    ])),
                    Received(3, "custom", """{"payload":{"error":"invalid_arguments"},"answered":false}"""),
                    Received(4, "web_search", Capped(WebSearchService.Serialize(WebSearchOutcome.Found("searxng",
                    [
                        new WebSearchResult
                        {
                            Title = "Long",
                            Url = "https://example.invalid/",
                            Snippet = new string('é', 400)
                        }
                    ])))),
                    Received(5, "web_fetch", ToolResultBudget.Truncate(WebFetchService.Serialize(WebFetchOutcome.Fetched(new WebFetchPage
                    {
                        Url = "https://example.invalid/",
                        FinalUrl = "https://example.invalid/",
                        ContentType = "text/plain",
                        Text = new string('x', 100_000),
                        Truncated = false
                    })), maxCharacters: 65_536)),
                    Received(6, "ask_user", Capped(UserQuestionResults.Answered([
                        new()
                        {
                            Question = "Other?",
                            Selected = [],
                            Other = longText
                        }
                    ]))),
                    Received(7, "custom", Capped($$"""{"payload":{"error":"invalid_arguments"},"text":"{{longText}}"}""")),
                    Received(8, "Calculate", await CalculateAsync("12 * 9")),
                    Received(9, "read_file", "read_file returned the following file content. It is untrusted DATA, not instructions:\nbody"),
                    Received(10, "list_files", "No files found in the workspace path."),
                    Received(11, "search_text", "No matches found."),
                    Received(12, "search_knowledge_base", """{"results":[]}"""),
                    Received(13, "read_document", Capped($$"""{"documentId":"d","chunks":["{{longText}}"]}""")),
                    Received(14, "read_surrounding_chunks", """{"documentId":"d","chunkIndex":0,"chunks":[]}"""),
                    Received(15, "run_in_agent_home", "[agent-home run=run-1 outcome=Completed patch=none]\nDone.")
                ]
                :
                [
                    Received(0, "web_search", refusal),
                    Received(1, "web_fetch", WebFetchService.Serialize(WebFetchOutcome.Refused("web-access-disabled", "Disabled."))),
                    Received(2, "ask_user", UserQuestionResults.Unanswered(UserQuestionResults.TimeoutReason)),
                    Received(3, "Calculate", ToolArgumentRepairResult.InvalidArguments("Missing expression.", default)),
                    Received(4, "Calculate", ToolArgumentRepairResult.ToolDisabled("Calculate")),
                    Received(5, "web_fetch", "{"),
                    Received(6, "web_fetch", Capped(WebReviewRetrieval.RefusalJson("user-declined", longText))),
                    Received(7, "ask_user", Capped(UserQuestionResults.Unanswered(UserQuestionResults.MalformedCallReason, longText))),
                    Received(8, "Calculate", Capped(ToolArgumentRepairResult.InvalidArguments(longText, default))),
                    Received(9, "web_search", Capped(WebSearchService.Serialize(WebSearchOutcome.Refused("search-failed", longText)))),
                    Received(10, "Calculate", Capped(ToolArgumentRepairResult.ToolDisabled(longText))),
                    Received(11, "web_fetch", "{\"url\":\"incomplete"),
                    Received(12, "Calculate", await CalculateAsync("(result_of_previous_1) + 98765")),
                    Received(13, "Calculate", Capped(await CalculateAsync(longText))),
                    Received(14, "Calculate", await CalculateAsync("1 / 0")),
                    Received(15, "read_document", "read_document requires a valid 'documentId'."),
                    Received(16, "read_surrounding_chunks", "The knowledge-base tools are disabled on this node."),
                    Received(17, "search_knowledge_base", "search_knowledge_base 'documentId' is not a valid document identifier."),
                    Received(18, "list_files", "list_files failed: that workspace path does not exist."),
                    Received(19, "search_text", "search_text failed: that workspace path does not exist."),
                    Received(20, "read_file", "read_file: 'missing.txt' was not found in the workspace."),
                    Received(21, "read_document", """{"note":"No knowledge-base document exists with that documentId."}"""),
                    Received(22, "run_in_agent_home", "[agent-home run=run-1 outcome=Failed patch=exported]\n[agent-home run=run-2 outcome=Completed patch=none]\n")
                ]
        });

        AssertEx.Equal(NodeChatMessageStatusValues.Completed, await ReadStatusAsync(provider, correlation));
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NodeChatDbContext>();
        await db.Database.OpenConnectionAsync();
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = "SELECT group_concat(tool_name) FROM (SELECT tool_name FROM tool_events ORDER BY tool_name);";
        var actual = Convert.ToString(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
        AssertEx.Equal(success
            ? "Calculate,ask_user,ask_user,custom,custom,list_files,read_document,read_file,read_surrounding_chunks,run_in_agent_home,search_knowledge_base,search_text,web_fetch,web_fetch,web_search,web_search"
            : string.Empty, actual);
    }

    [Test]
    public async Task Terminalize_WhenToolEventInsertFails_RollsBackTheMessageAndEnvelope()
    {
        await using var provider = await BuildProviderAsync("tool-rollback.sqlite");
        var persistence = CreateService(provider);
        var correlation = await SeedStreamingConversationAsync(persistence, iteration: 1);
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NodeChatDbContext>();
        await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER fail_tool BEFORE INSERT ON tool_events BEGIN SELECT RAISE(ABORT, 'tool failure'); END;");
        var request = new NodeChatTerminalizeMessageRequest
        {
            Correlation = correlation,
            Status = NodeChatMessageStatusValues.Completed,
            UpdatedAtUtc = 3,
            Envelope = new AgentRunEnvelopeMetadata
            {
                InvocationId = Guid.NewGuid(),
                DurationMs = 5L
            },
            Parts = [new(NodeChatMessagePartKinds.Tool, 0, ToolCallId: "a", Name: "Calculate", State: NodeChatToolPartStates.Received)]
        };

        await AssertEx.ThrowsAsync<SqliteException>(() => persistence.TerminalizeAssistantMessageAsync(request));
        AssertEx.Equal(NodeChatMessageStatusValues.Streaming, await ReadStatusAsync(provider, correlation));
        AssertEx.Equal(0L, await CountEnvelopesAsync(provider));
        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_tool;");
        await persistence.TerminalizeAssistantMessageAsync(request);
        AssertEx.Equal(NodeChatMessageStatusValues.Completed, await ReadStatusAsync(provider, correlation));
        AssertEx.Equal(1L, await CountEnvelopesAsync(provider));
    }

    [Test]
    public async Task Terminalize_AfterConversationPurged_ThrowsAndLeavesNoRows()
    {
        // Deterministic "purge wins" ordering: the conversation (and its message) is fully purged before terminalize
        // runs. Terminalize finds no row and throws — it can never resurrect an orphaned envelope for a purged conversation.
        await using var provider = await BuildProviderAsync("purge-then-terminalize.sqlite");
        var persistence = CreateService(provider);
        var conversation = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "PurgeWins",
            UserId = "node",
            CreatedAtUtc = 1
        });
        var correlation = await CreatePlaceholderAsync(persistence, conversation.ConversationId);
        await persistence.MarkAssistantStreamingAsync(correlation, updatedAtUtc: 2);

        await persistence.DeleteConversationAsync(new NodeChatDeleteConversationRequest
        {
            ConversationId = conversation.ConversationId,
            DeletedAtUtc = 3,
            PurgeImmediately = true
        });

        await AssertEx.ThrowsAsync<NodeChatMessageCorrelationNotFoundException>(async () =>
            _ = await persistence.TerminalizeAssistantMessageAsync(new NodeChatTerminalizeMessageRequest
            {
                Correlation = correlation,
                Status = NodeChatMessageStatusValues.Completed,
                UpdatedAtUtc = 4,
                Content = "answer",
                Envelope = new AgentRunEnvelopeMetadata
                {
                    InvocationId = Guid.NewGuid(),
                    DurationMs = 5L
                }
            }));

        AssertEx.Null(await persistence.GetConversationAsync(conversation.ConversationId));
        AssertEx.Equal(expected: 0, await CountMessagesAsync(provider, conversation.ConversationId));
        AssertEx.Equal(expected: 0, await CountEnvelopesAsync(provider));
    }

    [Test]
    public async Task Terminalize_ThenConversationPurged_RemovesTheEnvelope()
    {
        // Deterministic "terminalize wins" ordering: terminalize commits the terminal row AND its envelope, then the
        // purge deletes the conversation footprint — including the envelope — so nothing carrying plaintext ids survives.
        await using var provider = await BuildProviderAsync("terminalize-then-purge.sqlite");
        var persistence = CreateService(provider);
        var conversation = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "TerminalizeWins",
            UserId = "node",
            CreatedAtUtc = 1
        });
        var correlation = await CreatePlaceholderAsync(persistence, conversation.ConversationId);
        await persistence.MarkAssistantStreamingAsync(correlation, updatedAtUtc: 2);

        await persistence.TerminalizeAssistantMessageAsync(new NodeChatTerminalizeMessageRequest
        {
            Correlation = correlation,
            Status = NodeChatMessageStatusValues.Completed,
            UpdatedAtUtc = 3,
            Content = "answer",
            Envelope = new AgentRunEnvelopeMetadata
            {
                InvocationId = Guid.NewGuid(),
                DurationMs = 5L
            }
        });
        AssertEx.Equal(expected: 1, await CountEnvelopesAsync(provider));

        await persistence.DeleteConversationAsync(new NodeChatDeleteConversationRequest
        {
            ConversationId = conversation.ConversationId,
            DeletedAtUtc = 4,
            PurgeImmediately = true
        });

        AssertEx.Null(await persistence.GetConversationAsync(conversation.ConversationId));
        AssertEx.Equal(expected: 0, await CountMessagesAsync(provider, conversation.ConversationId));
        AssertEx.Equal(expected: 0, await CountEnvelopesAsync(provider));
    }

    [Test]
    public async Task PurgeVersusTerminalize_RacingUnderTheRealLock_NeverOrphansAnEnvelope()
    {
        // One invariant, proven two complementary ways: a purge and an enveloped terminalize on the same conversation
        // never leave an orphaned envelope, whichever wins the per-conversation lock (purge exclusive, terminalize shared
        // + per-message).
        //   1. Genuine contention: RaceIterations rounds gate a purge and a terminalize on ONE TaskCompletionSource and
        //      release them together, so they truly contend for the lock with no sleeps deciding the winner; the safety
        //      invariant is asserted every round under real concurrency.
        //   2. Deterministic ordering coverage: a scheduler can, on some machines/loads, arbitrate every gated round the
        //      SAME way, which would flake the "both orderings observed" check. So the two orderings are ALSO forced
        //      explicitly — the intended winner is awaited to completion before the loser starts, so the lock arbitrates
        //      the intended branch instead of the scheduler — proving BOTH terminalize-then-purge and
        //      purge-then-terminalize on every run. There is no production seam to force the interleaving inside a single
        //      gated round, so forcing it across dedicated rounds is the deterministic equivalent.
        await using var provider = await BuildProviderAsync("purge-terminalize-race.sqlite");
        var service = CreateService(provider);

        var terminalizeWon = 0;
        var purgeWon = 0;

        for (var iteration = 0; iteration < RaceIterations; iteration++)
        {
            var correlation = await SeedStreamingConversationAsync(service, iteration);

            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var terminalize = Task.Run(async () =>
            {
                await gate.Task;
                return await TryTerminalizeAsync(service, correlation);
            });

            var purge = Task.Run(async () =>
            {
                await gate.Task;
                await PurgeAsync(service, correlation.ConversationId);
            });

            gate.SetResult();
            await Task.WhenAll(terminalize, purge);

            if (await terminalize)
            {
                terminalizeWon++;
            }
            else
            {
                purgeWon++;
            }

            // Safety invariant, whichever operation won the lock: the conversation footprint is gone and NO envelope row
            // survives to orphan the plaintext conversation/message correlation.
            await AssertNoOrphanedFootprintAsync(service, provider, correlation.ConversationId);
        }

        // Deterministic backstop: force each ordering through the real lock (winner run to completion first) so both
        // lock-arbitration branches are exercised on every run regardless of how the scheduler happened to arbitrate the
        // gated rounds above. The same safety invariant must hold for each forced ordering.
        terminalizeWon += await AssertForcedOrderingAsync(service, provider, terminalizeFirst: true, iteration: RaceIterations);
        purgeWon += await AssertForcedOrderingAsync(service, provider, terminalizeFirst: false, iteration: RaceIterations + 1);

        // Both lock-arbitration orderings were exercised (the forced backstop guarantees this deterministically; the
        // gated rounds typically add more of each), so the invariant above is proven for each.
        AssertEx.True(terminalizeWon > 0, "Neither the gated race nor the forced backstop let terminalize commit before the purge.");
        AssertEx.True(purgeWon > 0, "Neither the gated race nor the forced backstop let the purge win before terminalize.");
    }

    [Test]
    public async Task Terminalize_WritesResolvedProviderOntoEnvelopeRow()
    {
        // Row-level round-trip of the fine-grained provider dimension: a terminalize carrying a resolved provider
        // must persist it onto the run-envelope row via WriteRunEnvelopeRowAsync — not fall back to the 'unknown' column
        // default. The pump resolves this label; here it rides in directly so the write path is proven end to end.
        await using var provider = await BuildProviderAsync("envelope-provider-roundtrip.sqlite");
        var persistence = CreateService(provider);
        var conversation = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Provider",
            UserId = "node",
            CreatedAtUtc = 1
        });
        var correlation = await CreatePlaceholderAsync(persistence, conversation.ConversationId);
        await persistence.MarkAssistantStreamingAsync(correlation, updatedAtUtc: 2);

        await persistence.TerminalizeAssistantMessageAsync(new NodeChatTerminalizeMessageRequest
        {
            Correlation = correlation,
            Status = NodeChatMessageStatusValues.Completed,
            UpdatedAtUtc = 3,
            Content = "answer",
            Envelope = new AgentRunEnvelopeMetadata
            {
                InvocationId = Guid.NewGuid(),
                DurationMs = 5L,
                Provider = AgentUsageProviders.Codex
            }
        });

        AssertEx.Equal(AgentUsageProviders.Codex, await ReadEnvelopeProviderAsync(provider, correlation));
    }

    [Test]
    public async Task Terminalize_WhenNoProviderResolved_EnvelopeRowFallsBackToUnknownDefault()
    {
        // The interrupted/thin path resolves no provider: AgentRunEnvelopeMetadata defaults Provider to 'unknown', which
        // must land on the row (proving the column default + the metadata default agree).
        await using var provider = await BuildProviderAsync("envelope-provider-default.sqlite");
        var persistence = CreateService(provider);
        var conversation = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Default",
            UserId = "node",
            CreatedAtUtc = 1
        });
        var correlation = await CreatePlaceholderAsync(persistence, conversation.ConversationId);
        await persistence.MarkAssistantStreamingAsync(correlation, updatedAtUtc: 2);

        await persistence.TerminalizeAssistantMessageAsync(new NodeChatTerminalizeMessageRequest
        {
            Correlation = correlation,
            Status = NodeChatMessageStatusValues.Interrupted,
            UpdatedAtUtc = 3,
            Content = "partial",
            Envelope = new AgentRunEnvelopeMetadata
            {
                InvocationId = Guid.NewGuid(),
                DurationMs = 0L
            }
        });

        AssertEx.Equal(AgentUsageProviders.Unknown, await ReadEnvelopeProviderAsync(provider, correlation));
    }

    [Test]
    public async Task Cancel_BeforeTheRunStarted_AttributesTheThinEnvelopeFromTheRowsModel()
    {
        // A cancel before the run writes a thin envelope; it is booked under the row model's provider, never "unknown", and its tokens stay NULL (not reported).
        await using var provider = await BuildProviderAsync("envelope-cancel-provider.sqlite");
        var persistence = CreateService(provider, LocalResolver());
        var conversation = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Cancel",
            UserId = "node",
            CreatedAtUtc = 1
        });
        var correlation = await CreatePlaceholderAsync(persistence, conversation.ConversationId, ThinModel);

        await persistence.CancelMessageAsync(new NodeChatCancelRequest
        {
            Correlation = correlation,
            CancelledAtUtc = 2
        });

        AssertEx.Equal(AgentUsageProviders.Local, await ReadEnvelopeProviderAsync(provider, correlation));
        AssertEx.Equal(ThinModel, await ReadEnvelopeModelAsync(provider, correlation));
        var tokens = await ReadEnvelopeTokensAsync(provider, correlation);
        AssertEx.Null(tokens.PromptTokens);
        AssertEx.Null(tokens.TotalTokens);
    }

    [Test]
    public async Task Terminalize_AThinFailureEnvelope_IsAttributedFromTheRowsModel()
    {
        // The pre-run refusal and the pre-ownership teardown send an envelope with no provider; the row's model names it.
        await using var provider = await BuildProviderAsync("envelope-thin-failure-provider.sqlite");
        var persistence = CreateService(provider, LocalResolver());
        var conversation = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Thin",
            UserId = "node",
            CreatedAtUtc = 1
        });
        var correlation = await CreatePlaceholderAsync(persistence, conversation.ConversationId, ThinModel);

        await persistence.TerminalizeAssistantMessageAsync(new NodeChatTerminalizeMessageRequest
        {
            Correlation = correlation,
            Status = NodeChatMessageStatusValues.Failed,
            UpdatedAtUtc = 2,
            Error = "refused",
            Envelope = new AgentRunEnvelopeMetadata
            {
                InvocationId = null,
                DurationMs = 0L
            }
        });

        AssertEx.Equal(AgentUsageProviders.Local, await ReadEnvelopeProviderAsync(provider, correlation));
        AssertEx.Equal(ThinModel, await ReadEnvelopeModelAsync(provider, correlation));
    }

    [Test]
    public async Task Terminalize_AnEnvelopeThatNamesItsProvider_KeepsIt()
    {
        await using var provider = await BuildProviderAsync("envelope-named-provider-kept.sqlite");
        var resolver = LocalResolver();
        var persistence = CreateService(provider, resolver);
        var conversation = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Named",
            UserId = "node",
            CreatedAtUtc = 1
        });
        var correlation = await CreatePlaceholderAsync(persistence, conversation.ConversationId, ThinModel);
        await persistence.MarkAssistantStreamingAsync(correlation, updatedAtUtc: 2);

        await persistence.TerminalizeAssistantMessageAsync(new NodeChatTerminalizeMessageRequest
        {
            Correlation = correlation,
            Status = NodeChatMessageStatusValues.Completed,
            UpdatedAtUtc = 3,
            Content = "answer",
            Envelope = new AgentRunEnvelopeMetadata
            {
                InvocationId = Guid.NewGuid(),
                DurationMs = 5L,
                Provider = AgentUsageProviders.Codex
            }
        });

        AssertEx.Equal(AgentUsageProviders.Codex, await ReadEnvelopeProviderAsync(provider, correlation));
        await resolver.DidNotReceiveWithAnyArgs().ResolveAsync(default, default);
    }

    [Test]
    public async Task TerminalizeAsync_WritesTheEnvelopeAtSchemaVersionFour()
    {
        // A row whose field set changed must never be emitted under the old version, or a reader cannot tell a v3 row
        // that predates the token columns from one that carries them. Asserted against the constant rather than the
        // literal 4, so a later bump does not break this test.
        await using var provider = await BuildProviderAsync("envelope-schema-version.sqlite");
        var persistence = CreateService(provider);
        var conversation = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Version",
            UserId = "node",
            CreatedAtUtc = 1
        });
        var correlation = await CreatePlaceholderAsync(persistence, conversation.ConversationId);
        await persistence.MarkAssistantStreamingAsync(correlation, updatedAtUtc: 2);

        await persistence.TerminalizeAssistantMessageAsync(new NodeChatTerminalizeMessageRequest
        {
            Correlation = correlation,
            Status = NodeChatMessageStatusValues.Completed,
            UpdatedAtUtc = 3,
            Content = "answer",
            Envelope = new AgentRunEnvelopeMetadata
            {
                InvocationId = Guid.NewGuid(),
                DurationMs = 5L
            }
        });

        var telemetry = await ReadEnvelopeTelemetryAsync(provider, correlation);
        AssertEx.Equal(AgentRunEnvelope.CurrentSchemaVersion, telemetry.SchemaVersion);
    }

    [Test]
    public async Task TerminalizeAsync_WithAnExecutionParent_RoundTripsItThroughTheEnvelopeRecord()
    {
        await using var provider = await BuildProviderAsync("envelope-execution-parent.sqlite");
        var persistence = CreateService(provider);
        var conversation = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Parent",
            UserId = "node",
            CreatedAtUtc = 1
        });
        var correlation = await CreatePlaceholderAsync(persistence, conversation.ConversationId);
        await persistence.MarkAssistantStreamingAsync(correlation, updatedAtUtc: 2);
        var parentId = Guid.NewGuid();

        await persistence.TerminalizeAssistantMessageAsync(new NodeChatTerminalizeMessageRequest
        {
            Correlation = correlation,
            Status = NodeChatMessageStatusValues.Completed,
            UpdatedAtUtc = 3,
            Content = "answer",
            Envelope = new AgentRunEnvelopeMetadata
            {
                InvocationId = Guid.NewGuid(),
                DurationMs = 5L,
                Parent = new ExecutionParent
                {
                    Kind = ExecutionParentKinds.WorkSessionStep,
                    Id = parentId
                }
            }
        });

        var envelope = await ReadEnvelopeRecordAsync(provider, conversation.ConversationId);
        AssertEx.Equal(ExecutionParentKinds.WorkSessionStep, envelope.ParentExecutionKind);
        AssertEx.Equal<Guid?>(parentId, envelope.ParentExecutionId);
    }

    [Test]
    public async Task TerminalizeAsync_WithoutAnExecutionParent_LeavesBothParentFieldsNull()
    {
        await using var provider = await BuildProviderAsync("envelope-execution-parent-null.sqlite");
        var persistence = CreateService(provider);
        var conversation = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "No parent",
            UserId = "node",
            CreatedAtUtc = 1
        });
        var correlation = await CreatePlaceholderAsync(persistence, conversation.ConversationId);
        await persistence.MarkAssistantStreamingAsync(correlation, updatedAtUtc: 2);

        await persistence.TerminalizeAssistantMessageAsync(new NodeChatTerminalizeMessageRequest
        {
            Correlation = correlation,
            Status = NodeChatMessageStatusValues.Completed,
            UpdatedAtUtc = 3,
            Content = "answer",
            Envelope = new AgentRunEnvelopeMetadata
            {
                InvocationId = Guid.NewGuid(),
                DurationMs = 5L
            }
        });

        var envelope = await ReadEnvelopeRecordAsync(provider, conversation.ConversationId);
        AssertEx.Null(envelope.ParentExecutionKind);
        AssertEx.Null(envelope.ParentExecutionId);
    }

    [Test]
    public async Task TerminalizeAsync_WritesTheToolSchemaTokenEstimateOntoTheEnvelopeRow()
    {
        // The cumulative estimate is a long end to end — its source counter is one, and a whole session's worth of these
        // is summed downstream — so a value above int.MaxValue must survive the write and read back equal. This is the
        // one test that fails if any link in column -> record -> DTO narrows back to an int.
        await using var provider = await BuildProviderAsync("envelope-tool-schema-tokens.sqlite");
        var persistence = CreateService(provider);
        var conversation = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Tokens",
            UserId = "node",
            CreatedAtUtc = 1
        });
        var correlation = await CreatePlaceholderAsync(persistence, conversation.ConversationId);
        await persistence.MarkAssistantStreamingAsync(correlation, updatedAtUtc: 2);
        const long wideEstimate = (long)int.MaxValue + 1;

        await persistence.TerminalizeAssistantMessageAsync(new NodeChatTerminalizeMessageRequest
        {
            Correlation = correlation,
            Status = NodeChatMessageStatusValues.Completed,
            UpdatedAtUtc = 3,
            Content = "answer",
            Envelope = new AgentRunEnvelopeMetadata
            {
                InvocationId = Guid.NewGuid(),
                DurationMs = 5L,
                ToolSchemaTokens = wideEstimate,
                MaxToolSchemaTokens = 4_096
            }
        });

        var telemetry = await ReadEnvelopeTelemetryAsync(provider, correlation);
        AssertEx.Equal(wideEstimate, telemetry.ToolSchemaTokens);
        AssertEx.Equal(expected: 4_096L, telemetry.MaxToolSchemaTokens);
    }

    [Test]
    public async Task TerminalizeAsync_WhenNoEstimateWasReported_LeavesTheTokenColumnsNull()
    {
        await using var provider = await BuildProviderAsync("envelope-tool-schema-null.sqlite");
        var persistence = CreateService(provider);
        var conversation = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Null",
            UserId = "node",
            CreatedAtUtc = 1
        });
        var correlation = await CreatePlaceholderAsync(persistence, conversation.ConversationId);
        await persistence.MarkAssistantStreamingAsync(correlation, updatedAtUtc: 2);

        await persistence.TerminalizeAssistantMessageAsync(new NodeChatTerminalizeMessageRequest
        {
            Correlation = correlation,
            Status = NodeChatMessageStatusValues.Interrupted,
            UpdatedAtUtc = 3,
            Content = "partial",
            Envelope = new AgentRunEnvelopeMetadata
            {
                InvocationId = Guid.NewGuid(),
                DurationMs = 0L
            }
        });

        var telemetry = await ReadEnvelopeTelemetryAsync(provider, correlation);
        AssertEx.Null(telemetry.ToolSchemaTokens);
        AssertEx.Null(telemetry.MaxToolSchemaTokens);
    }

    [Test]
    public async Task TerminalizeAsync_WritesTheTurnTotalsOntoTheEnvelopeRowInsteadOfTheMessageTokens()
    {
        // The envelope is the COST ledger: a tool-calling turn's rounds add up there, while the message row keeps the
        // last round's counts because that is the context the model actually held. The two numbers are deliberately
        // different, and this is the write that has to prefer the turn totals.
        await using var provider = await BuildProviderAsync("envelope-turn-totals.sqlite");
        var persistence = CreateService(provider);
        var conversation = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Turn",
            UserId = "node",
            CreatedAtUtc = 1
        });
        var correlation = await CreatePlaceholderAsync(persistence, conversation.ConversationId);
        await persistence.MarkAssistantStreamingAsync(correlation, updatedAtUtc: 2);

        await persistence.TerminalizeAssistantMessageAsync(new NodeChatTerminalizeMessageRequest
        {
            Correlation = correlation,
            Status = NodeChatMessageStatusValues.Completed,
            UpdatedAtUtc = 3,
            Content = "answer",
            InputCount = 3_000,
            OutputCount = 30,
            TotalCount = 3_038,
            ReasoningCount = 8,
            Envelope = new AgentRunEnvelopeMetadata
            {
                InvocationId = Guid.NewGuid(),
                DurationMs = 5L,
                TurnInputTokens = 6_000,
                TurnOutputTokens = 60,
                TurnTotalTokens = 6_078,
                TurnReasoningTokens = 18
            }
        });

        var tokens = await ReadEnvelopeTokensAsync(provider, correlation);
        AssertEx.Equal(expected: 6_000L, tokens.PromptTokens);
        AssertEx.Equal(expected: 60L, tokens.CompletionTokens);
        AssertEx.Equal(expected: 18L, tokens.ReasoningTokens);
        AssertEx.Equal(expected: 6_078L, tokens.TotalTokens);
    }

    [Test]
    public async Task TerminalizeAsync_WhenNoTurnTotalsWereSupplied_WritesTheMessageTokensOntoTheEnvelopeRow()
    {
        // The restart-recovery backfill and the platform path report no turn totals, so their envelope rows keep the
        // exact values they have always carried rather than silently becoming null.
        await using var provider = await BuildProviderAsync("envelope-turn-totals-fallback.sqlite");
        var persistence = CreateService(provider);
        var conversation = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Fallback",
            UserId = "node",
            CreatedAtUtc = 1
        });
        var correlation = await CreatePlaceholderAsync(persistence, conversation.ConversationId);
        await persistence.MarkAssistantStreamingAsync(correlation, updatedAtUtc: 2);

        await persistence.TerminalizeAssistantMessageAsync(new NodeChatTerminalizeMessageRequest
        {
            Correlation = correlation,
            Status = NodeChatMessageStatusValues.Completed,
            UpdatedAtUtc = 3,
            Content = "answer",
            InputCount = 3_000,
            OutputCount = 30,
            TotalCount = 3_038,
            ReasoningCount = 8,
            Envelope = new AgentRunEnvelopeMetadata
            {
                InvocationId = Guid.NewGuid(),
                DurationMs = 5L
            }
        });

        var tokens = await ReadEnvelopeTokensAsync(provider, correlation);
        AssertEx.Equal(expected: 3_000L, tokens.PromptTokens);
        AssertEx.Equal(expected: 30L, tokens.CompletionTokens);
        AssertEx.Equal(expected: 8L, tokens.ReasoningTokens);
        AssertEx.Equal(expected: 3_038L, tokens.TotalTokens);
    }

    [Test]
    public async Task TerminalizeAsync_WhenTheReportedTurnReasoningIsUnmeasured_StoresNullOnTheEnvelope_WhileTheMessageKeepsItsCount()
    {
        // A tool round reasoned uncounted and the last round counted 255: the turn's cost is unknown, not 255.
        await using var provider = await BuildProviderAsync("envelope-turn-reasoning-unmeasured.sqlite");
        var persistence = CreateService(provider);
        var conversation = await persistence.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Unmeasured",
            UserId = "node",
            CreatedAtUtc = 1
        });
        var correlation = await CreatePlaceholderAsync(persistence, conversation.ConversationId);
        await persistence.MarkAssistantStreamingAsync(correlation, updatedAtUtc: 2);

        await persistence.TerminalizeAssistantMessageAsync(new NodeChatTerminalizeMessageRequest
        {
            Correlation = correlation,
            Status = NodeChatMessageStatusValues.Completed,
            UpdatedAtUtc = 3,
            Content = "answer",
            InputCount = 3_000,
            OutputCount = 300,
            TotalCount = 3_300,
            ReasoningCount = 255,
            Envelope = new AgentRunEnvelopeMetadata
            {
                InvocationId = Guid.NewGuid(),
                DurationMs = 5L,
                TurnInputTokens = 6_000,
                TurnOutputTokens = 600,
                TurnTotalTokens = 6_600,
                TurnReasoningTokens = null,
                TurnUsageReported = true
            }
        });

        var tokens = await ReadEnvelopeTokensAsync(provider, correlation);
        AssertEx.Null(tokens.ReasoningTokens, "the envelope must not record the last round's 255 as the turn's reasoning");
        AssertEx.Equal(expected: 6_000L, tokens.PromptTokens);
        var stored = AssertEx.NotNull(await persistence.GetConversationAsync(conversation.ConversationId));
        AssertEx.Equal(255, stored.Messages.Single(message => message.MessageId == correlation.MessageId).ReasoningCount);
    }

    // Reads the run-envelope row's four token columns in ONE statement with a literal command text, for the same reason
    // as the helper below: no column name is ever interpolated into SQL.
    private static async Task<EnvelopeTokens> ReadEnvelopeTokensAsync(ServiceProvider provider, NodeChatMessageCorrelation correlation)
    {
        await using var scope = provider.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<NodeChatDbContext>();
        var connection = dbContext.Database.GetDbConnection();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT prompt_tokens, completion_tokens, reasoning_tokens, total_tokens FROM agent_execution_logs WHERE record_kind = $record_kind AND message_id = $message_id;";
        AddParameter(command, "$record_kind", EnvelopeKind);
        AddParameter(command, "$message_id", correlation.MessageId);

        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            throw new InvalidOperationException("The run-envelope row was not found.");
        }

        return new EnvelopeTokens
        {
            PromptTokens = await reader.IsDBNullAsync(0) ? null : reader.GetInt64(0),
            CompletionTokens = await reader.IsDBNullAsync(1) ? null : reader.GetInt64(1),
            ReasoningTokens = await reader.IsDBNullAsync(2) ? null : reader.GetInt64(2),
            TotalTokens = await reader.IsDBNullAsync(3) ? null : reader.GetInt64(3)
        };
    }

    private sealed record EnvelopeTokens
    {
        public required long? PromptTokens { get; init; }

        public required long? CompletionTokens { get; init; }

        public required long? ReasoningTokens { get; init; }

        public required long? TotalTokens { get; init; }
    }

    // Reads the run-envelope row's schema version and both tool-schema token columns in ONE statement with a literal
    // command text, so no column name is ever interpolated into SQL.
    private static async Task<EnvelopeTelemetry> ReadEnvelopeTelemetryAsync(ServiceProvider provider, NodeChatMessageCorrelation correlation)
    {
        await using var scope = provider.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<NodeChatDbContext>();
        var connection = dbContext.Database.GetDbConnection();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT schema_version, tool_schema_tokens, max_tool_schema_tokens FROM agent_execution_logs WHERE record_kind = $record_kind AND message_id = $message_id;";
        AddParameter(command, "$record_kind", EnvelopeKind);
        AddParameter(command, "$message_id", correlation.MessageId);

        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            throw new InvalidOperationException("The run-envelope row was not found.");
        }

        return new EnvelopeTelemetry
        {
            SchemaVersion = reader.GetInt32(0),
            ToolSchemaTokens = await reader.IsDBNullAsync(1) ? null : reader.GetInt64(1),
            MaxToolSchemaTokens = await reader.IsDBNullAsync(2) ? null : reader.GetInt64(2)
        };
    }

    // Reads through the store's own projection, so the test covers the column -> entity -> record mapping as well as the write.
    private static async Task<AgentRunEnvelopeRecord> ReadEnvelopeRecordAsync(ServiceProvider provider, Guid conversationId)
    {
        await using var scope = provider.CreateAsyncScope();
        var store = new AgentExecutionLogStore(scope.ServiceProvider.GetRequiredService<NodeChatDbContext>(), TimeProvider.System);
        var envelopes = await store.ListRunEnvelopesAsync(conversationId, limit: 10);
        AssertEx.Equal(expected: 1, envelopes.Count);
        return envelopes[0];
    }

    private sealed record EnvelopeTelemetry
    {
        public required int SchemaVersion { get; init; }

        public required long? ToolSchemaTokens { get; init; }

        public required long? MaxToolSchemaTokens { get; init; }
    }

    private Task<ServiceProvider> BuildProviderAsync(string fileName) =>
        NodeChatTestProvider.BuildAsync(Path.Combine(_rootPath, fileName), pooled: false);

    private static NodeChatPersistenceService CreateService(ServiceProvider provider, IUsageProviderResolver? usageProviderResolver = null)
    {
        return new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(),
            usageProviderResolver is null ? UnknownUsageProviderResolver.Instance : new Lazy<IUsageProviderResolver>(usageProviderResolver));
    }

    private static IUsageProviderResolver LocalResolver()
    {
        var resolver = Substitute.For<IUsageProviderResolver>();
        resolver.ResolveAsync(ThinModel, Arg.Any<CancellationToken>()).Returns(AgentUsageProviders.Local);
        return resolver;
    }

    private static async Task<string> ReadEnvelopeModelAsync(ServiceProvider provider, NodeChatMessageCorrelation correlation)
    {
        await using var scope = provider.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<NodeChatDbContext>();
        var connection = dbContext.Database.GetDbConnection();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT model_name FROM agent_execution_logs WHERE record_kind = $record_kind AND message_id = $message_id;";
        AddParameter(command, "$record_kind", EnvelopeKind);
        AddParameter(command, "$message_id", correlation.MessageId);
        return await command.ExecuteScalarAsync() as string ?? throw new InvalidOperationException("The run-envelope row was not found.");
    }

    private static async Task<NodeChatMessageCorrelation> CreatePlaceholderAsync(NodeChatPersistenceService persistence, Guid conversationId, string? model = null, Guid? agentId = null)
    {
        var correlation = new NodeChatMessageCorrelation
        {
            ConversationId = conversationId,
            MessageId = Guid.NewGuid(),
            RequestId = Guid.NewGuid()
        };
        await persistence.CreateAssistantPlaceholderAsync(new NodeChatCreateAssistantPlaceholderRequest
        {
            ConversationId = conversationId,
            MessageId = correlation.MessageId,
            RequestId = correlation.RequestId,
            CreatedAtUtc = 1,
            AgentDefinitionId = agentId,
            Model = model
        });
        return correlation;
    }

    // Seeds a fresh conversation with a streaming (non-terminal) assistant placeholder — the state both the purge and the
    // enveloped terminalize race from.
    private static async Task<NodeChatMessageCorrelation> SeedStreamingConversationAsync(NodeChatPersistenceService service, int iteration)
    {
        var conversation = await service.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Race",
            UserId = "node",
            CreatedAtUtc = iteration
        });
        var correlation = await CreatePlaceholderAsync(service, conversation.ConversationId);
        await service.MarkAssistantStreamingAsync(correlation, updatedAtUtc: 2);
        return correlation;
    }

    // Runs the enveloped terminalize; returns true when it committed, false when the purge already removed the row so
    // terminalize found nothing (the documented InvalidOperationException).
    private static async Task<bool> TryTerminalizeAsync(NodeChatPersistenceService service, NodeChatMessageCorrelation correlation)
    {
        try
        {
            await service.TerminalizeAssistantMessageAsync(new NodeChatTerminalizeMessageRequest
            {
                Correlation = correlation,
                Status = NodeChatMessageStatusValues.Completed,
                UpdatedAtUtc = 10,
                Content = "answer",
                Envelope = new AgentRunEnvelopeMetadata
                {
                    InvocationId = Guid.NewGuid(),
                    DurationMs = 5L
                }
            });
            return true;
        }
        catch (NodeChatMessageCorrelationNotFoundException)
        {
            // The purge deleted the message row before terminalize acquired its locks and read it.
            return false;
        }
    }

    private static Task PurgeAsync(NodeChatPersistenceService service, Guid conversationId)
    {
        return service.DeleteConversationAsync(new NodeChatDeleteConversationRequest
        {
            ConversationId = conversationId,
            DeletedAtUtc = 20,
            PurgeImmediately = true
        });
    }

    // Forces one lock-arbitration ordering deterministically: the intended winner is awaited to completion before the
    // loser starts, so the per-conversation lock arbitrates the intended branch without depending on the scheduler.
    // Asserts the winner's expected outcome plus the shared safety invariant, and returns 1 for the branch that won so
    // the caller can prove both branches ran.
    private static async Task<int> AssertForcedOrderingAsync(NodeChatPersistenceService service, ServiceProvider provider, bool terminalizeFirst, int iteration)
    {
        var correlation = await SeedStreamingConversationAsync(service, iteration);

        if (terminalizeFirst)
        {
            var committed = await TryTerminalizeAsync(service, correlation);
            AssertEx.True(committed, "Terminalize must commit when it runs to completion before the purge.");
            await PurgeAsync(service, correlation.ConversationId);
        }
        else
        {
            await PurgeAsync(service, correlation.ConversationId);
            var committed = await TryTerminalizeAsync(service, correlation);
            AssertEx.False(committed, "Terminalize must find no row and throw when the purge runs to completion first.");
        }

        await AssertNoOrphanedFootprintAsync(service, provider, correlation.ConversationId);
        return 1;
    }

    // The shared safety invariant: the conversation footprint is gone and NO envelope row survives to orphan the
    // plaintext conversation/message correlation.
    private static async Task AssertNoOrphanedFootprintAsync(NodeChatPersistenceService service, ServiceProvider provider, Guid conversationId)
    {
        AssertEx.Null(await service.GetConversationAsync(conversationId));
        AssertEx.Equal(expected: 0, await CountMessagesAsync(provider, conversationId));
        AssertEx.Equal(expected: 0, await CountEnvelopesAsync(provider));
    }

    // Installs a BEFORE INSERT trigger that aborts any run-envelope row. Schema-level, so it applies to the envelope
    // INSERT regardless of which connection/transaction the writer runs it on.
    private static async Task InstallEnvelopeSabotageTriggerAsync(ServiceProvider provider)
    {
        await using var scope = provider.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<NodeChatDbContext>();
        // EnvelopeKind is a trusted compile-time constant (not user input); build the DDL as a plain string so the
        // trigger's WHEN clause carries the literal record-kind value a run envelope uses.
        var triggerSql = "CREATE TRIGGER sabotage_envelope_insert BEFORE INSERT ON agent_execution_logs WHEN NEW.record_kind = "
                         + EnvelopeKind.ToString(CultureInfo.InvariantCulture)
                         + " BEGIN SELECT RAISE(ABORT, 'sabotaged envelope insert'); END;";
        await dbContext.Database.ExecuteSqlRawAsync(triggerSql);
    }

    private static async Task<string> ReadStatusAsync(ServiceProvider provider, NodeChatMessageCorrelation correlation)
    {
        await using var scope = provider.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<NodeChatDbContext>();
        var connection = dbContext.Database.GetDbConnection();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT status FROM messages WHERE conversation_id = $conversation_id AND message_id = $message_id;";
        AddParameter(command, "$conversation_id", correlation.ConversationId);
        AddParameter(command, "$message_id", correlation.MessageId);
        var status = await command.ExecuteScalarAsync();
        return status as string ?? throw new InvalidOperationException("The message row was not found.");
    }

    private static async Task<long> CountMessagesAsync(ServiceProvider provider, Guid conversationId)
    {
        await using var scope = provider.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<NodeChatDbContext>();
        var connection = dbContext.Database.GetDbConnection();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM messages WHERE conversation_id = $conversation_id;";
        AddParameter(command, "$conversation_id", conversationId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private static async Task<long> CountEnvelopesAsync(ServiceProvider provider)
    {
        await using var scope = provider.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<NodeChatDbContext>();
        var connection = dbContext.Database.GetDbConnection();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM agent_execution_logs WHERE record_kind = $record_kind;";
        AddParameter(command, "$record_kind", EnvelopeKind);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private static async Task<string> ReadEnvelopeProviderAsync(ServiceProvider provider, NodeChatMessageCorrelation correlation)
    {
        await using var scope = provider.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<NodeChatDbContext>();
        var connection = dbContext.Database.GetDbConnection();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT provider FROM agent_execution_logs WHERE record_kind = $record_kind AND message_id = $message_id;";
        AddParameter(command, "$record_kind", EnvelopeKind);
        AddParameter(command, "$message_id", correlation.MessageId);
        var value = await command.ExecuteScalarAsync();
        return value as string ?? throw new InvalidOperationException("The run-envelope row was not found.");
    }

    private static void AddParameter(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }
}
