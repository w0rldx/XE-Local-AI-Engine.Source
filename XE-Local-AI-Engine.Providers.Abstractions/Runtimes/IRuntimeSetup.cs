namespace XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>The setup facet of a runtime: whether it is installed and usable on this node, what it needs, and its server's state.</summary>
public interface IRuntimeSetup : IRuntimeFacet
{
    /// <summary>The runtime's setup status now; reading it never installs, repairs or starts anything.</summary>
    Task<RuntimeSetupStatus> GetStatusAsync(CancellationToken ct);
}
