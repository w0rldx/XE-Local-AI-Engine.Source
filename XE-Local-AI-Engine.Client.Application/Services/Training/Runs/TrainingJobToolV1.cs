namespace XE_Local_AI_Engine.Client.Services.Training.Runs;

/// <summary>One tool as <c>train.py</c> receives it in <see cref="TrainingJobConfigV1.Tools" />.</summary>
public sealed class TrainingJobToolV1
{
    public required string Name { get; init; }

    public required string? Description { get; init; }

    /// <summary>The stored JSON Schema text, or null when the tool declared none.</summary>
    public required string? ParameterSchema { get; init; }
}
