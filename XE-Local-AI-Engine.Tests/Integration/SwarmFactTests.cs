namespace XE_Local_AI_Engine.Tests.Integration;

using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Swarms;
using XE_Local_AI_Engine.Tests.Testing;
using static SwarmTestSupport;

[Category(TestCategories.Integration)]
public sealed class SwarmFactTests
{
    [Test]
    public async Task FactVersion_DistinguishesMalformedAndUnavailableVersions()
    {
        await using var host = await StartAsync(manual: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var (service, _, detail) = await SingleAsync(scope.ServiceProvider, OperatorId);
        var id = detail.WorkspaceId;
        _ = await service.CommandAsync(OperatorId, id, Confirm(detail.Version, "0", [], "42"), Token);
        var fact = AssertEx.NotNull((await service.GetAsync(OperatorId, id, Token)).State.Session).Facts.Single();
        var url = $"{Root}/{id}/facts/{fact.Id}/versions";
        using var client = host.Factory.CreateClient();
        using var invalid = await host.SendAsync(client, HttpMethod.Get, $"{url}/invalid");
        AssertEx.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var unavailable = await host.SendAsync(client, HttpMethod.Get, $"{url}/2");
        AssertEx.Equal(HttpStatusCode.NotFound, unavailable.StatusCode);
    }

    [Test]
    public async Task CancelledWorkspace_AllowsWithdrawalWithoutReopeningOrRestoringTheFact()
    {
        await using var host = await StartAsync(manual: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var (service, turns, detail) = await SingleAsync(scope.ServiceProvider, OperatorId);
        var id = detail.WorkspaceId;
        var member = detail.State.Participants.Single().Id;
        var added = await service.CommandAsync(OperatorId, id, Confirm(detail.Version, "0", [member], "42"), Token);
        var cancelled = await service.CommandAsync(OperatorId, id, Command("Cancel", added.Sequence), Token);
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() =>
            service.CommandAsync(OperatorId, id, Confirm(cancelled.Sequence, "1", [member], "43"), Token));
        var withdrawn = await service.CommandAsync(OperatorId, id, new SwarmCommand
        {
            Action = "WithdrawFact",
            OperationId = Guid.NewGuid(),
            ExpectedVersion = cancelled.Sequence,
            Fact = new SwarmFactRequest
            {
                Kind = "Environment",
                Key = "party",
                ExpectedVersion = "1"
            }
        }, Token);
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() =>
            service.CommandAsync(OperatorId, id, Confirm(withdrawn.Sequence, "2", [member], restore: "1"), Token));

        using var client = host.Factory.CreateClient();
        using var response = await host.SendAsync(client, HttpMethod.Get, $"{Root}/{id}");
        AssertEx.Equal(HttpStatusCode.OK, response.StatusCode);
        var current = AssertEx.NotNull(await response.Content.ReadFromJsonAsync<SwarmDetail>(Token));
        AssertEx.Equal("Cancelled", current.State.Status);
        AssertEx.True(AssertEx.NotNull(current.State.Session).Facts.Single().Withdrawn);
        AssertEx.Empty(AssertEx.NotNull(current.FactIdsByParticipant)[member]);
        AssertEx.Null(await turns.ClaimAsync(Token));
    }

    [Test]
    public async Task Correction_InterruptsOldTurnsAndRestoresExactValuesAsANewVersion()
    {
        await using var host = await StartAsync(manual: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var owner = Guid.NewGuid();
        var (service, turns, detail) = await SingleAsync(scope.ServiceProvider, owner);
        var id = detail.WorkspaceId;
        var member = detail.State.Participants[0].Id;
        const string original = """{"gold":9007199254740993,"level":3}""";
        var first = Confirm(detail.Version, "0", [member], original);
        var added = await service.CommandAsync(owner, id, first, Token);
        var saved = await service.GetAsync(owner, id, Token);
        var fact = AssertEx.NotNull(saved.State.Session).Facts.Single();
        AssertEx.Equal("1", fact.Version);
        AssertEx.True((await service.CommandAsync(owner, id, first, Token)).Replayed);
        _ = await AssertEx.ThrowsAsync<SwarmNotFoundException>(() => service.FactAsync(Guid.NewGuid(), id, fact.Id, "1", Token));
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => service.CommandAsync(owner, id, Confirm(added.Sequence, "0", [member], "5"), Token));
        var plan = new SwarmRoundPlan
        {
            Roles =
            [
                new SwarmRole
                {
                    ParticipantId = member,
                    Instruction = "Check state",
                    Facts = [fact.Id],
                    CheckFacts = true
                }
            ]
        };
        var staged = await service.CommandAsync(owner, id, Plan("PlanRound", added.Sequence, plan), Token);
        _ = await service.CommandAsync(owner, id, Run(staged.Sequence, new SwarmRunLimits
        {
            Mode = "Open",
            PauseOnWarning = true
        }), Token);
        var stale = AssertEx.NotNull(await turns.ClaimAsync(Token));
        AssertEx.True(AssertEx.NotNull(stale.Facts).Contains(original, StringComparison.Ordinal));
        _ = await turns.StartAsync(stale, Token);
        var running = await service.GetAsync(owner, id, Token);
        var correction = await service.CommandAsync(owner, id, Confirm(running.Version, "1", [member], "12.700"), Token);
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => turns.PublishAsync(stale, Answer("Old value"), Token));
        var paused = await service.GetAsync(owner, id, Token);
        AssertEx.Equal("FactChanged", paused.State.Reason);
        AssertEx.Null(AssertEx.NotNull(paused.State.Session).Consent);
        _ = await service.CommandAsync(owner, id, Command("Resume", correction.Sequence), Token);
        var next = AssertEx.NotNull(await turns.ClaimAsync(Token));
        AssertEx.True(AssertEx.NotNull(next.Facts).Contains("12.700", StringComparison.Ordinal));
        _ = await turns.StartAsync(next, Token);
        await turns.PublishAsync(next, Answer("Using [F1=Environment.party@1]"), Token);
        var completed = await service.GetAsync(owner, id, Token);
        AssertEx.Equal("FactMismatch", AssertEx.NotNull(completed.State.Session).Warnings.Single().Reason);
        AssertEx.Equal("12.700", (await service.FactAsync(owner, id, fact.Id, "2", Token)).Value);
        _ = await service.CommandAsync(owner, id, Confirm(completed.Version, "2", [member], restore: "1"), Token);
        await using var reopened = host.Factory.Services.CreateAsyncScope();
        var restored = await reopened.ServiceProvider.GetRequiredService<SwarmService>().FactAsync(owner, id, fact.Id, "3", Token);
        AssertEx.Equal("1", restored.Fact.RestoredFrom);
        AssertEx.Equal(original, restored.Value);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task ReviewOrFailure_InterruptsQueuedPeersAndDrainsStartedTurns(bool failed, bool peerStarted)
    {
        await using var host = await StartAsync(manual: true, configure: TwoSwarmSlots);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var owner = Guid.NewGuid();
        var (service, turns, detail) = await SingleAsync(scope.ServiceProvider, owner);
        var id = detail.WorkspaceId;
        var author = detail.State.Participants.Single();
        var invite = await service.CommandAsync(owner, id, Invite(author, detail.Version, "Peer"), Token);
        var added = await service.CommandAsync(owner, id, Confirm(invite.Sequence, "0", [author.Id], "5"), Token);
        var current = await service.GetAsync(owner, id, Token);
        var fact = AssertEx.NotNull(current.State.Session).Facts.Single().Id;
        var plan = new SwarmRoundPlan
        {
            Roles =
            [
                new SwarmRole
                {
                    ParticipantId = author.Id,
                    Instruction = "Verify",
                    Facts = [fact],
                    CheckFacts = true
                },
                new SwarmRole
                {
                    ParticipantId = current.State.Participants[^1].Id,
                    Instruction = "Read"
                }
            ]
        };
        var staged = await service.CommandAsync(owner, id, Plan("PlanRound", added.Sequence, plan), Token);
        _ = await service.CommandAsync(owner, id, Run(staged.Sequence, new SwarmRunLimits
        {
            Mode = "Open",
            PauseOnWarning = true
        }), Token);
        var first = AssertEx.NotNull(await turns.ClaimAsync(Token));
        _ = await turns.StartAsync(first, Token);
        var peer = AssertEx.NotNull(await turns.ClaimAsync(Token));
        using var waiting = new CancellationTokenSource();
        var signals = scope.ServiceProvider.GetRequiredService<SwarmSignals>();
        signals.Register(peer.AttemptId, waiting.CancelAsync);
        if (peerStarted)
        {
            _ = await turns.StartAsync(peer, Token);
        }

        if (failed)
        {
            await turns.FailAsync(first, "TurnFailed", Token);
        }
        else
        {
            await turns.PublishAsync(first, Answer("Using [F1=Environment.party@2]"), Token);
        }

        if (peerStarted)
        {
            AssertEx.Equal("Pausing", (await service.GetAsync(owner, id, Token)).State.Status);
            await turns.PublishAsync(peer, Answer("Already running"), Token);
        }
        else
        {
            _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => turns.StartAsync(peer, Token));
        }

        AssertEx.Equal(!peerStarted, waiting.IsCancellationRequested);
        signals.Release(peer.AttemptId);
        var paused = await service.GetAsync(owner, id, Token);
        AssertEx.Equal(failed ? "Interrupted" : "Paused", paused.State.Status);
        AssertEx.Equal(failed ? "TurnFailed" : "ReviewWarning", paused.State.Reason);
        AssertEx.Null(AssertEx.NotNull(paused.State.Session).Consent);
        AssertEx.Equal(peerStarted ? "Completed" : "Interrupted", paused.State.Tasks.Single(item => item.Id == peer.TaskId).Status);
        AssertEx.Null(await turns.ClaimAsync(Token));
        if (!peerStarted || failed)
        {
            _ = await service.CommandAsync(owner, id, Command("Resume", paused.Version), Token);
            var resumed = AssertEx.NotNull(await turns.ClaimAsync(Token));
            AssertEx.Equal(failed ? first.TaskId : peer.TaskId, resumed.TaskId);
            AssertEx.True(first.AttemptId != resumed.AttemptId && peer.AttemptId != resumed.AttemptId);
        }
    }

    [Test]
    public async Task RestrictedFact_KeepsOriginalAudienceAcrossCorrectionsAndRevocation()
    {
        await using var host = await StartAsync(manual: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var owner = Guid.NewGuid();
        var (service, _, detail) = await CompletedAsync(scope.ServiceProvider, owner);
        var id = detail.WorkspaceId;
        var author = detail.State.Participants[0].Id;
        var reviewer = detail.State.Participants[1].Id;
        var enabled = await service.CommandAsync(owner, id, Command("EnableRounds", detail.Version), Token);
        var pasted = await service.CommandAsync(owner, id, Source(enabled.Sequence, Paste("session notes")), Token);
        var source = AssertEx.NotNull((await service.GetAsync(owner, id, Token)).State.Session).Sources.Single();
        var shared = await service.CommandAsync(owner, id, Share(pasted.Sequence, source.Id, [author]), Token);
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() =>
            service.CommandAsync(owner, id, Confirm(shared.Sequence, "0", [reviewer], "1", source.Id), Token));
        var accepted = await service.CommandAsync(owner, id, Confirm(shared.Sequence, "0", [author], "2", source.Id), Token);
        var available = await service.GetAsync(owner, id, Token);
        var fact = AssertEx.NotNull(available.State.Session).Facts.Single();
        var choices = AssertEx.NotNull(available.FactIdsByParticipant);
        AssertEx.Equal(fact.Id, choices[author].Single());
        AssertEx.Empty(choices[reviewer]);
        var forbidden = new SwarmRoundPlan
        {
            Roles =
            [
                new SwarmRole
                {
                    ParticipantId = reviewer,
                    Instruction = "Read",
                    Facts = [fact.Id]
                }
            ]
        };
        _ = await AssertEx.ThrowsAsync<SwarmNotFoundException>(() =>
            service.CommandAsync(owner, id, Plan("NextRound", accepted.Sequence, forbidden), Token));
        _ = await AssertEx.ThrowsAsync<SwarmValidationException>(() =>
            service.CommandAsync(owner, id, Confirm(accepted.Sequence, "1", [reviewer], restore: "1"), Token));
        var approved = await service.CommandAsync(owner, id, Confirm(accepted.Sequence, "1", [author], restore: "1"), Token);
        _ = await service.CommandAsync(owner, id, Remove(approved.Sequence, source.Id), Token);
        var unavailable = await service.GetAsync(owner, id, Token);
        AssertEx.Equal(author, AssertEx.NotNull(unavailable.State.Session).Facts.Single().Audience.Single());
        AssertEx.Empty(AssertEx.NotNull(unavailable.FactIdsByParticipant)[author]);
        _ = await AssertEx.ThrowsAsync<SwarmNotFoundException>(() => service.FactAsync(owner, id, fact.Id, "1", Token));
        _ = await AssertEx.ThrowsAsync<SwarmNotFoundException>(() => service.FactAsync(owner, id, fact.Id, "2", Token));
    }

    [Test]
    public async Task Proposal_RequiresReviewAndDoesNotRegainAccessThroughANewGrant()
    {
        await using var host = await StartAsync(manual: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var owner = Guid.NewGuid();
        var (service, _, detail) = await CompletedAsync(scope.ServiceProvider, owner);
        var id = detail.WorkspaceId;
        var author = detail.State.Participants[0].Id;
        var reviewer = detail.State.Participants[1].Id;
        var revision = AssertEx.NotNull(detail.State.Tasks[0].Result);
        var enabled = await service.CommandAsync(owner, id, Command("EnableRounds", detail.Version), Token);
        foreach (var value in new[]
                 {
                     """{"x":1,"x":2}""",
                     "[[[[[[[[[null]]]]]]]]]",
                     "00",
                     new string('4', 8193)
                 })
        {
            _ = await AssertEx.ThrowsAsync<SwarmValidationException>(() =>
                service.CommandAsync(owner, id, Confirm(enabled.Sequence, "0", [reviewer], value), Token));
        }

        var approved = await service.CommandAsync(owner, id, Confirm(enabled.Sequence, "0", [reviewer], "42", revision: revision.Id), Token);
        var fact = AssertEx.NotNull((await service.GetAsync(owner, id, Token)).State.Session).Facts.Single();
        AssertEx.Equal(author, fact.AuthorId);
        AssertEx.Equal(revision.Id, fact.RevisionId);
        var editor = detail.State.Participants[2].Id;
        var extended = await service.CommandAsync(owner, id, Confirm(approved.Sequence, "1", [reviewer, editor], "43"), Token);
        AssertEx.Equal("43", (await service.FactAsync(owner, id, fact.Id, "2", Token)).Value);
        var before = AssertEx.NotNull((await service.GetAsync(owner, id, Token)).FactIdsByParticipant);
        AssertEx.Equal(fact.Id, before[editor].Single());
        AssertEx.Equal(fact.Id, before[reviewer].Single());
        var removed = await service.CommandAsync(owner, id, Command("Revoke", extended.Sequence, editor, sender: author), Token);
        AssertEx.Empty(AssertEx.NotNull((await service.GetAsync(owner, id, Token)).FactIdsByParticipant)[editor]);
        var regranted = await service.CommandAsync(owner, id, Command("Grant", removed.Sequence, editor, sender: author), Token);
        _ = await AssertEx.ThrowsAsync<SwarmNotFoundException>(() => service.FactAsync(owner, id, fact.Id, "2", Token));
        var after = AssertEx.NotNull((await service.GetAsync(owner, id, Token)).FactIdsByParticipant);
        AssertEx.Empty(after[editor]);
        AssertEx.Empty(after[reviewer]);
        AssertEx.Equal("42", (await service.FactAsync(owner, id, fact.Id, "1", Token)).Value);
        var revoked = await service.CommandAsync(owner, id, Command("Revoke", regranted.Sequence, reviewer, sender: author), Token);
        _ = await service.CommandAsync(owner, id, Command("Grant", revoked.Sequence, reviewer, sender: author), Token);
        _ = await AssertEx.ThrowsAsync<SwarmNotFoundException>(() => service.FactAsync(owner, id, fact.Id, "1", Token));
    }

    private static SwarmCommand Confirm(long version, string expected, Guid[] audience, string? value = null,
        Guid? source = null, Guid? revision = null, string? restore = null) =>
        new()
        {
            Action = "ConfirmFact",
            OperationId = Guid.NewGuid(),
            ExpectedVersion = version,
            Fact = new SwarmFactRequest
            {
                Kind = "Environment",
                Key = "party",
                ExpectedVersion = expected,
                Audience = audience,
                Type = value is null ? null : "Json",
                Value = value,
                RestoreVersion = restore,
                SourceId = source,
                RevisionId = revision
            }
        };
}
