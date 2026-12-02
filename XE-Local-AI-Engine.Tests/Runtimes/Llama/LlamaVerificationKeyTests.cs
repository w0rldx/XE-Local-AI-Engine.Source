namespace XE_Local_AI_Engine.Tests.Runtimes.Llama;

using XE_Local_AI_Engine.Client.Services.Inference;
using XE_Local_AI_Engine.Client.Services.Runtimes.Llama;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>The one llama verification key: stable for equal inputs, and moved by every input it names.</summary>
[Category(TestCategories.Unit)]
public sealed class LlamaVerificationKeyTests
{
    private static readonly LlamaLaunchSnapshot Base = new()
    {
        ArtifactKey = "org/Model-GGUF:Q4_K_M",
        Role = ModelRole.Chat,
        Variant = GpuVariant.Cuda,
        ExecutablePath = "/runtime/llama-server",
        ExecutableSha256 = new string('a', 64),
        Resolved = ResolvedLaunchArguments.Explore(),
        ExploreKvCacheType = "q8_0",
        Fingerprint = new LaunchPolicyFingerprint
        {
            Version = 5,
            Value = "strong.validation"
        }
    };

    [Test]
    public void EqualSnapshots_HaveTheSameKey_AHexSha256()
    {
        var copy = new LlamaLaunchSnapshot
        {
            ArtifactKey = Base.ArtifactKey,
            Role = Base.Role,
            Variant = Base.Variant,
            ExecutablePath = Base.ExecutablePath,
            ExecutableSha256 = Base.ExecutableSha256,
            Resolved = ResolvedLaunchArguments.Explore(),
            ExploreKvCacheType = Base.ExploreKvCacheType,
            Fingerprint = Base.Fingerprint with
            {
            }
        };

        AssertEx.Equal(LlamaVerificationKey.Compute(Base), LlamaVerificationKey.Compute(copy));
        AssertEx.Equal(64, Base.Key.Length);
        AssertEx.True(Base.Key.All(Uri.IsHexDigit));
    }

    [Test]
    public void EveryNamedInput_MovesTheKey()
    {
        LlamaLaunchSnapshot[] changed =
        [
            With(role: ModelRole.Embedding),
            With(variant: GpuVariant.Vulkan),
            With(executableSha256: new string('b', 64)),
            With(fingerprint: Base.Fingerprint with
            {
                Value = "strong.other"
            }),
            With(fingerprint: Base.Fingerprint with
            {
                Version = 6
            }),
            With(exploreKvCacheType: null),
            With(resolved: ResolvedLaunchArguments.Explore(contextTokensOverride: 4096)),
            With(resolved: ResolvedLaunchArguments.Replay(8192)),
            With(resolved: ResolvedLaunchArguments.Replay(8192, nGpuLayers: 32)),
            With(resolved: ResolvedLaunchArguments.Replay(8192, tensorSplit: "1,1")),
            With(resolved: ResolvedLaunchArguments.Replay(8192, overrideTensor: "exps=CPU")),
            With(resolved: ResolvedLaunchArguments.Replay(8192, kvTypeK: "q8_0", kvTypeV: "q8_0", flashAttn: true)),
            With(resolved: ResolvedLaunchArguments.Replay(8192, flashAttn: true)),
            With(resolved: ResolvedLaunchArguments.Explore().WithCpuThreads(2, null)),
            With(resolved: ResolvedLaunchArguments.Explore().WithCpuThreads(null, 2))
        ];

        var keys = changed.Select(static snapshot => snapshot.Key).Prepend(Base.Key).ToArray();

        AssertEx.Equal(keys.Length, keys.Distinct(StringComparer.Ordinal).Count());
    }

    [Test]
    public void TheArtifactKeyItself_IsNotAKeyInput()
    {
        // The model's identity enters through the fingerprint, which hashes its content.
        AssertEx.Equal(Base.Key, With(artifactKey: "org/Other-GGUF:Q4_K_M").Key);
    }

    private static LlamaLaunchSnapshot With(string? artifactKey = null,
        ModelRole? role = null,
        GpuVariant? variant = null,
        string? executableSha256 = null,
        ResolvedLaunchArguments? resolved = null,
        LaunchPolicyFingerprint? fingerprint = null,
        string? exploreKvCacheType = "unchanged") =>
        new()
        {
            ArtifactKey = artifactKey ?? Base.ArtifactKey,
            Role = role ?? Base.Role,
            Variant = variant ?? Base.Variant,
            ExecutablePath = Base.ExecutablePath,
            ExecutableSha256 = executableSha256 ?? Base.ExecutableSha256,
            Resolved = resolved ?? Base.Resolved,
            ExploreKvCacheType = exploreKvCacheType == "unchanged" ? Base.ExploreKvCacheType : exploreKvCacheType,
            Fingerprint = fingerprint ?? Base.Fingerprint
        };
}
