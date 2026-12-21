namespace XE_Local_AI_Engine.Client.Services.Strata.Serving;

using XE_Local_AI_Engine.Client.Services.Capacity;
using XE_Local_AI_Engine.Client.Services.Capacity.Implementation;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Capabilities;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Providers.OpenAICompat;
using XE_Local_AI_Engine.Providers.StableDiffusionCpp.Contracts;
using XE_Local_AI_Engine.Providers.Strata.Contracts;
using XE_Local_AI_Engine.Providers.WhisperCpp.Contracts;

internal sealed class StrataGpuAdmission
{
    internal const long RequiredRam = 10500L << 20;
    private const string Busy = "Strata needs exclusive GPU access. Finish active work or eject resident models, then try again.";
    private readonly IGpuWorkGate _gate;
    private readonly GpuIdleHolderBroker _broker;
    private readonly ILlamaServerProcessSupervisor _llama;
    private readonly IWhisperRuntimeActivityGate _speech;
    private readonly IImageRuntimeActivityGate _images;
    private readonly IGpuModelLoadAdmission _loads;
    private readonly IServiceScopeFactory _scopes;

    public StrataGpuAdmission(IGpuWorkGate gate, GpuIdleHolderBroker broker, ILlamaServerProcessSupervisor llama,
        IWhisperRuntimeActivityGate speech, IImageRuntimeActivityGate images, IGpuModelLoadAdmission loads, IServiceScopeFactory scopes)
    {
        _gate = gate;
        _broker = broker;
        _llama = llama;
        _speech = speech;
        _images = images;
        _loads = loads;
        _scopes = scopes;
    }

    internal async Task<IAsyncDisposable> ReserveAsync(IGpuIdleHolder owner, CancellationToken ct)
    {
        if (_llama.ListRunningProcesses().Any(static process => process.ActiveLeases > 0))
        {
            throw new ExternalProviderModelUnavailableException(Busy);
        }

        var hold = new Hold(_broker, owner);
        try
        {
            // Reserve all three independent spawn paths before checking live free memory.
            if (!_speech.TryAcquireMutationReservation(out hold.Speech) || !_images.TryAcquireMutationReservation(out hold.Images))
            {
                throw new ExternalProviderModelUnavailableException(Busy);
            }

            if (_gate.Holders.Count != 0 && !await _broker.WaitForReleaseAsync(GpuWorkAdmission.IdleHolderReleaseBound, ct))
            {
                throw new ExternalProviderModelUnavailableException(Busy);
            }

            // Register before closing the gate so a racing demand is remembered.
            _broker.Register(owner);
            if (!_gate.TryBeginExclusive(GpuWorkKind.StrataServer, out hold.Gate))
            {
                throw new ExternalProviderModelUnavailableException(Busy);
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(GpuWorkAdmission.IdleHolderReleaseBound);
            foreach (var process in _llama.ListRunningProcesses())
            {
                if (process.ActiveLeases > 0 || !await _llama.TryEvictIdleAsync(process.ModelName, process.Role, timeout.Token))
                {
                    throw new ExternalProviderModelUnavailableException(Busy);
                }
            }

            // This lease also refuses an in-flight spawn which raced the idle scan.
            hold.Llama = await _llama.AcquireRuntimeMutationLeaseOrNullAsync(timeout.Token, raisesDemand: false)
                         ?? throw new ExternalProviderModelUnavailableException(Busy);
        }
        catch
        {
            await hold.DisposeAsync();
            throw;
        }

        return hold;
    }

    internal async Task StartAsync(IStrataSession session, StrataRecipe recipe, int context, CancellationToken ct)
    {
        using var ticket = await _loads.AcquireAsync(ct);
        await using var scope = _scopes.CreateAsyncScope();
        var capacity = scope.ServiceProvider.GetRequiredService<ICapacityService>();
        var footprint = new ResourceFootprint(recipe.RequiredVramBytes, RequiredRam);
        var fit = await capacity.TryReserveFixedFootprintAsync(footprint, ct);
        using var reservation = fit.Reservation ?? throw new ExternalProviderModelUnavailableException(fit.Refusal ?? Busy);
        await session.StartAsync(context, ct);
    }

    private sealed class Hold : IAsyncDisposable
    {
        private readonly GpuIdleHolderBroker _broker;
        private readonly IGpuIdleHolder _owner;
        internal IDisposable? Gate;
        internal IRuntimeActivityLease? Speech;
        internal IRuntimeActivityLease? Images;
        internal ILlamaServerRuntimeMutationLease? Llama;

        internal Hold(GpuIdleHolderBroker broker, IGpuIdleHolder owner)
        {
            _broker = broker;
            _owner = owner;
        }

        public async ValueTask DisposeAsync()
        {
            using var gate = Gate;
            try
            {
                await using var speech = Speech;
                await using var images = Images;
                await using var llama = Llama;
            }
            finally
            {
                _broker.Deregister(_owner);
            }
        }
    }
}
