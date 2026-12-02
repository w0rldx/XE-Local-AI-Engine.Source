namespace XE_Local_AI_Engine.Client.Services.Vllm.Serving;

using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Providers.OpenAICompat;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;

/// <summary>
///     The external provider's view of the managed vLLM server (ADR 0025): the coordinator's lease and socket, with a start
///     failure surfaced as <see cref="ExternalProviderModelUnavailableException" /> because the transport cannot see vLLM types.
/// </summary>
public sealed class VllmManagedExternalEndpoint : IManagedExternalEndpoint
{
    private readonly VllmServerCoordinator _coordinator;

    public VllmManagedExternalEndpoint(VllmServerCoordinator coordinator)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        _coordinator = coordinator;
    }

    /// <inheritdoc />
    /// <exception cref="ManagedModelBusyException">The server starts or serves another model for a lease holder.</exception>
    /// <exception cref="ExternalProviderModelUnavailableException">The start failed or was refused; the message is the coordinator's user-safe one.</exception>
    public async ValueTask<IManagedExternalLease> AcquireAsync(string wireId, CancellationToken ct)
    {
        try
        {
            return await _coordinator.AcquireAsync(wireId, ct);
        }
        catch (VllmServerStartException exception)
        {
            throw new ExternalProviderModelUnavailableException(exception.Message, exception);
        }
    }

    /// <inheritdoc />
    public ValueTask<Stream> ConnectAsync(long generation, CancellationToken ct) =>
        _coordinator.ConnectAsync(generation, ct);
}
