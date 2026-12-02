namespace XE_Local_AI_Engine.Tests.Vllm;

using XE_Local_AI_Engine.Client.Services.Vllm;
using XE_Local_AI_Engine.Client.Services.Vllm.Serving;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Tests.Testing;
using OS = TUnit.Core.Enums.OS;

/// <summary>The vLLM management and setup facets over the real coordinator (<see cref="VllmCoordinatorHarness" />): the operator's stop and the runtime card's status.</summary>
[Category(TestCategories.Unit)]
[RunOn(OS.Linux)]
public sealed class VllmManagementTests
{
    [Test]
    public async Task AnIdleStop_StopsTheServer()
    {
        await using var harness = await VllmCoordinatorHarness.CreateAsync();
        await (await harness.AcquireReadyAsync()).DisposeAsync();

        var stop = await Management(harness).StopAsync(force: false, CancellationToken.None);

        AssertEx.Equal(RuntimeActionOutcome.Completed, stop.Outcome, stop.Message);
        AssertEx.Equal(1L, harness.Supervisor.Stops.Single());
        AssertEx.Equal(VllmServerPhase.Stopped, harness.Coordinator.State.Phase);
    }

    [Test]
    public async Task AStopWhileATurnHoldsTheServer_IsRefusedBusy_AndTheServerKeepsServing()
    {
        await using var harness = await VllmCoordinatorHarness.CreateAsync();
        await using var lease = await harness.AcquireReadyAsync();

        var stop = await Management(harness).StopAsync(force: false, CancellationToken.None);

        AssertEx.Equal(RuntimeActionOutcome.Busy, stop.Outcome);
        AssertEx.Contains(stop.Message, "force the stop");
        AssertEx.Empty(harness.Supervisor.Stops);
        AssertEx.Equal(VllmServerPhase.Ready, harness.Coordinator.State.Phase);
    }

    [Test]
    public async Task AConfirmedForceStop_StopsTheServerUnderTheTurn()
    {
        await using var harness = await VllmCoordinatorHarness.CreateAsync();
        var lease = await harness.AcquireReadyAsync();

        var stop = await Management(harness).StopAsync(force: true, CancellationToken.None);
        await lease.DisposeAsync();

        AssertEx.Equal(RuntimeActionOutcome.Completed, stop.Outcome, stop.Message);
        AssertEx.Equal(1L, harness.Supervisor.Stops.Single());
        AssertEx.Equal(VllmServerPhase.Stopped, harness.Coordinator.State.Phase);
    }

    [Test]
    public async Task TheSetupStatus_ReportsTheRuntime_TheServedModelByRoutingId_AndAStopThatWasNotVerified()
    {
        await using var harness = await VllmCoordinatorHarness.CreateAsync();
        await (await harness.AcquireReadyAsync()).DisposeAsync();
        harness.Supervisor.StopVerified = false;

        var stop = await Management(harness).StopAsync(force: false, CancellationToken.None);
        var status = await new VllmSetup(Facade(harness), harness.Coordinator).GetStatusAsync(CancellationToken.None);

        AssertEx.Equal(RuntimeActionOutcome.Failed, stop.Outcome);
        AssertEx.Equal(RuntimeSetupState.Ready, status.State);
        AssertEx.True(status.Supported);
        AssertEx.Equal("vllm,torch,cuda,python", string.Join(',', status.InstalledComponents.Select(static component => component.Name)));
        AssertEx.Equal(AssertEx.NotNull(status.InstalledVersion), status.InstalledComponents[0].Version);
        AssertEx.NotNull(status.Gpu);
        var server = AssertEx.NotNull(status.Server);
        AssertEx.Equal(nameof(VllmServerPhase.StopUnverified), server.Phase);
        AssertEx.Equal(RuntimeModelId.Format(RuntimeIds.Vllm, VllmCoordinatorHarness.Entry.Id), server.RoutingModelId);
        AssertEx.Equal(0, server.Leases);
    }

    /// <summary>The facets hand the store's and coordinator's outcomes through unchanged: the two enums agree value for value and by name.</summary>
    [Test]
    public void EveryVllmOutcome_MapsToTheRuntimeOutcomeOfTheSameName()
    {
        foreach (var outcome in Enum.GetValues<VllmActionOutcome>())
        {
            var mapped = VllmManagement.ToRuntimeResult(new VllmActionResult
            {
                Outcome = outcome,
                Message = "m"
            });

            AssertEx.Equal(outcome.ToString(), mapped.Outcome.ToString());
            AssertEx.Equal("m", mapped.Message);
        }

        AssertEx.Equal(Enum.GetValues<VllmActionOutcome>().Length, Enum.GetValues<RuntimeActionOutcome>().Length);
    }

    private static VllmFacade Facade(VllmCoordinatorHarness harness) =>
        new(harness.Runtime.Service, harness.Store);

    private static VllmManagement Management(VllmCoordinatorHarness harness) =>
        new(Facade(harness), harness.Coordinator);
}
