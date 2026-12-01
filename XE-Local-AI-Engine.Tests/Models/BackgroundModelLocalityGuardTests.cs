namespace XE_Local_AI_Engine.Tests.Models;

using NSubstitute;
using XE_Local_AI_Engine.Client.Services.ExternalProviders;
using XE_Local_AI_Engine.Client.Services.Models;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     The shared node-locality gate of the background model steps: only an <c>rt:llamacpp/</c> id the trust resolver
///     calls Local runs; anything else is skipped with one line naming the model and the setting.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class BackgroundModelLocalityGuardTests
{
    [Test]
    [Arguments("gpt-5-codex", ModelTrustLocality.Cloud)]
    [Arguments("ext:unknown/model", ModelTrustLocality.Unresolved)]
    [Arguments("ext:lan-box/llama", ModelTrustLocality.Local)]
    [Arguments("rt:vllm/qwen3:8b", ModelTrustLocality.Local)]
    public async Task AllowAsync_NonLocalModel_RefusesAndWarnsWithModelAndSetting(string modelName, ModelTrustLocality locality)
    {
        var trust = Substitute.For<IModelTrustResolver>();
        trust.ResolveAsync(modelName, Arg.Any<CancellationToken>()).Returns(locality);
        trust.Classify(modelName).Returns(locality);
        var logger = new RecordingLogger<BackgroundModelLocalityGuardTests>();

        var allowed = await BackgroundModelLocalityGuard.AllowAsync(modelName, "MemoryExtractionModelName", trust, logger, CancellationToken.None);

        AssertEx.False(allowed);
        AssertEx.Contains(logger.AllText, "Skipped a background step");
        AssertEx.Contains(logger.AllText, modelName);
        AssertEx.Contains(logger.AllText, "MemoryExtractionModelName");
        AssertEx.Contains(logger.AllText, "is not node-local", message: "refused for its locality, not as a stale id.");
    }

    [Test]
    public async Task AllowAsync_StaleBareName_RefusesInTheSharedStaleWordsWithoutResolvingLocality()
    {
        var trust = Substitute.For<IModelTrustResolver>();
        trust.Classify("qwen3:8b").Returns(ModelTrustLocality.Local);
        var logger = new RecordingLogger<BackgroundModelLocalityGuardTests>();

        var allowed = await BackgroundModelLocalityGuard.AllowAsync("qwen3:8b", "PlaybookEvalModelName", trust, logger, CancellationToken.None);

        AssertEx.False(allowed);
        AssertEx.Contains(logger.AllText, "'qwen3:8b' is not a model id this node can route. Re-select the model for node setting PlaybookEvalModelName.");
        _ = await trust.DidNotReceive().ResolveAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task AllowAsync_NodeLocalModel_AllowsWithoutWarning()
    {
        var trust = Substitute.For<IModelTrustResolver>();
        trust.ResolveAsync("rt:llamacpp/qwen3:8b", Arg.Any<CancellationToken>()).Returns(ModelTrustLocality.Local);
        var logger = new RecordingLogger<BackgroundModelLocalityGuardTests>();

        var allowed = await BackgroundModelLocalityGuard.AllowAsync("rt:llamacpp/qwen3:8b", "PlaybookEvalModelName", trust, logger, CancellationToken.None);

        AssertEx.True(allowed);
        AssertEx.Equal(string.Empty, logger.AllText);
    }
}
