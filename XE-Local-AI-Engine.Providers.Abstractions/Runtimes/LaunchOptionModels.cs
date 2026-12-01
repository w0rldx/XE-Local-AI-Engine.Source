namespace XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>The options a runtime accepts per model, in form order; the options form is rendered from it.</summary>
public sealed class LaunchOptionSchema
{
    public required IReadOnlyList<LaunchOptionField> Fields { get; init; }
}

/// <summary>One typed option: its key, kind and bounds. The form labels it by key, so the key is stable.</summary>
public sealed class LaunchOptionField
{
    public required string Key { get; init; }

    public required LaunchOptionKind Kind { get; init; }

    /// <summary>True when the option may be left automatic (no value), letting the runtime decide.</summary>
    public required bool Nullable { get; init; }

    /// <summary>The smallest value of a numeric option; the runtime may narrow it per model when it validates.</summary>
    public double? Minimum { get; init; }

    /// <summary>The largest value of a numeric option; the runtime may narrow it per model when it validates.</summary>
    public double? Maximum { get; init; }

    /// <summary>The allowed values of an <see cref="LaunchOptionKind.Enum" /> or <see cref="LaunchOptionKind.EnumSet" /> option; empty otherwise.</summary>
    public required IReadOnlyList<string> Choices { get; init; }
}

/// <summary>The value kind of a launch option.</summary>
public enum LaunchOptionKind
{
    WholeNumber = 0,
    DecimalNumber = 1,

    /// <summary>One of the field's choices.</summary>
    Enum = 2,

    /// <summary>Any subset of the field's choices.</summary>
    EnumSet = 3,
    Boolean = 4
}

/// <summary>A model's option values by key; a key that is absent, or holds an empty value, is automatic.</summary>
public sealed class LaunchOptionValues
{
    public required IReadOnlyDictionary<string, LaunchOptionValue> Values { get; init; }

    /// <summary>False when the operator may not change this model's options, such as a curated model; ignored by a set.</summary>
    public bool Editable { get; init; } = true;

    /// <summary>Notes the form shows beside the options, such as a tuned profile that a change would make stale; ignored by a set.</summary>
    public IReadOnlyList<LaunchOptionMessage> Notices { get; init; } = [];
}

/// <summary>One option's value: the member matching the field's kind is set; none set means automatic.</summary>
public sealed class LaunchOptionValue
{
    public long? WholeNumber { get; init; }

    public double? DecimalNumber { get; init; }

    /// <summary>The chosen value of an <see cref="LaunchOptionKind.Enum" /> option.</summary>
    public string? Choice { get; init; }

    /// <summary>The chosen values of an <see cref="LaunchOptionKind.EnumSet" /> option.</summary>
    public IReadOnlyList<string>? Choices { get; init; }

    public bool? Boolean { get; init; }
}

/// <summary>A set's outcome: the values were stored only when <see cref="Errors" /> is empty.</summary>
public sealed class LaunchOptionValidation
{
    public required IReadOnlyList<LaunchOptionMessage> Errors { get; init; }

    /// <summary>Consequences of a stored change the operator should see, such as a cleared verification.</summary>
    public required IReadOnlyList<LaunchOptionMessage> Warnings { get; init; }
}

/// <summary>A user-safe message about one option, or about the whole set when <see cref="Key" /> is null.</summary>
public sealed class LaunchOptionMessage
{
    public string? Key { get; init; }

    public required string Message { get; init; }
}
