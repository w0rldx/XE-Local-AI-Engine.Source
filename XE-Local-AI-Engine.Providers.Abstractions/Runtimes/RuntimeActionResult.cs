namespace XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>The outcome of an operator action on a runtime or one of its models; <see cref="Message" /> is user-safe and set for every refusal.</summary>
public sealed class RuntimeActionResult
{
    public required RuntimeActionOutcome Outcome { get; init; }

    public string? Message { get; init; }
}

/// <summary>The result class of a runtime action; every outcome but <see cref="Completed" /> and <see cref="Started" /> is a refusal.</summary>
public enum RuntimeActionOutcome
{
    Completed = 0,

    /// <summary>The action runs detached; its progress is read from the runtime's status.</summary>
    Started = 1,

    /// <summary>The platform or GPU can never run the runtime or the model.</summary>
    Unsupported = 2,

    /// <summary>Another action, a running turn or another host holds what the action needs; a busy server stop is confirmed with force.</summary>
    Busy = 3,
    InsufficientDisk = 4,
    MissingPrerequisites = 5,
    Failed = 6,

    /// <summary>The request cannot go ahead as submitted, such as an add that no longer matches its inspection.</summary>
    Refused = 7,

    /// <summary>The artifact key names no model of the runtime now.</summary>
    NotFound = 8
}
