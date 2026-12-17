namespace XE_Local_AI_Engine.Tests.Integration;

using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using XE_Local_AI_Engine.Client.Endpoints.Swarms.V1;
using XE_Local_AI_Engine.Client.Persistence.Implementation;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Swarms;
using XE_Local_AI_Engine.Tests.Testing;
using static SwarmTestSupport;

[Category(TestCategories.Integration)]
public sealed class SwarmRoundTests
{
    [Test]
    public async Task ActiveRound_RejectsValidPlanCommandsAsConflictsAndUnknownActionsAsBadRequests()
    {
        await using var host = await StartAsync(manual: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var definition = await AddAgentAsync(scope.ServiceProvider);
        using var client = host.Factory.CreateClient();
        using var create = await host.SendAsync(client, HttpMethod.Post, Root, JsonContent.Create(Setup(definition.Id)));
        var receipt = AssertEx.NotNull(await create.Content.ReadFromJsonAsync<SwarmEventResponse>(Token));
        var url = $"{Root}/{receipt.WorkspaceId}";
        await CheckAsync(Command("EnableRounds", 1), HttpStatusCode.OK);
        await CheckAsync(Command("Resume", 2), HttpStatusCode.OK);
        using var response = await host.SendAsync(client, HttpMethod.Get, url);
        var detail = AssertEx.NotNull(await response.Content.ReadFromJsonAsync<SwarmDetail>(Token));
        AssertEx.Equal("Running", detail.State.Status);
        var plan = AssertEx.NotNull(detail.State.Session).Plan;
        await CheckAsync(Plan("PlanRound", detail.Version, plan), HttpStatusCode.Conflict);
        await CheckAsync(Plan("NextRound", detail.Version, plan), HttpStatusCode.Conflict);
        await CheckAsync(Command("Unknown", detail.Version), HttpStatusCode.BadRequest);

        async Task CheckAsync(SwarmCommand command, HttpStatusCode expected)
        {
            using var result = await host.SendAsync(client, HttpMethod.Post, $"{url}/commands", JsonContent.Create(new SwarmCommandRequest
            {
                Command = command
            }));
            AssertEx.Equal(expected, result.StatusCode, await result.Content.ReadAsStringAsync(Token));
        }
    }

    [Test]
    public async Task OpenRounds_ArchiveWithoutGrowingTheActiveBoard_AndRecoverPaused()
    {
        var clock = new ManualTimeProvider(TimeProvider.System.GetUtcNow());
        await using var host = await StartAsync(manual: true, clock: clock);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var owner = Guid.NewGuid();
        var store = scope.ServiceProvider.GetRequiredService<SwarmStore>();
        var (service, turns, detail) = await SingleAsync(scope.ServiceProvider, owner);
        var id = detail.WorkspaceId;
        var role = detail.State.Participants.Single();
        var plan = new SwarmRoundPlan
        {
            Roles =
            [
                new SwarmRole
                {
                    ParticipantId = role.Id,
                    Instruction = role.Objective,
                    Compaction = "Off"
                }
            ]
        };
        var planned = await service.CommandAsync(owner, id, Plan("PlanRound", detail.Version, plan), Token);
        var start = Run(planned.Sequence, new SwarmRunLimits
        {
            Mode = "Open"
        });
        _ = await service.CommandAsync(owner, id, start, Token);
        var early = 0;
        Guid? head = null;
        for (var round = 1; round <= 1000; round++)
        {
            if (round > 1)
            {
                AssertEx.Null(await turns.ClaimAsync(Token));
            }

            var attempt = AssertEx.NotNull(await turns.ClaimAsync(Token));
            _ = await turns.StartAsync(attempt, Token);
            var answer = Answer(round.ToString(CultureInfo.InvariantCulture));
            await turns.PublishAsync(attempt, answer, Token);
            if (round is 1 or 500 or 1000)
            {
                await turns.PublishAsync(attempt, answer, Token);
                var state = (await service.GetAsync(owner, id, Token)).State;
                var session = AssertEx.NotNull(state.Session);
                AssertEx.Equal((long)round, session.Round);
                AssertEx.Equal((long)round, session.Tasks);
                AssertEx.Equal((long)round, session.Attempts);
                AssertEx.True(session.Recent.Count <= 3);
                AssertEx.Equal((long)round, AssertEx.NotNull(state.Tasks.Single().Result).Number);
                head = state.Tasks.Single().Result!.Id;
            }

            if (round is 10 or 500 or 1000)
            {
                var size = AssertEx.NotNull(await store.ReadAsync(id, owner, Token)).StateJson.Length;
                if (round == 10)
                {
                    early = size;
                }

                AssertEx.True(size < early + 4096);
            }

            clock.Advance(TimeSpan.FromMinutes(1));
        }

        AssertEx.True((await service.CommandAsync(owner, id, start, Token)).Replayed);
        var archived = await service.RoundAsync(owner, id, 1, Token);
        var first = AssertEx.NotNull(archived.Tasks.Single().Result);
        AssertEx.Equal("1", (await service.ReadArtifactAsync(owner, id, first.Id, Token)).Content);
        _ = await AssertEx.ThrowsAsync<SwarmNotFoundException>(() => service.RoundAsync(Guid.NewGuid(), id, 1, Token));
        await turns.RecoverAsync(Token);
        var recovered = await service.GetAsync(owner, id, Token);
        AssertEx.Null(recovered.State.Session?.Consent);
        AssertEx.Null(await turns.ClaimAsync(Token));
        var next = Run(recovered.Version, new SwarmRunLimits
        {
            Mode = "Limited",
            Rounds = "1001"
        });
        _ = await service.CommandAsync(owner, id, next, Token);
        var last = AssertEx.NotNull(await turns.ClaimAsync(Token));
        _ = await turns.StartAsync(last, Token);
        await turns.PublishAsync(last, Answer("end"), Token);
        var final = await service.GetAsync(owner, id, Token);
        AssertEx.Equal("RoundLimit", final.State.Reason);
        AssertEx.Equal(head, final.State.Tasks.Single().Result?.ParentId);
        AssertEx.Null(await turns.ClaimAsync(Token));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PauseAndLastAnswer_BothOrdersDisarmContinuation(bool pauseFirst)
    {
        await using var host = await StartAsync(manual: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var owner = Guid.NewGuid();
        var (service, turns, detail) = await SingleAsync(scope.ServiceProvider, owner);
        var id = detail.WorkspaceId;
        _ = await service.CommandAsync(owner, id, Run(detail.Version, new SwarmRunLimits
        {
            Mode = "Open"
        }), Token);
        var attempt = AssertEx.NotNull(await turns.ClaimAsync(Token));
        var running = await turns.StartAsync(attempt, Token);
        if (!pauseFirst)
        {
            await turns.PublishAsync(attempt, Answer("first"), Token);
            running = (await service.GetAsync(owner, id, Token)).Version;
        }

        var pause = Command("Pause", running);
        _ = await service.CommandAsync(owner, id, pause, Token);
        if (pauseFirst)
        {
            await turns.PublishAsync(attempt, Answer("first"), Token);
        }

        AssertEx.True((await service.CommandAsync(owner, id, pause, Token)).Replayed);
        var final = await service.GetAsync(owner, id, Token);
        AssertEx.Equal("Paused", final.State.Status);
        AssertEx.Null(final.State.Session?.Consent);
        AssertEx.Equal(1L, final.State.Session?.Round);
        AssertEx.Null(await turns.ClaimAsync(Token));
    }

    [Test]
    public async Task ManualAndLimitedRounds_NeverSpendAnUnconfirmedAttempt()
    {
        await using var host = await StartAsync(manual: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var owner = Guid.NewGuid();
        var (service, turns, detail) = await SingleAsync(scope.ServiceProvider, owner);
        var id = detail.WorkspaceId;
        foreach (var limits in new[]
                 {
                     new SwarmRunLimits
                     {
                         Mode = "Limited"
                     },
                     new SwarmRunLimits
                     {
                         Mode = "Limited",
                         Rounds = "0"
                     },
                     new SwarmRunLimits
                     {
                         Mode = "Open",
                         Tasks = "3"
                     },
                     new SwarmRunLimits
                     {
                         Mode = "Limited",
                         Seconds = "-1"
                     },
                     new SwarmRunLimits
                     {
                         Mode = "Limited",
                         Attempts = "9223372036854775808"
                     }
                 })
        {
            _ = await AssertEx.ThrowsAsync<SwarmValidationException>(() => service.CommandAsync(owner, id, Run(1, limits), Token));
        }

        _ = await service.CommandAsync(owner, id, Command("Resume", detail.Version), Token);
        var attempt = AssertEx.NotNull(await turns.ClaimAsync(Token));
        _ = await turns.StartAsync(attempt, Token);
        await turns.PublishAsync(attempt, Answer("manual"), Token);
        AssertEx.Null(await turns.ClaimAsync(Token));
        var finished = await service.GetAsync(owner, id, Token);
        AssertEx.Equal("Completed", finished.State.Status);
        var run = Run(finished.Version, new SwarmRunLimits
        {
            Mode = "Limited",
            Attempts = "2",
            Rounds = "9007199254740993"
        });
        _ = await service.CommandAsync(owner, id, run, Token);
        var last = AssertEx.NotNull(await turns.ClaimAsync(Token));
        _ = await turns.StartAsync(last, Token);
        await turns.PublishAsync(last, Answer("  MANUAL  "), Token);
        var ended = await service.GetAsync(owner, id, Token);
        AssertEx.Equal("AttemptLimit", ended.State.Reason);
        AssertEx.Equal("RepeatedAnswer", ended.State.Session?.Warnings.Single().Reason);
        AssertEx.Null(await turns.ClaimAsync(Token));
    }

    [Test]
    public async Task FeedbackIsExact_AndDeletionInvalidatesDerivedHistory()
    {
        await using var host = await StartAsync(manual: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var owner = Guid.NewGuid();
        var (service, turns, detail) = await CompletedAsync(scope.ServiceProvider, owner);
        var id = detail.WorkspaceId;
        var writer = detail.State.Participants[0].Id;
        var reader = detail.State.Participants[1].Id;
        var first = AssertEx.NotNull(detail.State.Tasks[0].Result);
        var adopted = await service.CommandAsync(owner, id, Command("EnableRounds", detail.Version), Token);
        var plan = new SwarmRoundPlan
        {
            Roles =
            [
                new SwarmRole
                {
                    ParticipantId = writer,
                    Instruction = "Revise",
                    Independent = true
                },
                new SwarmRole
                {
                    ParticipantId = reader,
                    Instruction = "Read the previous draft",
                    Previous = [writer],
                    Independent = true
                }
            ]
        };
        var next = await service.CommandAsync(owner, id, Plan("NextRound", adopted.Sequence, plan), Token);
        var second = await service.GetAsync(owner, id, Token);
        AssertEx.Equal(detail.State.Tasks[0].Id, second.State.Tasks[1].InputTaskIds.Single());
        _ = await service.CommandAsync(owner, id, Command("Resume", next.Sequence), Token);
        for (var index = 0; index < 2; index++)
        {
            var attempt = AssertEx.NotNull(await turns.ClaimAsync(Token));
            _ = await turns.StartAsync(attempt, Token);
            await turns.PublishAsync(attempt, Answer("Second"), Token);
        }

        var done = await service.GetAsync(owner, id, Token);
        var independent = AssertEx.NotNull(done.State.Tasks[0].Result);
        var derived = AssertEx.NotNull(done.State.Tasks[1].Result);
        var archive = await service.CommandAsync(owner, id, Plan("NextRound", done.Version, plan), Token);
        AssertEx.Equal("Second", (await service.ReadArtifactAsync(owner, id, derived.Id, Token)).Content);
        var removal = new SwarmCommand
        {
            Action = "DeleteRevision",
            OperationId = Guid.NewGuid(),
            ExpectedVersion = archive.Sequence,
            RevisionId = first.Id
        };
        _ = await service.CommandAsync(owner, id, removal, Token);
        _ = await AssertEx.ThrowsAsync<SwarmNotFoundException>(() => service.ReadArtifactAsync(owner, id, first.Id, Token));
        _ = await AssertEx.ThrowsAsync<SwarmNotFoundException>(() => service.ReadArtifactAsync(owner, id, derived.Id, Token));
        AssertEx.Equal("Second", (await service.ReadArtifactAsync(owner, id, independent.Id, Token)).Content);
        AssertEx.True((await service.RoundAsync(owner, id, 2, Token)).RestrictedRevisions.Contains(derived.Id));
    }

    [Test]
    public async Task DisabledAutomaticPrivilege_AllowsOnlyManualWork()
    {
        await using var host = await StartAsync(manual: true, enableReleases: false);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var owner = Guid.NewGuid();
        var (service, turns, detail) = await SingleAsync(scope.ServiceProvider, owner);
        var id = detail.WorkspaceId;
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => service.CommandAsync(owner, id,
            Run(detail.Version, new SwarmRunLimits
            {
                Mode = "Open"
            }), Token));
        _ = await service.CommandAsync(owner, id, Run(detail.Version, new SwarmRunLimits
        {
            Mode = "Manual"
        }), Token);
        var attempt = AssertEx.NotNull(await turns.ClaimAsync(Token));
        _ = await turns.StartAsync(attempt, Token);
        await turns.PublishAsync(attempt, Answer("Single turn"), Token);
        AssertEx.Null(await turns.ClaimAsync(Token));
        AssertEx.Equal("Completed", (await service.GetAsync(owner, id, Token)).State.Status);
    }

    [Test]
    public async Task OversizedAdmission_PausesTheOriginalRoundWithoutAChargeAndAllowsCancellation()
    {
        await using var host = await StartAsync(manual: true, configure: TwoSwarmSlots);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var owner = Guid.NewGuid();
        _ = await OccupySlotAsync(scope.ServiceProvider, owner);
        var (service, turns, detail) = await SingleAsync(scope.ServiceProvider, owner);
        var id = detail.WorkspaceId;
        _ = await service.CommandAsync(owner, id, Invite(detail.State.Participants.Single(), detail.Version, "Peer"), Token);
        var document = await service.LoadAsync(id, owner, Token);
        AssertEx.Equal(2, document.State.Tasks.Count(task => task.Status == "Ready"));
        // Seed an existing large snapshot within the hard limit, beyond the reserve for terminal commands.
        var session = AssertEx.NotNull(document.State.Session);
        session.Warnings =
        [
            new SwarmRunWarning
            {
                ParticipantId = document.State.Participants[0].Id,
                RevisionId = Guid.NewGuid(),
                Reason = "RepeatedAnswer",
                Evidence = new string('a', 898 * 1024)
            }
        ];
        document.State.Status = "Running";
        _ = await service.CommitAsync(document, "Resume", Token);
        var peer = (await SingleAsync(scope.ServiceProvider, owner)).Detail;
        _ = await service.CommandAsync(owner, peer.WorkspaceId, Command("Resume", peer.Version), Token);
        _ = scope.ServiceProvider.GetRequiredService<SwarmSignals>().Order([id, peer.WorkspaceId]);
        AssertEx.Equal(peer.WorkspaceId, AssertEx.NotNull(await turns.ClaimAsync(Token)).WorkspaceId);
        var held = await service.GetAsync(owner, id, Token);
        AssertEx.Equal("Paused", held.State.Status);
        AssertEx.Equal("WorkspaceFull", held.State.Reason);
        AssertEx.Equal(0L, AssertEx.NotNull(held.State.Session).Attempts);
        AssertEx.Null(await turns.ClaimAsync(Token));
        _ = await service.CommandAsync(owner, id, Command("Cancel", held.Version), Token);
        AssertEx.Equal("Cancelled", (await service.GetAsync(owner, id, Token)).State.Status);
    }

    [Test]
    public async Task FullInbox_HoldsTheNextPublisherWithoutDroppingUnreadResults()
    {
        await using var host = await StartAsync(manual: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var owner = Guid.NewGuid();
        var (service, turns, detail) = await CompletedAsync(scope.ServiceProvider, owner);
        var id = detail.WorkspaceId;
        var author = detail.State.Participants[0].Id;
        var reader = detail.State.Participants[2].Id;
        var enabled = await service.CommandAsync(owner, id, Command("EnableRounds", detail.Version), Token);
        var sub = await service.CommandAsync(owner, id, Command("Subscribe", enabled.Sequence, reader, sender: author), Token);
        var plan = new SwarmRoundPlan
        {
            Roles =
            [
                new SwarmRole
                {
                    ParticipantId = author,
                    Instruction = "Write",
                    Independent = true
                }
            ]
        };
        var next = await service.CommandAsync(owner, id, Plan("NextRound", sub.Sequence, plan), Token);
        _ = await service.CommandAsync(owner, id, Run(next.Sequence, new SwarmRunLimits
        {
            Mode = "Open"
        }), Token);
        for (var index = 0; index < SwarmAssignments.MaxMessages; index++)
        {
            var attempt = AssertEx.NotNull(await turns.ClaimAsync(Token));
            _ = await turns.StartAsync(attempt, Token);
            await turns.PublishAsync(attempt, Answer(index.ToString(CultureInfo.InvariantCulture)), Token);
            AssertEx.Null(await turns.ClaimAsync(Token));
        }

        AssertEx.Null(await turns.ClaimAsync(Token));
        var held = await service.GetAsync(owner, id, Token);
        AssertEx.Equal("MailboxFull", held.State.Reason);
        AssertEx.Equal(SwarmAssignments.MaxMessages, held.State.Deliveries.Count);
        AssertEx.Null(AssertEx.NotNull(held.State.Session).Consent);
        var removed = await service.CommandAsync(owner, id, Command("Unsubscribe", held.Version, reader, sender: author), Token);
        _ = await service.CommandAsync(owner, id, Command("Resume", removed.Sequence), Token);
        var resumed = AssertEx.NotNull(await turns.ClaimAsync(Token));
        _ = await turns.StartAsync(resumed, Token);
        await turns.PublishAsync(resumed, Answer("Unblocked"), Token);
        AssertEx.Equal("Completed", (await service.GetAsync(owner, id, Token)).State.Status);
    }

    [Test]
    public async Task ContinuingPreview_SendsNoTextAndRechecksAccessAfterWithdrawal()
    {
        await using var host = await StartAsync(manual: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var owner = Guid.NewGuid();
        var (service, turns, detail) = await CompletedAsync(scope.ServiceProvider, owner);
        var id = detail.WorkspaceId;
        var writer = detail.State.Participants[0].Id;
        var editor = detail.State.Participants[2].Id;
        var adopted = await service.CommandAsync(owner, id, Command("EnableRounds", detail.Version), Token);
        var plan = new SwarmRoundPlan
        {
            Roles =
            [
                new SwarmRole
                {
                    ParticipantId = editor,
                    Instruction = "Read",
                    Previous = [writer],
                    Independent = true
                }
            ]
        };
        var next = await service.CommandAsync(owner, id, Plan("NextRound", adopted.Sequence, plan), Token);
        _ = await service.CommandAsync(owner, id, Command("Resume", next.Sequence), Token);
        var attempt = AssertEx.NotNull(await turns.ClaimAsync(Token));
        var version = await turns.StartAsync(attempt, Token);
        var signals = scope.ServiceProvider.GetRequiredService<SwarmSignals>();
        var frames = new List<SwarmUpdateEventArgs>();

        void Record(object? sender, SwarmUpdateEventArgs frame) =>
            frames.Add(frame);

        signals.Register(attempt.AttemptId, () => Task.CompletedTask);
        signals.Updated += Record;
        try
        {
            var preview = new SwarmUpdateEventArgs
            {
                WorkspaceId = id,
                TaskId = attempt.TaskId,
                Version = version,
                AttemptId = attempt.AttemptId,
                Fragment = 1,
                Text = "Private answer"
            };
            signals.Stream(preview, attempt.PrivatePreview);
            AssertEx.Null(frames.Single().Text);
            AssertEx.Equal(preview.Text, (await service.LiveAttemptsAsync(owner, id, Token)).Single().Text);
            _ = await AssertEx.ThrowsAsync<SwarmNotFoundException>(() => service.LiveAttemptsAsync(Guid.NewGuid(), id, Token));
            _ = await service.CommandAsync(owner, id, Command("Revoke", version, editor, sender: writer), Token);
            AssertEx.Empty(await service.LiveAttemptsAsync(owner, id, Token));
            AssertEx.True(frames.All(frame => frame.Text is null));
        }
        finally
        {
            signals.Updated -= Record;
            signals.Release(attempt.AttemptId);
        }
    }

    [Test]
    public async Task Adoption_CannotReviveAResultRestrictedBeforeAdoption()
    {
        await using var host = await StartAsync(manual: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var owner = Guid.NewGuid();
        var (service, _, detail) = await CompletedAsync(scope.ServiceProvider, owner);
        var id = detail.WorkspaceId;
        var writer = detail.State.Participants[0].Id;
        var editor = detail.State.Participants[2].Id;
        var restricted = AssertEx.NotNull(detail.State.Tasks[2].Result);
        var revoke = await service.CommandAsync(owner, id, Command("Revoke", detail.Version, editor, sender: writer), Token);
        _ = await AssertEx.ThrowsAsync<SwarmNotFoundException>(() => service.ReadArtifactAsync(owner, id, restricted.Id, Token));
        var adopt = await service.CommandAsync(owner, id, Command("EnableRounds", revoke.Sequence), Token);
        var grant = await service.CommandAsync(owner, id, Command("Grant", adopt.Sequence, editor, sender: writer), Token);
        var current = await service.GetAsync(owner, id, Token);
        AssertEx.Equal("Withdrawn", current.State.Tasks[2].Status);
        _ = await AssertEx.ThrowsAsync<SwarmNotFoundException>(() => service.ReadArtifactAsync(owner, id, restricted.Id, Token));
        _ = await service.CommandAsync(owner, id, Plan("NextRound", grant.Sequence, AssertEx.NotNull(current.State.Session).Plan), Token);
        AssertEx.True((await service.RoundAsync(owner, id, 1, Token)).RestrictedRevisions.Contains(restricted.Id));
    }

    [Test]
    public async Task RevokedGrant_RegrantDoesNotRestoreDownstreamAccess()
    {
        await using var host = await StartAsync(manual: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var owner = Guid.NewGuid();
        var (service, _, detail) = await CompletedAsync(scope.ServiceProvider, owner);
        var id = detail.WorkspaceId;
        var writer = detail.State.Participants[0].Id;
        var editor = detail.State.Participants[2].Id;
        var adopted = await service.CommandAsync(owner, id, Command("EnableRounds", detail.Version), Token);
        var session = AssertEx.NotNull((await service.GetAsync(owner, id, Token)).State.Session);
        var next = await service.CommandAsync(owner, id, Plan("NextRound", adopted.Sequence, session.Plan), Token);
        var restricted = AssertEx.NotNull(detail.State.Tasks[2].Result);
        var revoke = await service.CommandAsync(owner, id, Command("Revoke", next.Sequence, editor, sender: writer), Token);
        _ = await AssertEx.ThrowsAsync<SwarmNotFoundException>(() => service.ReadArtifactAsync(owner, id, restricted.Id, Token));
        _ = await service.CommandAsync(owner, id, Command("Grant", revoke.Sequence, editor, sender: writer), Token);
        _ = await AssertEx.ThrowsAsync<SwarmNotFoundException>(() => service.ReadArtifactAsync(owner, id, restricted.Id, Token));
        AssertEx.True((await service.RoundAsync(owner, id, 1, Token)).RestrictedRevisions.Contains(restricted.Id));
    }

    [Test]
    public async Task ASecondHop_RequiresTheOriginalAuthorAndRechecksAllGrantGenerations()
    {
        await using var host = await StartAsync(manual: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var owner = Guid.NewGuid();
        var (service, turns, detail) = await CompletedAsync(scope.ServiceProvider, owner);
        var id = detail.WorkspaceId;
        var author = detail.State.Participants[0].Id;
        var reviewer = detail.State.Participants[1].Id;
        var editor = detail.State.Participants[2].Id;
        var enabled = await service.CommandAsync(owner, id, Command("EnableRounds", detail.Version), Token);
        var revoked = await service.CommandAsync(owner, id, Command("Revoke", enabled.Sequence, editor, sender: author), Token);
        var plan = new SwarmRoundPlan
        {
            Roles =
            [
                new SwarmRole
                {
                    ParticipantId = reviewer,
                    Instruction = "Review",
                    Independent = true,
                    Previous = [author]
                },
                new SwarmRole
                {
                    ParticipantId = editor,
                    Instruction = "Summarize",
                    Independent = true,
                    From = [reviewer]
                }
            ]
        };
        var next = await service.CommandAsync(owner, id, Plan("NextRound", revoked.Sequence, plan), Token);
        _ = await service.CommandAsync(owner, id, Command("Resume", next.Sequence), Token);
        var review = AssertEx.NotNull(await turns.ClaimAsync(Token));
        _ = await turns.StartAsync(review, Token);
        await turns.PublishAsync(review, Answer("Derived from original"), Token);
        AssertEx.Null(await turns.ClaimAsync(Token));
        var blocked = await service.GetAsync(owner, id, Token);
        AssertEx.Equal("Blocked", blocked.State.Tasks[1].Status);
        AssertEx.Empty(blocked.State.Deliveries.Where(item => item.RecipientId == editor));
        var granted = await service.CommandAsync(owner, id, Command("Grant", blocked.Version, editor, sender: author), Token);
        _ = await service.CommandAsync(owner, id, Command("Resume", granted.Sequence), Token);
        var synthesis = AssertEx.NotNull(await turns.ClaimAsync(Token));
        _ = await turns.StartAsync(synthesis, Token);
        await turns.PublishAsync(synthesis, Answer("Synthesis"), Token);
        var completed = await service.GetAsync(owner, id, Token);
        var result = AssertEx.NotNull(completed.State.Tasks[1].Result);
        AssertEx.Equal(3, AssertEx.NotNull(completed.State.Tasks[1].Access).Authors.Count);
        var firstGrant = await service.CommandAsync(owner, id, Command("Revoke", completed.Version, reviewer, sender: author), Token);
        _ = await service.CommandAsync(owner, id, Command("Grant", firstGrant.Sequence, reviewer, sender: author), Token);
        _ = await AssertEx.ThrowsAsync<SwarmNotFoundException>(() => service.ReadArtifactAsync(owner, id, result.Id, Token));
    }
}
