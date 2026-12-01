namespace XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>One model's load-test state on this node.</summary>
public sealed class RuntimeVerificationStatus
{
    /// <summary>True when a passed load test is stored for exactly the launch the model would get now.</summary>
    public required bool Verified { get; init; }

    /// <summary>When the stored pass ran; set beside a false <see cref="Verified" /> when the launch changed since.</summary>
    public DateTimeOffset? VerifiedAtUtc { get; init; }

    /// <summary>True while a load test of the model runs.</summary>
    public required bool Running { get; init; }

    /// <summary>True when the stored pass proved the runtime enforces a reasoning token budget for the model.</summary>
    public required bool BudgetSupported { get; init; }

    /// <summary>Why the last load test did not pass, as user-safe text.</summary>
    public string? LastFailure { get; init; }
}
