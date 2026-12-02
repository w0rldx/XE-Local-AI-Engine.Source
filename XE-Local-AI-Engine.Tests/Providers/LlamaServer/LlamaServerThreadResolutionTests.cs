namespace XE_Local_AI_Engine.Tests.Providers.LlamaServer;

using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Providers.LlamaServer.Options;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     <see cref="LlamaServerThreadResolution" />, the one thread resolution, and what it puts on a real spawn's argument
///     vector: a per-model value applies on every build, an unset one falls back exactly as before per-model options.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class LlamaServerThreadResolutionTests
{
    private static readonly LlamaServerLaunchPolicyOptions NodeCounts = new()
    {
        CpuThreadCount = 6,
        CpuThreadsBatchCount = 8
    };

    [Test]
    public void Resolve_CpuPolicyOn_PerModelBeatsNodeOptionBeatsHeuristic_PerValue()
    {
        var perModel = LlamaServerThreadResolution.Resolve(GpuVariant.Cpu, NodeCounts, threads: 2, threadsBatch: null);
        var heuristic = LlamaServerThreadResolution.Resolve(GpuVariant.Cpu, new LlamaServerLaunchPolicyOptions(), threads: 2, threadsBatch: null);

        AssertEx.Equal(2, perModel.Threads);
        AssertEx.Equal(8, perModel.ThreadsBatch);
        AssertEx.Equal(2, heuristic.Threads);
        AssertEx.True(heuristic.ThreadsBatch is >= 1, "An unset value on a CPU build with the policy on takes the heuristic.");
    }

    [Test]
    public void Resolve_CpuPolicyOff_EmitsASetValue_AndNothingForAnUnsetOne()
    {
        var options = new LlamaServerLaunchPolicyOptions
        {
            EnableCpuThreadPolicy = false,
            CpuThreadCount = 6
        };

        var resolved = LlamaServerThreadResolution.Resolve(GpuVariant.Cpu, options, threads: null, threadsBatch: 3);

        AssertEx.Null(resolved.Threads);
        AssertEx.Equal(3, resolved.ThreadsBatch);
    }

    [Test]
    [Arguments(GpuVariant.Cuda)]
    [Arguments(GpuVariant.Vulkan)]
    public void Resolve_GpuBuild_EmitsOnlyPerModelValues_NeverTheNodeOptions(GpuVariant variant)
    {
        var set = LlamaServerThreadResolution.Resolve(variant, NodeCounts, threads: 4, threadsBatch: null);
        var unset = LlamaServerThreadResolution.Resolve(variant, NodeCounts, threads: null, threadsBatch: null);

        AssertEx.Equal(4, set.Threads);
        AssertEx.Null(set.ThreadsBatch);
        AssertEx.Null(unset.Threads);
        AssertEx.Null(unset.ThreadsBatch);
    }

    [Test]
    public async Task Spawn_CpuBuildWithThePolicyOn_EmitsThePerModelPair_AndTheProjectionReadsItBack()
    {
        var spec = await SpawnAsync(GpuVariant.Cpu, ResolvedLaunchArguments.Explore().WithCpuThreads(2, 3));

        AssertEx.Equal("2", ValueOf(spec.Arguments, "-t"));
        AssertEx.Equal("3", ValueOf(spec.Arguments, "-tb"));
        var projection = AssertEx.NotNull(LlamaServerLaunchProjection.FromArgumentsOrNull(spec.Arguments));
        AssertEx.Equal(2, projection.Threads);
        AssertEx.Equal(3, projection.ThreadsBatch);
    }

    /// <summary>Q-I: before per-model options, <c>LlamaServerLaunchProjection.From</c> dropped every thread count on a GPU build.</summary>
    [Test]
    public async Task Spawn_GpuBuild_APerModelValueReachesTheArgv_InExploreAndInAFrozenReplay()
    {
        var explore = await SpawnAsync(GpuVariant.Cuda, ResolvedLaunchArguments.Explore().WithCpuThreads(4, null));
        var replay = await SpawnAsync(GpuVariant.Cuda,
            ResolvedLaunchArguments.Replay(ctxSize: 8192, nGpuLayers: 24, kvTypeK: "q8_0", kvTypeV: "q8_0", flashAttn: true).WithCpuThreads(4, null));

        AssertEx.Equal("4", ValueOf(explore.Arguments, "-t"));
        AssertEx.False(explore.Arguments.Contains("-tb"), "An unset threads-batch emits nothing on a GPU build.");
        AssertEx.Equal("4", ValueOf(replay.Arguments, "-t"));
        AssertEx.Equal("24", ValueOf(replay.Arguments, "--n-gpu-layers"));
        AssertEx.Equal("q8_0", ValueOf(replay.Arguments, "-ctk"));
    }

    [Test]
    public async Task Spawn_GpuBuildWithoutAPerModelValue_LaunchesExactlyAsAnUnstampedSpawn()
    {
        var frozen = ResolvedLaunchArguments.Replay(ctxSize: 8192, nGpuLayers: 24);

        var cleared = await SpawnAsync(GpuVariant.Cuda, frozen.WithCpuThreads(null, null));
        var untouched = await SpawnAsync(GpuVariant.Cuda, frozen);

        AssertEx.False(cleared.Arguments.Contains("-t"), "A GPU model without a value carries no thread flag.");
        AssertEx.Equal(LlamaServerLaunchProjection.FromArgumentsOrNull(untouched.Arguments), LlamaServerLaunchProjection.FromArgumentsOrNull(cleared.Arguments));
    }

    private static async Task<LlamaServerLaunchSpec> SpawnAsync(GpuVariant variant, ResolvedLaunchArguments resolved)
    {
        var launcher = new FakeProcessLauncher();
        await using var supervisor = SupervisorFactory.Create(launcher,
            variantSelector: new FakeVariantSelector(variant),
            profileResolver: new FakeInferenceProfileResolver(resolved),
            launchPolicyOptions: NodeCounts);

        await supervisor.EnsureRunningAsync("llama3", ModelRole.Chat, CancellationToken.None);

        AssertEx.True(launcher.Launches.TryDequeue(out var spec));
        return spec!;
    }

    private static string ValueOf(IReadOnlyList<string> arguments, string flag)
    {
        var index = arguments.ToList().IndexOf(flag);
        AssertEx.True(index >= 0 && index + 1 < arguments.Count, $"Expected {flag} with a value.");
        return arguments[index + 1];
    }
}
