namespace XE_Local_AI_Engine.Tests.Providers.HuggingFace;

using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>The soft publisher list both the GGUF lane and custom vLLM models badge with.</summary>
[Category(TestCategories.Unit)]
public sealed class GgufPublisherTrustTests
{
    [Test]
    [Arguments("RedHatAI/Qwen3-4B-quantized.w4a16")]
    [Arguments("nvidia/Some-Model-NVFP4")]
    [Arguments("neuralmagic/Some-Model-FP8")]
    [Arguments("ibm-granite/granite-3.3-2b-instruct")]
    [Arguments("REDHATAI/Model")]
    [Arguments("unsloth/Qwen3-8B-GGUF")]
    public void KnownPublishers_AreTrusted(string repoId) =>
        AssertEx.True(GgufPublisherTrust.IsTrustedPublisher(repoId), repoId);

    [Test]
    [Arguments("openai/gpt-oss-20b")]
    [Arguments("someone/RedHatAI-copy")]
    [Arguments("nvidia-fan/Model")]
    [Arguments("")]
    [Arguments(null)]
    public void OtherPublishers_AreNot(string? repoId) =>
        AssertEx.False(GgufPublisherTrust.IsTrustedPublisher(repoId), repoId);
}
