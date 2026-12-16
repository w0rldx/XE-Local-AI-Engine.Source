namespace XE_Local_AI_Engine.Client.Services.Development;

using System.ComponentModel.DataAnnotations;

public sealed class DevelopmentOptions
{
    public const string Section = "Development";
    internal const int MaximumArtifactBytes = 256 * 1024 * 1024;

    public bool Enabled { get; set; } = true;

    [Range(1, MaximumArtifactBytes)]
    public int MaxArtifactBytes { get; init; } = 16 * 1024 * 1024;

    [Range(1, 24 * 60 * 60)]
    public int MaxAttemptDurationSeconds { get; set; } = 30 * 60;

    [Range(1, 1024)]
    public int MaxToolCalls { get; set; } = 64;

    [Range(1, 10_000)]
    public int MaxChangedFiles { get; init; } = 256;

    [Range(1, 16 * 1024 * 1024)]
    public int MaxFileWriteBytes { get; init; } = 1024 * 1024;

    [Range(1, 64 * 1024 * 1024)]
    public int MaxPatchBytes { get; init; } = 8 * 1024 * 1024;

    [Range(1, 16 * 1024 * 1024)]
    public int MaxCommandOutputBytes { get; init; } = 256 * 1024;

    [Range(1, 1_000_000)]
    public int MaxOutputTokens { get; set; } = 32_768;

    [Range(1, 1024)]
    public int LiveChannelCapacity { get; init; } = 64;

    [Range(1, 16_384)]
    public int MaxLiveTextCharacters { get; init; } = 4096;

    [Range(2, 100)]
    public int RepeatedToolWarningThreshold { get; init; } = 3;

    [Range(2, 100)]
    public int RepeatedCommandFailureWarningThreshold { get; init; } = 3;

    [Range(1, 24 * 60 * 60)]
    public int NoProgressWarningSeconds { get; init; } = 120;

    [Range(1, 100)]
    public int SubjectOscillationWarningThreshold { get; init; } = 1;

    [Range(1, 99)]
    public int ApproachingLimitPercent { get; init; } = 80;

    [Range(1, 99)]
    public int ContextHeadroomWarningPercent { get; init; } = 20;

    [Range(2, 100)]
    public int RepeatedReviewFindingWarningThreshold { get; init; } = 2;

    [Range(1, 100)]
    public int PlanningWithoutProgressWarningThreshold { get; init; } = 3;

    /// <summary>
    ///     The wall-clock budget for one of the engine's own fixed helper commands inside the sandbox — directory
    ///     listing, text search, patch check and apply, diff export, and the workspace-invariant probes that run after
    ///     every catalog command.
    /// </summary>
    /// <remarks>
    ///     Build and test budgets do not come from here: those are per-command values carried by the project's command
    ///     profile, because a restore, a full test run and a <c>grep</c> have nothing in common. Sharing
    ///     <see cref="MaxAttemptDurationSeconds" /> instead lets any single command consume the whole attempt budget.
    /// </remarks>
    [Range(1, 86400)]
    public int ToolCommandTimeoutSeconds { get; init; } = 300;

    /// <summary>
    ///     The wall-clock budget for one step of a template materialization (clone, init, add, commit).
    /// </summary>
    /// <remarks>
    ///     Its own budget rather than <see cref="MaxAttemptDurationSeconds" />: this runs on the host at project
    ///     creation with an operator waiting on an HTTP response, not inside an attempt, and a large template's
    ///     shallow clone is the step that dominates it.
    /// </remarks>
    [Range(1, 86400)]
    public int TemplateMaterializationTimeoutSeconds { get; init; } = 600;
}
