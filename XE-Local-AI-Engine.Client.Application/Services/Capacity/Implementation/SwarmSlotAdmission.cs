namespace XE_Local_AI_Engine.Client.Services.Capacity.Implementation;

using XE_Local_AI_Engine.Providers.Abstractions.Capabilities;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Providers.LlamaServer.Options;

/// <summary>Confirms a managed pool and live reserve before sharing its resident weights.</summary>
public sealed class SwarmSlotAdmission
{
    private readonly ILlamaServerProcessSupervisor _supervisor;
    private readonly IHardwareProfiler _hardware;
    private readonly IPendingFootprintLedger _ledger;
    private readonly LlamaServerLaunchPolicyOptions _options;
    private readonly ILogger<SwarmSlotAdmission> _logger;

    public SwarmSlotAdmission(ILlamaServerProcessSupervisor supervisor, IHardwareProfiler hardware, IPendingFootprintLedger ledger,
        LlamaServerLaunchPolicyOptions options, ILogger<SwarmSlotAdmission> logger)
    {
        ArgumentNullException.ThrowIfNull(supervisor);
        ArgumentNullException.ThrowIfNull(hardware);
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        _supervisor = supervisor;
        _hardware = hardware;
        _ledger = ledger;
        _options = options;
        _logger = logger;
    }

    internal LlamaServerEndpoint? Pool(string modelName) =>
        _supervisor.FindRunningEndpoint(modelName, ModelRole.Chat) is { VerifiedSwarmPool: true } endpoint ? endpoint : null;

    internal async Task<bool> CanShareAsync(LlamaServerEndpoint endpoint, CancellationToken cancellationToken)
    {
        if (!endpoint.VerifiedSwarmPool || !_supervisor.IsGrantedProcessServing(endpoint))
        {
            return false;
        }

        try
        {
            using var gate = await _ledger.EnterDecisionAsync(cancellationToken);
            var profile = await _hardware.GetProfileAsync(forceRefresh: true, cancellationToken);
            // The pool and all per-sequence state are already resident. Charge only pending launches against the live reading.
            return CapacityService.HasSwarmHeadroom(profile, _ledger.Reserved, ResourceFootprint.Zero, _options)
                   && _supervisor.IsGrantedProcessServing(endpoint);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Cannot confirm capacity for concurrent inference ({ErrorType}). Using serialized admission.", exception.GetType().Name);
            return false;
        }
    }

    internal LlamaServerLeaseAcquisition Acquire(string modelName) =>
        _supervisor.TryAcquireInferenceLease(modelName, ModelRole.Chat);
}
