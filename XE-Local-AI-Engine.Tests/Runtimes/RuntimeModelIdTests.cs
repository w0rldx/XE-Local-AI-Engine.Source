namespace XE_Local_AI_Engine.Tests.Runtimes;

using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>The routing id parse is structural: every key a runtime store can hold has exactly one routing id, and only the scheme and runtime id are policed.</summary>
[Category(TestCategories.Unit)]
public sealed class RuntimeModelIdTests
{
    [Test]
    [Arguments("llamacpp", "unsloth/Qwen3.5-9B-GGUF:Q4_K_M")]
    [Arguments("llamacpp", "my-model:Q4_K_M")]
    [Arguments("llamacpp", "rt:Q4_K_M")]
    [Arguments("llamacpp", "my model-Q4_K_M:Q4_K_M")]
    [Arguments("vllm", "custom-qwen-1a2b3c4d")]
    public void Format_ThenTryParse_RoundTripsBothPartsExactly(string runtimeId, string artifactKey)
    {
        var id = RuntimeModelId.Format(runtimeId, artifactKey);

        AssertEx.Equal($"rt:{runtimeId}/{artifactKey}", id);
        AssertEx.True(RuntimeModelId.TryParse(id, out var parsedRuntimeId, out var parsedKey));
        AssertEx.Equal(runtimeId, parsedRuntimeId);
        AssertEx.Equal(artifactKey, parsedKey);
    }

    [Test]
    public void TryParse_WhenTheKeyItselfStartsWithTheScheme_SplitsAtTheFirstSlash()
    {
        AssertEx.True(RuntimeModelId.TryParse("rt:llamacpp/rt:Q4_K_M", out var runtimeId, out var artifactKey));
        AssertEx.Equal("llamacpp", runtimeId);
        AssertEx.Equal("rt:Q4_K_M", artifactKey);
    }

    [Test]
    public void TryParse_WhenTheKeyIsFarLongerThanAnyValidatedSurfaceAccepts_StillParses()
    {
        var key = new string('k', 300);

        AssertEx.True(RuntimeModelId.TryParse("rt:llamacpp/" + key, out _, out var artifactKey));
        AssertEx.Equal(key, artifactKey);
    }

    [Test]
    public void TryParse_AtTheParseBound_ParsesAndOnePastItDoesNot()
    {
        const string prefix = "rt:llamacpp/";
        var atBound = prefix + new string('k', RuntimeModelId.MaxParsedLength - prefix.Length);

        AssertEx.True(RuntimeModelId.TryParse(atBound, out _, out _));
        AssertEx.False(RuntimeModelId.TryParse(atBound + "k", out _, out _));
        AssertEx.False(RuntimeModelId.TryParse(prefix + new string('k', 1025), out _, out _));
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("rt:llamacpp/")]
    [Arguments("rt:llamacpp")]
    [Arguments("rt:Q4_K_M")]
    [Arguments("rt:/model")]
    [Arguments("RT:llamacpp/model")]
    [Arguments("Rt:llamacpp/model")]
    [Arguments("rt:LlamaCpp/model")]
    [Arguments("rt:llama_cpp/model")]
    [Arguments("rt:llama cpp/model")]
    [Arguments("rt:abcdefghijklmnopqrstuvwxyz0123456/model")]
    [Arguments("my-model:Q4_K_M")]
    [Arguments("ext:conn/model")]
    public void TryParse_WhenNotAWellFormedRoutingId_ReturnsFalseWithNullParts(string? id)
    {
        AssertEx.False(RuntimeModelId.TryParse(id, out var runtimeId, out var artifactKey));
        AssertEx.Null(runtimeId);
        AssertEx.Null(artifactKey);
    }

    [Test]
    [Arguments("a")]
    [Arguments("vllm")]
    [Arguments("strada-moe-2")]
    [Arguments("abcdefghijklmnopqrstuvwxyz012345")]
    public void TryParse_AcceptsEveryRuntimeIdTheGrammarAllows(string runtimeId)
    {
        AssertEx.True(RuntimeModelId.TryParse($"rt:{runtimeId}/model", out var parsed, out _));
        AssertEx.Equal(runtimeId, parsed);
    }

    [Test]
    [Arguments("LlamaCpp", "model")]
    [Arguments("", "model")]
    [Arguments("llamacpp", "")]
    public void Format_WhenAPartBreaksTheGrammar_Throws(string runtimeId, string artifactKey)
    {
        _ = AssertEx.Throws<ArgumentException>(() => RuntimeModelId.Format(runtimeId, artifactKey));
    }

    [Test]
    public void Format_WhenTheIdWouldPassTheParseBound_Throws()
    {
        _ = AssertEx.Throws<ArgumentException>(() => RuntimeModelId.Format("llamacpp", new string('k', RuntimeModelId.MaxParsedLength)));
    }

    [Test]
    [Arguments("rt:llamacpp/model", true)]
    [Arguments("rt:", true)]
    [Arguments("RT:llamacpp/model", false)]
    [Arguments("ext:conn/model", false)]
    [Arguments(null, false)]
    public void HasRuntimeScheme_MatchesOnlyTheLowerCaseScheme(string? id, bool expected)
    {
        AssertEx.Equal(expected, RuntimeModelId.HasRuntimeScheme(id));
    }

    [Test]
    public void MaxLength_IsTheSchemeTheLongestRuntimeIdTheSeparatorAndTheLongestValidatedKey()
    {
        AssertEx.Equal(186, RuntimeModelId.MaxLength);
    }
}
