namespace XE_Local_AI_Engine.Tests.Integration;

using Microsoft.Extensions.DependencyInjection;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Swarms;
using XE_Local_AI_Engine.Tests.Testing;
using static SwarmTestSupport;

[Category(TestCategories.Integration)]
public sealed class SwarmMembershipTests
{
    private const string Objective = "Check spelling";
    private const string Request = """{"action":"RequestChild","objective":"Check spelling"}""";

    [Test]
    public async Task Invitations_PinTheSelectedDefinitionAndNeverReuseRetiredSlots()
    {
        await using var host = await StartAsync(manual: true, enableReleases: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var group = await CreateAsync(scope.ServiceProvider);
        var parent = group.State.Participants.Single();
        var version = group.Version;
        _ = await AssertEx.ThrowsAsync<SwarmNotFoundException>(() =>
            group.Service.CommandAsync(Guid.NewGuid(), group.Id, Invite(parent, version, "Peer"), Token));
        _ = await AssertEx.ThrowsAsync<SwarmValidationException>(() =>
            group.SendAsync(Invite(parent, version, "Peer", definitionVersion: parent.DefinitionVersion + 1)));
        for (var index = 1; index < SwarmAssignments.MaxParticipants; index++)
        {
            var offer = Invite(parent, version, $"Peer {index}");
            version = await group.SendAsync(offer);
            AssertEx.Equal(version, await group.SendAsync(offer));
            var state = (await group.ReadAsync()).State;
            var invited = state.Participants[^1];
            AssertEx.Empty(state.Grants);
            AssertEx.Equal(index + 1, state.Participants.Select(item => item.Id).Distinct().Count());
            AssertEx.Equal(index + 1, state.Participants.Select(item => item.ArtifactId).Distinct().Count());
            version = await group.SendAsync(Command("Retire", version, invited.Id));
            _ = await AssertEx.ThrowsAsync<SwarmValidationException>(() => group.SendAsync(Command("Steer", version, invited.Id, "stale")));
        }

        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => group.SendAsync(Invite(parent, version, "Extra")));
        var final = await group.ReadAsync();
        AssertEx.Equal(SwarmAssignments.MaxParticipants, final.State.Participants.Count);
        AssertEx.Equal(1, final.State.Participants.Count(item => !item.Retired));
        AssertEx.Empty(host.ChatRequests());
    }

    [Test]
    public async Task ChildRequiresOneExplicitOfferAndOneOwnerGrant_RetirementStopsTheFamily()
    {
        await using var host = await StartAsync(manual: true, enableReleases: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var group = await CreateAsync(scope.ServiceProvider);
        var parent = group.State.Participants.Single();
        var source = group.State.Tasks.Single();
        var requested = await RequestAsync(group);
        AssertEx.Equal("Pending", requested.State.Tasks.Single().ChildRequest);
        AssertEx.Equal(1, requested.State.Participants.Count);
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() =>
            group.SendAsync(Invite(parent, requested.Version, "Child", source.Id, objective: "substituted")));
        var version = await group.SendAsync(Invite(parent, requested.Version, "Child", source.Id));
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => group.SendAsync(Invite(parent, version, "Other", source.Id)));
        var accepted = await group.ReadAsync();
        var child = accepted.State.Participants[^1];
        var task = accepted.State.Tasks[^1];
        AssertEx.Equal(parent.Id, child.ParentId);
        AssertEx.Equal(source.Id, child.ParentTaskId);
        AssertEx.Equal(source.Id, task.InputTaskIds.Single());
        AssertEx.True(SwarmAssignments.CanReadInput(accepted.State, accepted.State.Tasks[0], child.Id));
        AssertEx.False(SwarmAssignments.Granted(accepted.State, child.Id, parent.Id));
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => group.SendAsync(Offer(task.Id, version)));
        version = await group.SendAsync(Invite(parent, version, "Peer"));
        var peer = (await group.ReadAsync()).State.Participants[^1];
        _ = await AssertEx.ThrowsAsync<SwarmValidationException>(() =>
            group.SendAsync(Command("Grant", version, peer.Id, sender: child.Id)));
        _ = await group.SendAsync(Command("Resume", version));
        var active = AssertEx.NotNull(await group.Turns.ClaimAsync(Token));
        AssertEx.Equal(child.Id, active.ParticipantId);
        AssertEx.True(active.ExpiresAtUtc <= child.ParentDeadlineUtc);
        _ = await group.Turns.StartAsync(active, Token);
        version = await group.SendAsync(Command("Retire", (await group.ReadAsync()).Version, parent.Id));
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => group.Turns.PublishAsync(active, Answer("late"), Token));
        var retired = await group.ReadAsync();
        AssertEx.Equal("Retired", retired.State.Tasks[1].Status);
        AssertEx.True(retired.State.Participants[1].Retired);
        AssertEx.False(retired.State.Grants.Any(item => item.Enabled));
        AssertEx.True(retired.State.Deliveries.Single().Revoked);
        AssertEx.Equal(2, retired.State.Attempts);
        AssertEx.Equal(Request, (await group.Service.ReadArtifactAsync(group.Owner, group.Id, requested.State.Tasks[0].Result!.Id, Token)).Content);
        _ = await group.SendAsync(Command("Resume", version));
        AssertEx.Equal(peer.Id, AssertEx.NotNull(await group.Turns.ClaimAsync(Token)).ParticipantId);
    }

    [Test]
    public async Task EveryChildTurnStillRequiresTheParentsRevision_AndSharesItsAttemptBudget()
    {
        await using var host = await StartAsync(manual: true, enableReleases: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var group = await CreateAsync(scope.ServiceProvider);
        var parent = group.State.Participants.Single();
        var requested = await RequestAsync(group);
        var version = await group.SendAsync(Invite(parent, requested.Version, "Child", group.State.Tasks.Single().Id));
        _ = await group.SendAsync(Command("Resume", version));
        var childTurn = AssertEx.NotNull(await group.Turns.ClaimAsync(Token));
        _ = await group.Turns.StartAsync(childTurn, Token);
        await group.Turns.PublishAsync(childTurn, Answer("checked"), Token);
        var complete = await group.ReadAsync();
        var child = complete.State.Participants[^1];
        var result = AssertEx.NotNull(complete.State.Tasks[^1].Result);
        version = await group.SendAsync(Command("Assign", complete.Version, child.Id, "another turn"));
        _ = await group.SendAsync(Command("Revoke", version, child.Id, sender: parent.Id));
        var blocked = await group.ReadAsync();
        AssertEx.Equal("Blocked", blocked.State.Tasks[^1].Status);
        AssertEx.Contains(blocked.RestrictedRevisions, result.Id);
        _ = await AssertEx.ThrowsAsync<SwarmNotFoundException>(() =>
            group.Service.ReadArtifactAsync(group.Owner, group.Id, result.Id, Token));
        blocked.State.Tasks[0].Attempts = SwarmAssignments.MaxAttemptsPerParticipant - 1;
        AssertEx.False(SwarmMembership.HasBudget(blocked.State, parent));
        AssertEx.False(SwarmMembership.HasBudget(blocked.State, child));
    }

    [Test]
    public async Task AnUnsolicitedRequestAnExpiredOfferAndAnExtraFieldCannotCreateMembers()
    {
        var clock = new ManualTimeProvider(TimeProvider.System.GetUtcNow());
        await using var host = await StartAsync(manual: true, enableReleases: true, clock: clock);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var group = await CreateAsync(scope.ServiceProvider);
        var source = group.State.Tasks.Single();
        var parent = group.State.Participants.Single();
        SwarmMembership.Request(group.State, source, Request);
        AssertEx.Null(source.ChildRequest);
        source.ChildRequest = "Offered";
        SwarmMembership.Request(group.State, source, """{"action":"RequestChild","objective":"x","grants":["*"]}""");
        AssertEx.Equal("Unused", source.ChildRequest);
        var pending = await RequestAsync(group);
        clock.Advance(TimeSpan.FromMinutes(31));
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => group.SendAsync(Invite(parent, pending.Version, "Child", source.Id)));
        AssertEx.Equal("Withdrawn", (await group.ReadAsync()).State.Tasks[0].ChildRequest);
    }

    [Test]
    public async Task PrivilegedCommandsRemainUnavailableWhenDisabled()
    {
        await using var host = await StartAsync(manual: true, enableReleases: false);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var group = await CreateAsync(scope.ServiceProvider);
        var parent = group.State.Participants.Single();
        _ = await AssertEx.ThrowsAsync<SwarmValidationException>(() => group.SendAsync(Invite(parent, group.Version, "Peer")));
        _ = await AssertEx.ThrowsAsync<SwarmValidationException>(() => group.SendAsync(Offer(group.State.Tasks[0].Id, group.Version)));
        _ = await AssertEx.ThrowsAsync<SwarmValidationException>(() => group.SendAsync(Command("Retire", group.Version, parent.Id)));
        AssertEx.False((await group.ReadAsync()).CanManageMembers);
    }

    private static async Task<SwarmDetail> RequestAsync(Group group)
    {
        var offered = await group.SendAsync(Offer(group.State.Tasks.Single().Id, group.Version));
        _ = await group.SendAsync(Command("Resume", offered));
        var attempt = AssertEx.NotNull(await group.Turns.ClaimAsync(Token));
        _ = await group.Turns.StartAsync(attempt, Token);
        await group.Turns.PublishAsync(attempt, Answer(Request), Token);
        return await group.ReadAsync();
    }

    private static SwarmCommand Offer(Guid task, long version) =>
        new()
        {
            OperationId = Guid.NewGuid(),
            ExpectedVersion = version,
            Action = "OfferChild",
            TaskId = task
        };

    private static SwarmCommand Invite(SwarmParticipant parent, long version, string label, Guid? task = null, int? definitionVersion = null,
        string objective = Objective) =>
        new()
        {
            OperationId = Guid.NewGuid(),
            ExpectedVersion = version,
            Action = "Invite",
            TaskId = task,
            Invite = new SwarmRosterEntry
            {
                DefinitionId = parent.DefinitionId,
                DefinitionVersion = definitionVersion ?? parent.DefinitionVersion,
                Label = label,
                Objective = objective,
                Model = parent.Model,
                ReasoningEffort = parent.ReasoningEffort
            }
        };

    private static async Task<Group> CreateAsync(IServiceProvider services)
    {
        var service = services.GetRequiredService<SwarmService>();
        var agent = await AddAgentAsync(services);
        var owner = Guid.NewGuid();
        var receipt = await service.CreateAsync(owner, new SwarmSetup
        {
            OperationId = Guid.NewGuid(),
            Model = Model,
            Title = "Group",
            Assignment = "Test",
            Participants =
            [
                new SwarmRosterEntry
                {
                    DefinitionId = agent.Id,
                    Label = "Parent",
                    Objective = "Check"
                }
            ]
        }, Token);
        var detail = await service.GetAsync(owner, receipt.WorkspaceId, Token);
        return new Group(owner, service, services.GetRequiredService<SwarmTurns>(), detail);
    }

    private readonly record struct Group(Guid Owner, SwarmService Service, SwarmTurns Turns, SwarmDetail Detail)
    {
        public Guid Id => Detail.WorkspaceId;
        public long Version => Detail.Version;
        public SwarmState State => Detail.State;

        public async Task<long> SendAsync(SwarmCommand command) =>
            (await Service.CommandAsync(Owner, Id, command, Token)).Sequence;

        public Task<SwarmDetail> ReadAsync() =>
            Service.GetAsync(Owner, Id, Token);
    }
}
