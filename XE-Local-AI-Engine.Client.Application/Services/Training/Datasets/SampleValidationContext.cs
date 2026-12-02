namespace XE_Local_AI_Engine.Client.Services.Training.Datasets;

using System.Text.Json;
using Microsoft.Extensions.AI;
using XE_Local_AI_Engine.Client.Persistence.Entities;

/// <summary>What the pipeline needs beyond the raw completion: the definition it was generated from, and the models to reach.</summary>
public sealed class SampleValidationContext
{
    public required DatasetDefinitionBodyV1 Definition { get; init; }

    public required string Kind { get; init; }

    public required TrainingSampleLabel RequestedLabel { get; init; }

    public required JsonElement RecordSchema { get; init; }

    public required IChatClient? CriticChatClient { get; init; }

    /// <summary>The run's teacher client, for the answer turn that reads a tool sample's stored result.</summary>
    public required IChatClient TeacherChatClient { get; init; }

    /// <summary>
    ///     The sample's own seed, reused unchanged for its answer turn: seed + 1 is the next sample's seed, and turns -2
    ///     into the runtime's random sentinel.
    /// </summary>
    public required string? Seed { get; init; }

    /// <summary>
    ///     Keys the fence around a tool result the answer turn and the critic read: <c>DeriveSeed(datasetId)</c>, so a
    ///     seeded turn sees the same bytes on every run.
    /// </summary>
    public required string FenceSeed { get; init; }

    /// <summary>"label|normalized user turn" keys this generation already accepted; the caller owns one set per run.</summary>
    public ISet<string> AcceptedUserMessages { get; init; } = new HashSet<string>(StringComparer.Ordinal);
}
