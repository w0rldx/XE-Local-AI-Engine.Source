namespace XE_Local_AI_Engine.Providers.LlamaServer.Contracts;

/// <summary>
///     The last-computed llama.cpp runtime update snapshot, shared between the one-shot startup check
///     (<c>LlamaCppUpdateCheckService</c>) and the read-only runtime-status endpoint.
/// </summary>
/// <remarks>
///     It holds the installed tag, the recommended tag, the optional upstream-latest tag and whether a newer
///     recommended runtime is available, so the status endpoint answers "is there an update?" without re-hitting the
///     live catalog on every poll.
/// </remarks>
public sealed class LlamaCppUpdateSnapshot
{
    /// <summary>The currently-installed release tag, or <see langword="null" /> on a fresh node.</summary>
    public required string? InstalledTag { get; init; }

    /// <summary>The resolved recommended release tag, or <see langword="null" /> when unresolved.</summary>
    public required string? RecommendedTag { get; init; }

    /// <summary>The true upstream latest tag (developer mode), or <see langword="null" /> when not resolved.</summary>
    public required string? UpstreamLatestTag { get; init; }

    /// <summary><see langword="true" /> only when a newer recommended tag is resolvable AND it differs from the installed tag.</summary>
    public required bool UpdateAvailable { get; init; }

    /// <summary><see langword="true" /> when the live catalog was unreachable/rate-limited at the time of the snapshot.</summary>
    public required bool IsOffline { get; init; }

    /// <summary>When the snapshot was computed (UTC), or <see langword="null" /> before the first check.</summary>
    public required DateTimeOffset? CheckedAtUtc { get; init; }

    /// <summary>The empty pre-check snapshot: nothing resolved yet, no update advertised, not flagged offline.</summary>
    public DateTimeOffset? UpstreamObservedAtUtc { get; init; }

    public string? UpstreamWarning { get; init; }

    public LlamaCppUpdateSnapshot Refresh(string? installedTag, string recommendedTag, LlamaCppReleaseResult recommended,
        LlamaCppReleaseResult upstream, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(recommended);
        ArgumentNullException.ThrowIfNull(upstream);
        return new LlamaCppUpdateSnapshot
        {
            InstalledTag = installedTag,
            RecommendedTag = recommended.Tag ?? recommendedTag,
            UpstreamLatestTag = upstream.Tag ?? UpstreamLatestTag,
            UpstreamObservedAtUtc = upstream.Tag is null ? UpstreamObservedAtUtc : now,
            UpstreamWarning = upstream switch
            {
                { Tag: not null } => null,
                { IsRateLimited: true } => "GitHub rate limited the stable release check.",
                { IsOffline: true } => "The stable release check was offline.",
                _ => "The latest stable release could not be verified."
            },
            UpdateAvailable = LlamaCppRuntimeTag.IsUpdateAvailable(installedTag, recommended.Tag),
            IsOffline = recommended.IsOffline || recommended.IsRateLimited,
            CheckedAtUtc = now
        };
    }

    public static LlamaCppUpdateSnapshot Empty { get; } =
        new()
        {
            InstalledTag = null,
            RecommendedTag = null,
            UpstreamLatestTag = null,
            UpdateAvailable = false,
            IsOffline = false,
            CheckedAtUtc = null
        };
}
