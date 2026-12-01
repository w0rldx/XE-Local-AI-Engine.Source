namespace XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>One part of an inference runtime's contract; the runtime registry groups facets by <see cref="RuntimeId" />.</summary>
public interface IRuntimeFacet
{
    /// <summary>The id of the runtime this facet belongs to, matching <see cref="RuntimeModelId.RuntimeIdPattern" />.</summary>
    string RuntimeId { get; }
}
