namespace XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>The launch-options facet of a runtime: typed, ranged per-model options validated server-side, never free-form flags.</summary>
public interface IRuntimeLaunchOptions : IRuntimeFacet
{
    /// <summary>The options the runtime accepts: the one schema authority, not repeated on the descriptor.</summary>
    LaunchOptionSchema Schema { get; }

    /// <summary>The model's option values now, with whether the operator may change them.</summary>
    Task<LaunchOptionValues> GetAsync(string artifactKey, CancellationToken ct);

    /// <summary>Validates and stores the model's whole option set; unknown keys and out-of-range values are refused and store nothing.</summary>
    Task<LaunchOptionValidation> SetAsync(string artifactKey, LaunchOptionValues values, CancellationToken ct);

    /// <summary>Returns every option of the model to automatic.</summary>
    Task ResetAsync(string artifactKey, CancellationToken ct);
}
