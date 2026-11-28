namespace XE_Local_AI_Engine.Providers.Abstractions.External;

/// <summary>
///     Declared default sampling for one external model, applied only where the turn left a value unset.
/// </summary>
/// <remarks>
///     A server that receives no sampling falls back to its own defaults (vLLM: temperature 1.0), which suits few
///     models. Every member is optional; an absent one sends nothing of its own.
/// </remarks>
public sealed record ExternalProviderSamplingDefaults
{
    /// <summary>Default temperature, 0 to 2.</summary>
    public float? Temperature { get; init; }

    /// <summary>Default nucleus-sampling mass, above 0 and at most 1.</summary>
    public float? TopP { get; init; }

    /// <summary>Default top-k, at least 1; sent as the raw <c>top_k</c> body field.</summary>
    public int? TopK { get; init; }

    /// <summary>Default presence penalty, -2 to 2.</summary>
    public float? PresencePenalty { get; init; }
}
