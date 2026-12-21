namespace XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>The fixed facts about one inference runtime, independent of any model it serves.</summary>
public sealed class RuntimeDescriptor
{
    /// <summary>The runtime id; equal to the owning facet's <see cref="IRuntimeFacet.RuntimeId" />.</summary>
    public required string RuntimeId { get; init; }

    /// <summary>The name the models surface shows for the runtime.</summary>
    public required string DisplayName { get; init; }

    /// <summary>The artifact formats the runtime serves; the search section of the runtime is labelled by them.</summary>
    public required IReadOnlyList<RuntimeArtifactFormat> Formats { get; init; }

    /// <summary>How the runtime's models count against the node's memory.</summary>
    public required RuntimeResidencyClass Residency { get; init; }

    /// <summary>True when a chat turn must hold a lease on the runtime's server for its whole duration.</summary>
    public required bool RequiresTurnLease { get; init; }

    /// <summary>Whether a model must pass the runtime's load test on this node before it is offered.</summary>
    public required RuntimeVerificationPolicy Verification { get; init; }
}

/// <summary>A model artifact format a runtime serves.</summary>
public enum RuntimeArtifactFormat
{
    /// <summary>A GGUF file.</summary>
    Gguf = 0,

    /// <summary>A Hugging Face safetensors snapshot.</summary>
    Safetensors = 1
}

/// <summary>How a runtime's loaded models count against the node's memory.</summary>
public enum RuntimeResidencyClass
{
    /// <summary>Each model's fit estimate draws on the shared capacity byte budget.</summary>
    FitEstimatedPool = 0,

    /// <summary>The runtime reserves a fixed footprint for itself, outside the per-model byte budget.</summary>
    FixedFootprintTenant = 1,
    ExclusiveDevice = 2
}

/// <summary>Whether a runtime's per-node load test gates offering a model.</summary>
public enum RuntimeVerificationPolicy
{
    /// <summary>A model is usable right after download; a passed load test only adds a badge.</summary>
    OptionalBadge = 0,

    /// <summary>A model is offered only after it passed the load test for its current launch on this node.</summary>
    RequiredBeforeOffer = 1
}
