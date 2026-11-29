namespace XE_Local_AI_Engine.Client.Services.ExternalProviders;

using XE_Local_AI_Engine.Providers.Abstractions.External;

/// <summary>
///     The models an engine-managed runtime serves right now, projected into the external registry beside the operator's
///     stored connections and never written to the operator store (ADR 0025).
/// </summary>
/// <remarks>
///     Read synchronously on every registry build and reconcile, so an implementation answers from state it already
///     holds and never probes. An empty list means nothing is offered; it is never a reason to delete stored data.
/// </remarks>
public interface IManagedExternalRegistrations
{
    /// <summary>The models offered now, each with its wire id, declared window, capabilities and request options.</summary>
    IReadOnlyList<ExternalProviderModelDescriptor> Current { get; }

    /// <summary>Whether the runtime can offer <paramref name="wireId" />, offered now or not: the ids whose routing a reconcile keeps while unoffered.</summary>
    bool OwnsWireId(string wireId);
}
