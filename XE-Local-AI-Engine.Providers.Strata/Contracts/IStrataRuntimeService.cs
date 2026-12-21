namespace XE_Local_AI_Engine.Providers.Strata.Contracts;

using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

public interface IStrataRuntimeService : IRuntimeVersions
{
    event EventHandler? StateChanged;
    bool IsBusy { get; }
    Task<RuntimeSetupStatus> GetStatusAsync(RuntimeServerStatus? server, CancellationToken ct);
    Task<RuntimeActionResult> InstallAsync(CancellationToken ct);
    Task<RuntimeActionResult> CancelAsync(CancellationToken ct);
    Task<RuntimeActionResult> RemoveAsync(CancellationToken ct);

    /// <summary>Holds the selected components against replacement for one preparation or server lifetime.</summary>
    Task<StrataRuntimeLease> AcquireAsync(CancellationToken ct);

    /// <summary>The writer can revoke a profile while it is leased. Check on warm turns and during long operations.</summary>
    Task<string?> GetEnvironmentAsync(CancellationToken ct);

    bool IsAuthorized(string profileId);
}
