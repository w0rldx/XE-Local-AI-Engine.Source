namespace XE_Local_AI_Engine.Tests.Integration;

using Microsoft.Extensions.DependencyInjection;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>The real host registers exactly the expected runtimes, and each one implements every mandatory facet.</summary>
/// <remarks>
///     Both lists are explicit and only grow by hand as runtimes and facets land, so a host that silently loses a
///     runtime, or an empty registry once runtimes are expected, fails here instead of at the first routed send.
/// </remarks>
[Category(TestCategories.Integration)]
public sealed class InferenceRuntimeCompletenessTests
{
    private static readonly string[] ExpectedRuntimeIds = [RuntimeIds.LlamaCpp, RuntimeIds.Vllm];

    // Management and direct inference are optional facets (vLLM-only management this round; direct inference is opt-in per runtime).
    private static readonly Type[] MandatoryFacets =
    [
        typeof(IInferenceRuntime), typeof(IRuntimeServing), typeof(IRuntimeSetup), typeof(IRuntimeArtifacts), typeof(IRuntimeFit),
        typeof(IRuntimeLaunchOptions), typeof(IRuntimeVerification)
    ];

    [ClassDataSource<TestServerWebAppFactory>(Shared = SharedType.PerClass)]
    public required TestServerWebAppFactory Factory { get; init; }

    [Test]
    public void Host_RegistersExactlyTheExpectedRuntimes()
    {
        var registry = BuildRegistry();

        AssertEx.Equal(string.Join(',', ExpectedRuntimeIds.Order(StringComparer.Ordinal)),
            string.Join(',', registry.All.Select(static handle => handle.RuntimeId)));
    }

    [Test]
    public void EveryRegisteredRuntime_ImplementsEveryMandatoryFacet()
    {
        var registry = BuildRegistry();

        var missing = registry.All
                              .SelectMany(static handle => MandatoryFacets.Where(facet => !handle.FacetTypes.Contains(facet))
                                                                          .Select(facet => $"{handle.RuntimeId}: {facet.Name}"))
                              .ToList();

        AssertEx.Empty(missing, "Runtimes missing a mandatory facet:" + Environment.NewLine + string.Join(Environment.NewLine, missing));
    }

    [Test]
    public void ShippingHost_ExposesVersionManagementForBothProviders_WithoutFixtureTrust()
    {
        var registry = BuildRegistry();
        var versions = registry.All.Where(static handle => handle.FacetTypes.Contains(typeof(IRuntimeVersions)))
                               .Select(static handle => handle.RuntimeId);
        AssertEx.Equal(string.Join(',', ExpectedRuntimeIds.Order(StringComparer.Ordinal)), string.Join(',', versions));
        AssertEx.False(Factory.Services.GetRequiredService<RuntimeProfileTrust>().CanImport);
    }

    private InferenceRuntimeRegistry BuildRegistry()
    {
        return new InferenceRuntimeRegistry(Factory.Services.GetServices<IRuntimeFacet>());
    }
}
