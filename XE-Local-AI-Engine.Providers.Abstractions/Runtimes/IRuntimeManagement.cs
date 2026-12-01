namespace XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>The optional management facet of a runtime the node installs and removes itself, and whose single server it stops.</summary>
/// <remarks>A runtime without it keeps its own administration surfaces; the runtimes API refuses these actions for it.</remarks>
public interface IRuntimeManagement : IRuntimeFacet
{
    /// <summary>Starts installing, updating or repairing the runtime; progress is read through <see cref="IRuntimeSetup" />.</summary>
    Task<RuntimeActionResult> InstallAsync(CancellationToken ct);

    /// <summary>Starts removing the runtime; downloaded models are kept.</summary>
    Task<RuntimeActionResult> RemoveAsync(CancellationToken ct);

    /// <summary>Cancels the install or removal in flight.</summary>
    Task<RuntimeActionResult> CancelAsync(CancellationToken ct);

    /// <summary>Stops the runtime's server; with leases held it refuses with <see cref="RuntimeActionOutcome.Busy" /> unless <paramref name="force" />.</summary>
    Task<RuntimeActionResult> StopAsync(bool force, CancellationToken ct);
}
