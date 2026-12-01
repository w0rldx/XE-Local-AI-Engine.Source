namespace XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>The facet that registers a runtime: every other facet with the same runtime id needs exactly one of these.</summary>
public interface IInferenceRuntime : IRuntimeFacet
{
    /// <summary>The fixed facts about the runtime that routing, capacity and the models surface read.</summary>
    RuntimeDescriptor Descriptor { get; }
}
