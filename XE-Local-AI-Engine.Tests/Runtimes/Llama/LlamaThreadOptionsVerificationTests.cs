namespace XE_Local_AI_Engine.Tests.Runtimes.Llama;

using NSubstitute;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Options;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     The verified badge against the per-model thread options (Q-H, Q-I, R5): a value set after a pass clears it on every
///     build, while a node thread option the launch does not use keeps it.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class LlamaThreadOptionsVerificationTests
{
    private const string Model = LlamaLoadTestRig.Model;

    [Test]
    [Arguments(GpuVariant.Cpu, true)]
    [Arguments(GpuVariant.Cpu, false)]
    [Arguments(GpuVariant.Cuda, true)]
    public async Task SettingAThreadsValueAfterAPassedVerify_ClearsTheBadge(GpuVariant variant, bool cpuThreadPolicy)
    {
        var options = new MutableOptionsStore();
        var launchOptions = LlamaCppLaunchOptionsTesting.Create(options.Store);
        using var rig = new LlamaLoadTestRig(variant,
            LlamaLoadTestRig.RealResolver(launchOptions),
            new LlamaServerLaunchPolicyOptions
            {
                EnableCpuThreadPolicy = cpuThreadPolicy
            },
            launchOptions: launchOptions);
        await PassAsync(rig);

        options.Threads = 2;

        AssertEx.False(await rig.IsVerifiedAsync(), $"a per-model threads value changes the {variant} launch, so the pass no longer describes it.");
    }

    [Test]
    public async Task AGpuBuild_ANodeCpuThreadCountChange_KeepsTheBadge()
    {
        using var rig = new LlamaLoadTestRig(GpuVariant.Cuda,
            policyOptions: new LlamaServerLaunchPolicyOptions
            {
                CpuThreadCount = 4
            });
        await PassAsync(rig);

        AssertEx.True(await rig.IsVerifiedUnderAsync(new LlamaServerLaunchPolicyOptions
        {
            CpuThreadCount = 6
        }), "a GPU launch carries no node thread count, so changing it changes nothing the pass covered.");
    }

    [Test]
    public async Task ACpuBuildWithPerModelThreadsOnly_AShadowedNodeThreadCountKeepsTheBadge_AnUnshadowedBatchCountClearsIt()
    {
        var launchOptions = LlamaCppLaunchOptionsTesting.Create(LlamaCppLaunchOptionsTesting.StoreWith(threads: 2, threadsBatch: null));
        using var rig = new LlamaLoadTestRig(GpuVariant.Cpu,
            LlamaLoadTestRig.RealResolver(launchOptions),
            new LlamaServerLaunchPolicyOptions
            {
                CpuThreadCount = 4
            },
            launchOptions: launchOptions);
        await PassAsync(rig);
        var arguments = rig.Launcher.Launches.Single().Arguments.ToList();
        AssertEx.Equal("2", arguments[arguments.IndexOf("-t") + 1]);

        AssertEx.True(await rig.IsVerifiedUnderAsync(new LlamaServerLaunchPolicyOptions
        {
            CpuThreadCount = 6
        }), "the per-model -t shadows the node CpuThreadCount, so the launch is byte-identical.");
        AssertEx.False(await rig.IsVerifiedUnderAsync(new LlamaServerLaunchPolicyOptions
        {
            CpuThreadCount = 4,
            CpuThreadsBatchCount = 3
        }), "an unset per-model threads-batch leaves the node CpuThreadsBatchCount in the launch.");
    }

    private static async Task PassAsync(LlamaLoadTestRig rig)
    {
        var result = await rig.LoadTest.RunAsync(Model, ModelRole.Chat, CancellationToken.None);
        AssertEx.Equal(RuntimeActionOutcome.Completed, result.Outcome, result.Message);
        AssertEx.True(await rig.IsVerifiedAsync(), "the badge must read verified right after a pass.");
    }

    /// <summary>The operator's stored options for the model, editable between reads.</summary>
    private sealed class MutableOptionsStore
    {
        public MutableOptionsStore()
        {
            Store.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                 .Returns(call => Task.FromResult(Threads is null
                     ? null
                     : new ModelLaunchOptionsRecord
                     {
                         ModelName = call.ArgAt<string>(0),
                         Threads = Threads,
                         ThreadsBatch = null,
                         UpdatedAtUtc = 1
                     }));
        }

        public IModelLaunchOptionsStore Store { get; } = Substitute.For<IModelLaunchOptionsStore>();

        public int? Threads { get; set; }
    }
}
