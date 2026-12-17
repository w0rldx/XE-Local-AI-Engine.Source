namespace XE_Local_AI_Engine.Tests.ExternalProviders;

using XE_Local_AI_Engine.AI.Agent.Invocation.Orchestration;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.OpenAICompat;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     The two keys the external request options read off a turn — <c>think</c> and the thinking-budget marker — and the
///     agent-side spellings they must match.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class ExternalThinkingMarkerTests
{
    private const string ExternalModel = "ext:local-box/qwen3";

    [Test]
    public void TheBudgetMarkerKeyIsSpelledIdenticallyOnBothSides()
    {
        AssertEx.Equal(ExternalProviderConstants.ReasoningBudgetMarkerKey, ChatMarkerKeys.ReasoningBudgetMarkerKey);
    }

    [Test]
    public void TheAgentSideWritesTheThinkValueAndBudgetUnderTheKeysTheProviderReads()
    {
        var properties = ParticipantReasoningOptions.Build("high", supportsThinking: true, modelId: ExternalModel);

        AssertEx.True(properties.TryGetValue<string>(ExternalProviderConstants.ThinkKey, out var think), "a thinking turn carries a think value.");
        AssertEx.Equal("high", think);
        AssertEx.True(properties.TryGetValue<int>(ExternalProviderConstants.ReasoningBudgetMarkerKey, out var budget) && budget > 0,
            "a thinking turn carries a positive budget marker.");
    }

    [Test]
    public void TheAgentSideWritesThinkFalseForEffortNone()
    {
        var properties = ParticipantReasoningOptions.Build("none", supportsThinking: true, modelId: ExternalModel);

        AssertEx.True(properties.TryGetValue<bool>(ExternalProviderConstants.ThinkKey, out var think));
        AssertEx.False(think);
        AssertEx.False(properties.ContainsKey(ExternalProviderConstants.ReasoningBudgetMarkerKey), "thinking off carries no budget.");
    }
}
