namespace XE_Local_AI_Engine.Client.Services.Swarms;

using System.Globalization;
using System.Text.Json.Serialization;

public sealed class SwarmRoundPlan
{
    public required IReadOnlyList<SwarmRole> Roles { get; init; }
}

public sealed class SwarmRole
{
    public bool CheckFacts { get; init; }
    public bool RequireReferences { get; init; }
    public required Guid ParticipantId { get; init; }
    public required string Instruction { get; init; }
    public IReadOnlyList<Guid> From { get; init; } = [];
    public IReadOnlyList<Guid> Previous { get; init; } = [];
    public bool Independent { get; init; }
    public string Compaction { get; set; } = "Auto";
    public IReadOnlyList<Guid> Sources { get; init; } = [];
    public IReadOnlyList<Guid> Facts { get; init; } = [];
}

public sealed class SwarmRunLimits
{
    public required string Mode { get; init; }
    public string? Rounds { get; init; }
    public string? Tasks { get; init; }
    public string? Attempts { get; init; }
    public string? Seconds { get; init; }
    public string? ReviewEvery { get; init; }
    public bool PauseOnWarning { get; init; }
}

public sealed class SwarmSession
{
    public IReadOnlyList<SwarmFact> Facts { get; set; } = [];
    public IReadOnlyList<SwarmSource> Sources { get; set; } = [];

    [JsonIgnore]
    public long Round { get; set; } = 1;

    [JsonPropertyName("round")]
    public string RoundText
    {
        get => Round.ToString(CultureInfo.InvariantCulture);
        init => Round = long.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture);
    }

    [JsonIgnore]
    public long Tasks { get; set; }

    [JsonPropertyName("tasks")]
    public string TasksText
    {
        get => Tasks.ToString(CultureInfo.InvariantCulture);
        init => Tasks = long.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture);
    }

    [JsonIgnore]
    public long Attempts { get; set; }

    [JsonPropertyName("attempts")]
    public string AttemptsText
    {
        get => Attempts.ToString(CultureInfo.InvariantCulture);
        init => Attempts = long.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture);
    }

    public long? StartedAtUtc { get; set; }
    public required SwarmRoundPlan Plan { get; set; }
    public SwarmRunLimits? Limits { get; set; }
    public string? Consent { get; set; }
    public IReadOnlyList<SwarmTask> Recent { get; set; } = [];
    public IReadOnlyList<SwarmRunWarning> Warnings { get; set; } = [];
}

public sealed class SwarmRunWarning
{
    public string? Evidence { get; init; }
    public required Guid ParticipantId { get; init; }
    public required string Reason { get; init; }
    public required Guid RevisionId { get; init; }
    public Guid? PreviousRevisionId { get; init; }
}

public sealed class SwarmAccess
{
    public IReadOnlyList<Guid>? Audience { get; init; }
    public IReadOnlyList<Guid> HistoryGenerations { get; init; } = [];
    public IReadOnlyList<Guid> Grants { get; init; } = [];
    public IReadOnlyList<Guid> Authors { get; init; } = [];
    public IReadOnlyList<Guid> Subscriptions { get; init; } = [];
    public IReadOnlyList<Guid> Files { get; init; } = [];
    public IReadOnlyList<Guid> Sources { get; init; } = [];
    public IReadOnlyList<Guid> Facts { get; init; } = [];
}

public sealed class SwarmRoundDetail
{
    public required IReadOnlyDictionary<Guid, string> Labels { get; init; }
    public required string Round { get; init; }
    public required SwarmRoundPlan Plan { get; init; }
    public SwarmRoundBudget? Budget { get; init; }
    public required IReadOnlyList<SwarmTask> Tasks { get; init; }
    public required IReadOnlyList<Guid> RestrictedRevisions { get; init; }
    public required IReadOnlyList<SwarmRunWarning> Warnings { get; init; }
}
