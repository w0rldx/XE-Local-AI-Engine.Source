namespace XE_Local_AI_Engine.Client.Services.Runtimes;

using System.Diagnostics.CodeAnalysis;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>One registered runtime: its descriptor and its facets, each keyed by the facet interface it implements.</summary>
public sealed class RuntimeHandle
{
    private readonly Dictionary<Type, IRuntimeFacet> _facets;

    internal RuntimeHandle(RuntimeDescriptor descriptor, Dictionary<Type, IRuntimeFacet> facets)
    {
        Descriptor = descriptor;
        _facets = facets;
    }

    /// <summary>The runtime id every facet of this runtime carries.</summary>
    public string RuntimeId => Descriptor.RuntimeId;

    /// <summary>The runtime's descriptor, from its <see cref="IInferenceRuntime" /> facet.</summary>
    public RuntimeDescriptor Descriptor { get; }

    /// <summary>The facet interfaces this runtime implements.</summary>
    public IReadOnlyCollection<Type> FacetTypes => _facets.Keys;

    /// <summary>The runtime's <typeparamref name="TFacet" /> facet.</summary>
    /// <exception cref="InvalidOperationException">The runtime does not implement <typeparamref name="TFacet" />.</exception>
    public TFacet Get<TFacet>()
        where TFacet : class, IRuntimeFacet
    {
        return _facets.TryGetValue(typeof(TFacet), out var facet)
            ? (TFacet)facet
            : throw new InvalidOperationException($"Runtime '{RuntimeId}' has no {typeof(TFacet).Name} facet.");
    }

    /// <summary>The runtime's optional <typeparamref name="TFacet" /> facet; <see langword="false" /> when the runtime does not implement it.</summary>
    public bool TryGet<TFacet>([NotNullWhen(true)] out TFacet? facet)
        where TFacet : class, IRuntimeFacet
    {
        facet = _facets.GetValueOrDefault(typeof(TFacet)) as TFacet;
        return facet is not null;
    }
}
