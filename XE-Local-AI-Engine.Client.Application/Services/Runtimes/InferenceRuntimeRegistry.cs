namespace XE_Local_AI_Engine.Client.Services.Runtimes;

using System.Diagnostics.CodeAnalysis;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>The node's inference runtimes, built once from every registered <see cref="IRuntimeFacet" /> and grouped by runtime id.</summary>
/// <remarks>
///     Construction fails on a facet whose runtime id breaks the grammar, on two facets of one runtime implementing the
///     same facet interface, and on a facet whose runtime has no <see cref="IInferenceRuntime" />. One instance that
///     implements several facets, or is registered once per facet interface, counts once.
/// </remarks>
public sealed class InferenceRuntimeRegistry
{
    private readonly Dictionary<string, RuntimeHandle> _handles;

    public InferenceRuntimeRegistry(IEnumerable<IRuntimeFacet> facets)
    {
        ArgumentNullException.ThrowIfNull(facets);

        var facetsByRuntime = new Dictionary<string, Dictionary<Type, IRuntimeFacet>>(StringComparer.Ordinal);
        foreach (var facet in facets.Distinct<IRuntimeFacet>(ReferenceEqualityComparer.Instance))
        {
            var runtimeId = facet.RuntimeId;
            if (!RuntimeModelId.IsValidRuntimeId(runtimeId))
            {
                throw new InvalidOperationException(
                    $"Facet {facet.GetType().Name} names runtime id '{runtimeId}', which does not match {RuntimeModelId.RuntimeIdPattern}.");
            }

            if (!facetsByRuntime.TryGetValue(runtimeId, out var runtimeFacets))
            {
                runtimeFacets = [];
                facetsByRuntime.Add(runtimeId, runtimeFacets);
            }

            foreach (var facetType in facet.GetType().GetInterfaces().Where(IsFacetInterface))
            {
                if (runtimeFacets.TryGetValue(facetType, out var registered))
                {
                    throw new InvalidOperationException(
                        $"Runtime '{runtimeId}' registers two {facetType.Name} facets: {registered.GetType().Name} and {facet.GetType().Name}.");
                }

                runtimeFacets.Add(facetType, facet);
            }
        }

        _handles = new Dictionary<string, RuntimeHandle>(StringComparer.Ordinal);
        foreach (var (runtimeId, runtimeFacets) in facetsByRuntime)
        {
            if (!runtimeFacets.TryGetValue(typeof(IInferenceRuntime), out var runtime))
            {
                throw new InvalidOperationException(
                    $"Facet(s) {string.Join(", ", runtimeFacets.Values.Distinct().Select(static facet => facet.GetType().Name))} name runtime '{runtimeId}', which no {nameof(IInferenceRuntime)} registers.");
            }

            var descriptor = ((IInferenceRuntime)runtime).Descriptor;
            if (!string.Equals(descriptor.RuntimeId, runtimeId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Runtime '{runtimeId}' carries a descriptor for runtime '{descriptor.RuntimeId}'.");
            }

            _handles.Add(runtimeId, new RuntimeHandle(descriptor, runtimeFacets));
        }

        All = [.. _handles.Values.OrderBy(static handle => handle.RuntimeId, StringComparer.Ordinal)];
    }

    /// <summary>Every registered runtime, ordered by runtime id.</summary>
    public IReadOnlyList<RuntimeHandle> All { get; }

    /// <summary>The runtime registered under <paramref name="runtimeId" /> (compared ordinally), or <see langword="null" />.</summary>
    public RuntimeHandle? Find(string? runtimeId)
    {
        return runtimeId is not null && _handles.TryGetValue(runtimeId, out var handle) ? handle : null;
    }

    /// <summary>Resolves a routing id to its registered runtime and the artifact key that runtime knows the model by.</summary>
    /// <returns><see langword="false" /> for anything but a well-formed routing id on a registered runtime.</returns>
    public bool TryFindForModel(string? routingId,
        [NotNullWhen(true)] out RuntimeHandle? handle,
        [NotNullWhen(true)] out string? artifactKey)
    {
        handle = null;
        artifactKey = null;
        if (!RuntimeModelId.TryParse(routingId, out var runtimeId, out var key) || Find(runtimeId) is not { } found)
        {
            return false;
        }

        handle = found;
        artifactKey = key;
        return true;
    }

    private static bool IsFacetInterface(Type type)
    {
        return type != typeof(IRuntimeFacet) && type.IsAssignableTo(typeof(IRuntimeFacet));
    }
}
