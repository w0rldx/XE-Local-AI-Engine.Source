namespace XE_Local_AI_Engine.Tests.Integration;

using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using XE_Local_AI_Engine.Client.Services.Events;
using XE_Local_AI_Engine.Client.Services.Invocation;
using XE_Local_AI_Engine.Client.Services.Swarms;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Tests.Testing;
using static SwarmTestSupport;

[Category(TestCategories.Integration)]
public sealed class SwarmGroupTests
{
    [Test]
    public async Task Rotation_ServesAllGroupsBeforeReturningToTheFirst_EvenAcrossScopes()
    {
        await using var host = await StartAsync(manual: true);
        var services = host.Factory.Services;
        await using var scope = services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<SwarmService>();
        var definition = await AddAgentAsync(scope.ServiceProvider);
        var owner = Guid.NewGuid();
        var ids = new HashSet<Guid>();
        for (var index = 0; index < 3; index++)
        {
            var id = (await service.CreateAsync(owner, Setup(definition.Id), Token)).WorkspaceId;
            _ = ids.Add(id);
            _ = await service.CommandAsync(owner, id, Command("Resume", 1), Token);
        }

        var order = new List<Guid>();
        for (var index = 0; index < 6; index++)
        {
            await using var next = services.CreateAsyncScope();
            var turns = next.ServiceProvider.GetRequiredService<SwarmTurns>();
            var attempt = AssertEx.NotNull(await turns.ClaimAsync(Token));
            order.Add(attempt.WorkspaceId);
            // No second reservation before the first one has a verified spare slot.
            AssertEx.Null(await turns.ClaimAsync(Token));
            _ = await turns.StartAsync(attempt, Token);
            AssertEx.Null(await turns.ClaimAsync(Token));
            await turns.PublishAsync(attempt, Answer("isolated " + attempt.WorkspaceId.ToString("N")), Token);
        }

        AssertEx.True(ids.SetEquals(order.Take(3)));
        AssertEx.True(order.Take(3).SequenceEqual(order.Skip(3)));
        var pending = AssertEx.NotNull(await scope.ServiceProvider.GetRequiredService<SwarmTurns>().ClaimAsync(Token));
        await scope.ServiceProvider.GetRequiredService<SwarmTurns>().RecoverAsync(Token);
        foreach (var id in ids)
        {
            var detail = await service.GetAsync(owner, id, Token);
            AssertEx.Equal("Interrupted", detail.State.Status);
            AssertEx.Equal("HostRestarted", detail.State.Reason);
            AssertEx.Equal(id == pending.WorkspaceId ? 3 : 2, detail.State.Attempts);
            AssertEx.Equal(2, detail.State.Tasks.Count(task => task.Status == "Completed"));
            AssertEx.Equal("isolated " + id.ToString("N"), (await service.ReadArtifactAsync(owner, id, detail.State.Tasks[1].Result!.Id, Token)).Content);
        }

        AssertEx.Null(await scope.ServiceProvider.GetRequiredService<SwarmTurns>().ClaimAsync(Token));
    }

    [Test]
    public async Task Rotation_KeepsTheNextModelInFrontOfWorkThatCouldShareTheCurrentModel()
    {
        const string other = "review:Q4_K_M";
        await using var host = await StartAsync(manual: true, peerKey: other, configure: TwoSwarmSlots);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var owner = Guid.NewGuid();
        var active = await OccupySlotAsync(services, owner);
        var (service, turns, peer) = await SingleAsync(services, owner);
        var definition = await AddAgentAsync(services);
        var setup = Setup(definition.Id, RuntimeModelId.Format(RuntimeIds.LlamaCpp, other));
        var waiting = (await service.CreateAsync(owner, setup, Token)).WorkspaceId;
        _ = await service.CommandAsync(owner, waiting, Command("Resume", 1), Token);
        _ = await service.CommandAsync(owner, peer.WorkspaceId, Command("Resume", peer.Version), Token);
        _ = services.GetRequiredService<SwarmSignals>().Order([active.WorkspaceId, waiting, peer.WorkspaceId]);
        AssertEx.Null(await turns.ClaimAsync(Token));
        await turns.PublishAsync(active, Answer("Complete"), Token);
        var next = AssertEx.NotNull(await turns.ClaimAsync(Token));
        AssertEx.Equal(waiting, next.WorkspaceId);
        AssertEx.Equal(SwarmMemory.DefaultWindow, next.InputTokenLimit);
    }

    [Test]
    public async Task CancellingOneOwner_PreservesTheOtherOwnersTurnAndPrivateOutput()
    {
        var runner = Substitute.For<IInvocationRunner>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await StartAsync(runner: runner, wide: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IWorkerEventDispatcher>();
        HoldRunningTurns(runner, dispatcher, release);
        var service = scope.ServiceProvider.GetRequiredService<SwarmService>();
        var definition = await AddAgentAsync(scope.ServiceProvider);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var a = (await service.CreateAsync(first, Setup(definition.Id), Token)).WorkspaceId;
        var b = (await service.CreateAsync(second, Setup(definition.Id), Token)).WorkspaceId;
        _ = await service.CommandAsync(first, a, Command("Resume", 1), Token);
        await AssertEx.EventuallyAsync(async () => await service.LiveAsync(first, a, Token) is not null, TestBudgets.Contended);
        _ = await service.CommandAsync(second, b, Command("Resume", 1), Token);
        await AssertEx.EventuallyAsync(async () => await service.LiveAsync(second, b, Token) is not null, TestBudgets.Contended);
        var survivor = AssertEx.NotNull(await service.LiveAsync(second, b, Token));
        AssertEx.Equal(2, dispatcher.SwarmSlots(Key).Active);
        _ = await AssertEx.ThrowsAsync<SwarmNotFoundException>(() => service.LiveAsync(first, b, Token));
        _ = await service.CommandAsync(first, a, Command("Cancel", (await service.GetAsync(first, a, Token)).Version), Token);
        await AssertEx.EventuallyAsync(() => dispatcher.SwarmSlots(Key).Active == 1, TestBudgets.Contended);
        AssertEx.Equal(survivor.AttemptId, AssertEx.NotNull(await service.LiveAsync(second, b, Token)).AttemptId);
        _ = await service.CommandAsync(second, b, Command("Pause", (await service.GetAsync(second, b, Token)).Version), Token);
        release.SetResult();
        await AssertEx.EventuallyAsync(async () => (await service.GetAsync(second, b, Token)).State.Status == "Paused"
                                                   && dispatcher.SwarmSlots(Key).Active == 0, TestBudgets.Contended);
        var completed = (await service.GetAsync(second, b, Token)).State.Tasks[0].Result!;
        AssertEx.Equal(AssertEx.NotNull(survivor.Text), (await service.ReadArtifactAsync(second, b, completed.Id, Token)).Content);
        _ = await AssertEx.ThrowsAsync<SwarmNotFoundException>(() => service.ReadArtifactAsync(first, a, completed.Id, Token));
        AssertEx.True((await service.GetAsync(first, a, Token)).State.Tasks.All(task => task.Result is null));
    }
}
