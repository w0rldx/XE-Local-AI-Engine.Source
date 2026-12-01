namespace XE_Local_AI_Engine.Tests.Providers.LlamaServer;

using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Options;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>What a leaseholder may ask after its calls: whether the granted process still serves, and whether a key is an external attachment.</summary>
[Category(TestCategories.Unit)]
public sealed class SupervisorGrantedProcessTests
{
    private const string Model = "model-a";

    [Test]
    public async Task TheGrantedProcess_StillServesUnderAnOrdinaryDrain_UntilTheEjectTearsItDown()
    {
        await using var supervisor = SupervisorFactory.Create(new FakeProcessLauncher(), options: WithDrain(TimeSpan.FromMinutes(5)));
        await supervisor.EnsureRunningAsync(Model, ModelRole.Chat, CancellationToken.None);
        var acquisition = supervisor.TryAcquireInferenceLease(Model, ModelRole.Chat);
        var endpoint = AssertEx.NotNull(acquisition.Endpoint);

        var eject = supervisor.EjectAsync(Model, ModelRole.Chat, force: false, CancellationToken.None);

        AssertEx.Null(supervisor.FindRunningEndpoint(Model, ModelRole.Chat), "The draining process is not offered for reuse.");
        AssertEx.True(supervisor.IsGrantedProcessServing(endpoint), "The drain waits for this lease, so the leased process is still the one serving it.");
        AssertEx.NotNull(acquisition.Lease).Dispose();
        AssertEx.Equal(LlamaServerEjectOutcome.Ejected, await eject);
        AssertEx.False(supervisor.IsGrantedProcessServing(endpoint));
    }

    [Test]
    public async Task AForceEject_EndsTheGrantedProcessServing()
    {
        await using var supervisor = SupervisorFactory.Create(new FakeProcessLauncher(), options: WithDrain(TimeSpan.FromMilliseconds(50)));
        await supervisor.EnsureRunningAsync(Model, ModelRole.Chat, CancellationToken.None);
        var acquisition = supervisor.TryAcquireInferenceLease(Model, ModelRole.Chat);
        using var lease = acquisition.Lease;

        AssertEx.Equal(LlamaServerEjectOutcome.ForcedWhileBusy, await supervisor.EjectAsync(Model, ModelRole.Chat, force: true, CancellationToken.None));

        AssertEx.False(supervisor.IsGrantedProcessServing(AssertEx.NotNull(acquisition.Endpoint)));
    }

    [Test]
    public async Task OnlyAConfiguredAttachment_IsExternallyAttached()
    {
        await using var supervisor = SupervisorFactory.Create(new FakeProcessLauncher(), externalEndpoints: new LlamaServerExternalEndpointOptions
        {
            ChatEndpointsByModel = new Dictionary<string, Uri>(StringComparer.OrdinalIgnoreCase)
            {
                [Model] = new("http://127.0.0.1:19000/v1")
            }
        });

        AssertEx.True(supervisor.IsExternallyAttached(Model, ModelRole.Chat));
        AssertEx.False(supervisor.IsExternallyAttached(Model, ModelRole.Embedding));
        AssertEx.False(supervisor.IsExternallyAttached("model-b", ModelRole.Chat));
    }

    private static LlamaServerSupervisorOptions WithDrain(TimeSpan drain) =>
        new()
        {
            IdleTimeToLive = TimeSpan.FromHours(1),
            MaxLoadedProcesses = 3,
            MaxRestartAttempts = 3,
            EjectDrainTimeout = drain
        };
}
