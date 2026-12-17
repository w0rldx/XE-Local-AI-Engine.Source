namespace XE_Local_AI_Engine.Tests.Integration;

using Microsoft.Extensions.DependencyInjection;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Swarms;
using XE_Local_AI_Engine.Tests.Testing;
using static SwarmTestSupport;

[Category(TestCategories.Integration)]
public sealed class SwarmMemoryTests
{
    [Test]
    public async Task Compaction_RechecksTheOriginalAuthorAtAdmissionAndAfterYield()
    {
        await using var host = await StartAsync(manual: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var service = services.GetRequiredService<SwarmService>();
        var turns = services.GetRequiredService<SwarmTurns>();
        var agents = services.GetRequiredService<IAgentDefinitionStore>();
        var author = await AddAgentAsync(services);
        var reviewer = await agents.AddAsync(Agent() with
        {
            Name = "Reviewer"
        }, Token);
        var owner = Guid.NewGuid();
        var setup = new SwarmSetup
        {
            OperationId = Guid.NewGuid(),
            Title = "Private summary",
            Model = Model,
            ContinueRounds = true,
            Assignment = "Check the text.",
            Participants = [Setup(author.Id).Participants[0], Setup(reviewer.Id).Participants[1]]
        };
        var id = (await service.CreateAsync(owner, setup, Token)).WorkspaceId;
        _ = await service.CommandAsync(owner, id, Command("Resume", 1), Token);
        foreach (var answer in new[]
                 {
                     "Original",
                     "Review of original"
                 })
        {
            var turn = AssertEx.NotNull(await turns.ClaimAsync(Token));
            _ = await turns.StartAsync(turn, Token);
            await turns.PublishAsync(turn, Answer(answer), Token);
        }

        var completed = await service.GetAsync(owner, id, Token);
        var member = completed.State.Participants[1].Id;
        _ = await service.CommandAsync(owner, id, Command("Compact", completed.Version, member), Token);
        var summary = AssertEx.NotNull(await turns.ClaimAsync(Token));
        var step = AssertEx.NotNull(summary.Step);
        _ = await turns.StartAsync(summary, Token);
        var current = await turns.CurrentAsync(summary, "Running", Token);
        var task = current.State.Tasks.Single(item => item.Id == summary.TaskId);
        var result = Fold("Notes from the review");
        SwarmMemory.Publish(current, task, step, result);
        AssertEx.Null(task.Access);

        _ = await agents.UpdateAsync(author.Id, Agent() with
        {
            Instructions = "Changed"
        }, Token);
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() =>
            service.CommitAsync(current, "Compacted", Token, task, stepAccess: step.Access));
        _ = await AssertEx.ThrowsAsync<SwarmValidationException>(() => turns.PublishAsync(summary, result, Token));
        AssertEx.Null((await service.GetAsync(owner, id, Token)).State.Participants[1].Memory);
    }

    [Test]
    public async Task Rebuild_SkipsOnlyWithdrawnOriginals_AndStopsWithoutStartingAnAssignment()
    {
        await using var host = await StartAsync(manual: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var owner = Guid.NewGuid();
        var (service, turns, detail) = await SingleAsync(scope.ServiceProvider, owner);
        var id = detail.WorkspaceId;
        var member = detail.State.Participants.Single().Id;
        var plan = new SwarmRoundPlan
        {
            Roles =
            [
                new SwarmRole
                {
                    ParticipantId = member,
                    Instruction = "Read",
                    Independent = true
                }
            ]
        };
        var prepared = await service.CommandAsync(owner, id, Plan("PlanRound", detail.Version, plan), Token);
        _ = await service.CommandAsync(owner, id, Run(prepared.Sequence, new SwarmRunLimits
        {
            Mode = "Limited",
            Rounds = "3"
        }), Token);
        var revisions = new List<Guid>();
        foreach (var answer in new[]
                 {
                     "Early note",
                     "Kept note",
                     "Last note"
                 })
        {
            var next = AssertEx.NotNull(await turns.ClaimAsync(Token));
            _ = await turns.StartAsync(next, Token);
            await turns.PublishAsync(next, Answer(answer), Token);
            var current = await service.GetAsync(owner, id, Token);
            revisions.Add(AssertEx.NotNull(current.State.Tasks.Single().Result).Id);
            AssertEx.Null(await turns.ClaimAsync(Token));
        }

        var version = (await service.GetAsync(owner, id, Token)).Version;
        foreach (var revision in new[]
                 {
                     revisions[0],
                     revisions[2]
                 })
        {
            version = (await service.CommandAsync(owner, id, new SwarmCommand
            {
                Action = "DeleteRevision",
                OperationId = Guid.NewGuid(),
                ExpectedVersion = version,
                RevisionId = revision
            }, Token)).Sequence;
        }

        _ = await service.CommandAsync(owner, id, Command("RebuildMemory", version, member), Token);
        AssertEx.Null(await turns.ClaimAsync(Token));
        var compact = AssertEx.NotNull(await turns.ClaimAsync(Token));
        var step = AssertEx.NotNull(compact.Step);
        AssertEx.Equal(revisions[1], step.SourceId);
        AssertEx.Equal(1L, step.Omitted);
        _ = await turns.StartAsync(compact, Token);
        await turns.PublishAsync(compact, Fold("Only the middle note"), Token);
        AssertEx.Null(await turns.ClaimAsync(Token));
        var reading = await service.MemoryAsync(owner, id, member, Token);
        AssertEx.Equal(2L, reading.Cursor.Through);
        var finished = await service.GetAsync(owner, id, Token);
        AssertEx.Equal("HistoryOmitted", finished.State.Reason);
        AssertEx.Equal(3L, finished.State.Participants.Single().SkipThrough);
        AssertEx.Equal(4L, finished.State.Session?.Attempts);
        AssertEx.Null(await turns.ClaimAsync(Token));
    }

    [Test]
    public async Task PrivateSummary_OnlyWhenNeeded_PreservesRecentTurnsAndNeverBecomesAnAnswer()
    {
        await using var host = await StartAsync(manual: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var owner = Guid.NewGuid();
        var (service, turns, detail) = await SingleAsync(scope.ServiceProvider, owner);
        var runner = scope.ServiceProvider.GetRequiredService<SwarmTurnRunner>();
        var id = detail.WorkspaceId;
        var member = detail.State.Participants.Single();
        _ = await service.CommandAsync(owner, id, Run(detail.Version, new SwarmRunLimits
        {
            Mode = "Open",
            ReviewEvery = "4"
        }), Token);
        foreach (var answer in new[]
                 {
                     "Older scene",
                     "Recent correction",
                     "Last scene"
                 })
        {
            var next = AssertEx.NotNull(await turns.ClaimAsync(Token));
            AssertEx.Null(next.Step);
            _ = await turns.StartAsync(next, Token);
            await turns.PublishAsync(next, Answer(answer), Token);
            AssertEx.Null(await turns.ClaimAsync(Token));
        }

        var summary = AssertEx.NotNull(await turns.ClaimAsync(Token));
        var request = await runner.PackageAsync(summary, Token);
        AssertEx.True(request.ConversationContext.Single().Content.Contains("Older scene", StringComparison.Ordinal));
        AssertEx.False(request.ConversationContext.Single().Content.Contains("Recent correction", StringComparison.Ordinal));
        AssertEx.Equal(0, request.AllowedTools.Count);
        _ = await turns.StartAsync(summary, Token);
        var result = Fold("Approximate private notes");
        await turns.PublishAsync(summary, result, Token);
        await turns.PublishAsync(summary, result, Token);
        var reading = await service.MemoryAsync(owner, id, member.Id, Token);
        AssertEx.Equal(1L, reading.Cursor.Through);
        AssertEx.Equal("stop", reading.Cursor.FinishReason);
        AssertEx.Equal(0, reading.Cursor.Offset);
        AssertEx.Equal("Approximate private notes", reading.Text);
        _ = await AssertEx.ThrowsAsync<SwarmNotFoundException>(() => service.MemoryAsync(Guid.NewGuid(), id, member.Id, Token));
        var turn = AssertEx.NotNull(await turns.ClaimAsync(Token));
        AssertEx.Null(turn.Step);
        var package = await runner.PackageAsync(turn, Token);
        var actual = string.Join(' ', package.ConversationContext.Select(message => message.Content));
        AssertEx.True(actual.Contains(reading.Text, StringComparison.Ordinal));
        AssertEx.True(actual.Contains("Recent correction", StringComparison.Ordinal));
        AssertEx.True(actual.Contains("Last scene", StringComparison.Ordinal));
        AssertEx.False(actual.Contains("Older scene", StringComparison.Ordinal));
        AssertEx.False(package.ResolvedSystemPrompt.Contains(reading.Text, StringComparison.Ordinal));
        _ = await turns.StartAsync(turn, Token);
        await turns.PublishAsync(turn, Answer("Fourth scene"), Token);
        var final = await service.GetAsync(owner, id, Token);
        AssertEx.Equal(4L, final.State.Session?.Tasks);
        AssertEx.Equal(5L, final.State.Session?.Attempts);
        AssertEx.Equal(4L, final.State.Participants.Single().Head?.Number);
        AssertEx.Equal("ReviewDue", final.State.Reason);
        AssertEx.Null(await turns.ClaimAsync(Token));
        var original = AssertEx.NotNull((await service.RoundAsync(owner, id, 1, Token)).Tasks.Single().Result);
        AssertEx.Equal("Older scene", (await service.ReadArtifactAsync(owner, id, original.Id, Token)).Content);
        var removal = new SwarmCommand
        {
            Action = "DeleteRevision",
            OperationId = Guid.NewGuid(),
            ExpectedVersion = final.Version,
            RevisionId = original.Id
        };
        _ = await service.CommandAsync(owner, id, removal, Token);
        _ = await AssertEx.ThrowsAsync<SwarmNotFoundException>(() => service.MemoryAsync(owner, id, member.Id, Token));
        _ = await AssertEx.ThrowsAsync<SwarmNotFoundException>(() => service.ReadArtifactAsync(owner, id, final.State.Participants.Single().Head!.Id, Token));
    }

    [Test]
    public async Task ManualCompaction_PreservesTheLastGoodCursorOnFailedRebuildAndStaysIdle()
    {
        await using var host = await StartAsync(manual: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var owner = Guid.NewGuid();
        var (service, turns, detail) = await SingleAsync(scope.ServiceProvider, owner);
        var id = detail.WorkspaceId;
        var member = detail.State.Participants.Single().Id;
        var start = await service.CommandAsync(owner, id, Command("Resume", detail.Version), Token);
        AssertEx.True(start.Sequence > detail.Version);
        var first = AssertEx.NotNull(await turns.ClaimAsync(Token));
        _ = await turns.StartAsync(first, Token);
        await turns.PublishAsync(first, Answer("Original private context"), Token);
        var completed = await service.GetAsync(owner, id, Token);
        _ = await service.CommandAsync(owner, id, Command("Compact", completed.Version, member), Token);
        var summary = AssertEx.NotNull(await turns.ClaimAsync(Token));
        _ = await turns.StartAsync(summary, Token);
        await turns.PublishAsync(summary, Fold("Preserved"), Token);
        AssertEx.Null(await turns.ClaimAsync(Token));
        var done = await service.GetAsync(owner, id, Token);
        AssertEx.Equal("Completed", done.State.Status);
        AssertEx.Equal(1L, done.State.Session?.Round);
        AssertEx.Equal(1, done.State.Tasks.Count);
        _ = await service.CommandAsync(owner, id, Command("RebuildMemory", done.Version, member), Token);
        var rebuild = AssertEx.NotNull(await turns.ClaimAsync(Token));
        _ = await turns.StartAsync(rebuild, Token);
        foreach (var bad in new[]
                 {
                     Fold("Incomplete", "length"),
                     Fold("Unconfirmed", null),
                     Fold(rebuild.Step!.Input),
                     Fold(" "),
                     Fold(new string('x', 2049))
                 })
        {
            _ = await AssertEx.ThrowsAsync<SwarmValidationException>(() => turns.PublishAsync(rebuild, bad, Token));
        }

        await turns.FailAsync(rebuild, "CompactionFailed", Token);
        AssertEx.Equal("Preserved", (await service.MemoryAsync(owner, id, member, Token)).Text);
        AssertEx.Null(await turns.ClaimAsync(Token));
        var paused = await service.GetAsync(owner, id, Token);
        _ = await service.CommandAsync(owner, id, Command("ForgetMemory", paused.Version, member), Token);
        _ = await AssertEx.ThrowsAsync<SwarmNotFoundException>(() => service.MemoryAsync(owner, id, member, Token));
        AssertEx.Null(await turns.ClaimAsync(Token));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RetiringDuringRebuild_ReleasesTheBoardAndIgnoresLateCallbacks(bool failed)
    {
        await using var host = await StartAsync(manual: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var owner = Guid.NewGuid();
        var (service, turns, detail) = await CompletedAsync(scope.ServiceProvider, owner);
        var id = detail.WorkspaceId;
        var writer = detail.State.Participants[0].Id;
        var editor = detail.State.Participants[2].Id;
        var enabled = await service.CommandAsync(owner, id, Command("EnableRounds", detail.Version), Token);
        _ = await service.CommandAsync(owner, id, Command("RebuildMemory", enabled.Sequence, editor), Token);
        var rebuild = AssertEx.NotNull(await turns.ClaimAsync(Token));
        _ = await turns.StartAsync(rebuild, Token);
        if (failed)
        {
            await turns.FailAsync(rebuild, "CompactionFailed", Token);
        }

        var before = await service.GetAsync(owner, id, Token);
        var retired = await service.CommandAsync(owner, id, Command("Retire", before.Version, editor), Token);
        await turns.FailAsync(rebuild, "Interrupted", Token);
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => turns.PublishAsync(rebuild, Fold("Late"), Token));
        var after = await service.GetAsync(owner, id, Token);
        AssertEx.Equal(retired.Sequence, after.Version);
        AssertEx.Equal(before.State.Session?.Attempts, after.State.Session?.Attempts);
        AssertEx.True(after.State.Tasks.All(task => task.Maintenance is null));
        var plan = new SwarmRoundPlan
        {
            Roles =
            [
                new SwarmRole
                {
                    ParticipantId = writer,
                    Instruction = "Continue."
                }
            ]
        };
        var next = await service.CommandAsync(owner, id, Plan("NextRound", after.Version, plan), Token);
        _ = await service.CommandAsync(owner, id, Command("Resume", next.Sequence), Token);
        var turn = AssertEx.NotNull(await turns.ClaimAsync(Token));
        AssertEx.Equal(writer, turn.ParticipantId);
        _ = await turns.StartAsync(turn, Token);
        await turns.PublishAsync(turn, Answer("Second draft"), Token);
        AssertEx.Equal("Completed", (await service.GetAsync(owner, id, Token)).State.Status);
    }

    [Test]
    public async Task LastAllowedAttemptCanCompact_WithoutRunningTheAssignment()
    {
        await using var host = await StartAsync(manual: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var owner = Guid.NewGuid();
        var (service, turns, detail) = await SingleAsync(scope.ServiceProvider, owner);
        var id = detail.WorkspaceId;
        _ = await service.CommandAsync(owner, id, Run(detail.Version, new SwarmRunLimits
        {
            Mode = "Limited",
            Attempts = "4"
        }), Token);
        for (var index = 0; index < 3; index++)
        {
            var next = AssertEx.NotNull(await turns.ClaimAsync(Token));
            _ = await turns.StartAsync(next, Token);
            await turns.PublishAsync(next, Answer("Original"), Token);
            AssertEx.Null(await turns.ClaimAsync(Token));
        }

        var summary = AssertEx.NotNull(await turns.ClaimAsync(Token));
        _ = await turns.StartAsync(summary, Token);
        await turns.PublishAsync(summary, Fold("One"), Token);
        var paused = await service.GetAsync(owner, id, Token);
        AssertEx.Equal("AttemptLimit", paused.State.Reason);
        AssertEx.Equal("Ready", paused.State.Tasks.Single().Status);
        AssertEx.Null(paused.State.Tasks.Single().Result);
        AssertEx.Null(await turns.ClaimAsync(Token));
        AssertEx.Equal(4L, paused.State.Session?.Attempts);
    }

    [Test]
    public async Task MultiBatchFold_RejectsALengthStopInBatchTwo_ThenResumesAtTheSameCharacter()
    {
        await using var host = await StartAsync(manual: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var owner = Guid.NewGuid();
        var (service, turns, detail) = await SingleAsync(scope.ServiceProvider, owner, new SwarmBudget
        {
            ContextTokens = 8192
        });
        var id = detail.WorkspaceId;
        var member = detail.State.Participants.Single().Id;
        _ = await service.CommandAsync(owner, id, Run(detail.Version, new SwarmRunLimits
        {
            Mode = "Open"
        }), Token);
        var original = AssertEx.NotNull(await turns.ClaimAsync(Token));
        _ = await turns.StartAsync(original, Token);
        await turns.PublishAsync(original, Answer(new string('a', 100_000)), Token);
        AssertEx.Null(await turns.ClaimAsync(Token));
        var one = AssertEx.NotNull(await turns.ClaimAsync(Token));
        var slice = AssertEx.NotNull(one.Step);
        AssertEx.True(slice.End > 0 && slice.End < slice.Total);
        _ = await turns.StartAsync(one, Token);
        await turns.PublishAsync(one, Fold("Part one."), Token);
        var two = AssertEx.NotNull(await turns.ClaimAsync(Token));
        var secondStep = AssertEx.NotNull(two.Step);
        AssertEx.Equal(slice.End, secondStep.Start);
        _ = await turns.StartAsync(two, Token);
        _ = await AssertEx.ThrowsAsync<SwarmValidationException>(() => turns.PublishAsync(two, Fold("Part two", "length"), Token));
        await turns.FailAsync(two, "CompactionFailed", Token);
        var preserved = await service.MemoryAsync(owner, id, member, Token);
        AssertEx.Equal(0L, preserved.Cursor.Through);
        AssertEx.Equal(slice.End, preserved.Cursor.Offset);
        AssertEx.Null(await turns.ClaimAsync(Token));
        var paused = await service.GetAsync(owner, id, Token);
        _ = await service.CommandAsync(owner, id, Command("Resume", paused.Version), Token);
        var retry = AssertEx.NotNull(await turns.ClaimAsync(Token));
        var retryStep = AssertEx.NotNull(retry.Step);
        AssertEx.Equal(slice.End, retryStep.Start);
        AssertEx.Equal(secondStep.Input, retryStep.Input);
        _ = await turns.StartAsync(retry, Token);
        await turns.PublishAsync(retry, Fold("Part one and part two."), Token);
        AssertEx.Equal(retryStep.End, (await service.MemoryAsync(owner, id, member, Token)).Cursor.Offset);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task TinyContext_PausesBeforeChargingAFold_AndServesTheNextWorkspaceOnTheSameWake(bool occupied)
    {
        await using var host = await StartAsync(manual: true, configure: TwoSwarmSlots);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var owner = Guid.NewGuid();
        if (occupied)
        {
            _ = await OccupySlotAsync(scope.ServiceProvider, owner);
        }

        var budget = new SwarmBudget
        {
            ContextTokens = 1152,
            MaxOutputTokens = 256
        };
        var (service, turns, detail) = await SingleAsync(scope.ServiceProvider, owner, budget);
        var id = detail.WorkspaceId;
        _ = await service.CommandAsync(owner, id, Run(detail.Version, new SwarmRunLimits
        {
            Mode = "Open"
        }), Token);
        var original = AssertEx.NotNull(await turns.ClaimAsync(Token));
        _ = await turns.StartAsync(original, Token);
        await turns.PublishAsync(original, Answer("History"), Token);
        AssertEx.Null(await turns.ClaimAsync(Token));

        var peer = (await SingleAsync(scope.ServiceProvider, owner)).Detail;
        _ = await service.CommandAsync(owner, peer.WorkspaceId, Run(peer.Version, new SwarmRunLimits
        {
            Mode = "Manual"
        }), Token);
        var signals = scope.ServiceProvider.GetRequiredService<SwarmSignals>();
        AssertEx.True(await signals.WaitAsync(null, TimeProvider.System, Token).AsTask().WaitAsync(TestBudgets.Contended, Token));
        var next = AssertEx.NotNull(await turns.ClaimAsync(Token));
        AssertEx.Equal(peer.WorkspaceId, next.WorkspaceId);
        AssertEx.Null(turns.NextWakeAtUtc);
        var paused = await service.GetAsync(owner, id, Token);
        AssertEx.Equal("ContextTooSmall", paused.State.Reason);
        AssertEx.Equal(1L, paused.State.Session?.Attempts);
        AssertEx.Null(paused.State.Session?.Consent);
    }
}
