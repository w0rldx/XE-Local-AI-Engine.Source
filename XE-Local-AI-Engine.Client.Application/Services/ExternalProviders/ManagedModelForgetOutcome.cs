namespace XE_Local_AI_Engine.Client.Services.ExternalProviders;

/// <summary>How forgetting a deleted engine-managed model ended; only <see cref="Failed" /> keeps its delete pending for a retry.</summary>
public enum ManagedModelForgetOutcome
{
    /// <summary>Its provider-map row, allow-list entry and node default are gone, or were never there.</summary>
    Completed = 0,

    /// <summary>A stored connection holds the reserved id, so the ids are the operator's and nothing was changed.</summary>
    NotOurs = 1,

    /// <summary>The connection store could not be read, or the map removal or the settings write failed.</summary>
    Failed = 2
}
