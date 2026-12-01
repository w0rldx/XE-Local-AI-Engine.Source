namespace XE_Local_AI_Engine.Tests.Runtimes;

using NSubstitute;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.CodexOAuth.Implementation;
using XE_Local_AI_Engine.Tests.Testing;

[Category(TestCategories.Unit)]
public sealed class StaleModelReferenceTests
{
    private static readonly Func<string, bool> NoCloudName = static _ => false;

    [Test]
    public void Describe_WithoutASuggestion_NamesTheValueAndTheSurface()
    {
        AssertEx.Equal("'qwen:Q4_K_M' is not a model id this node can route. Re-select the model for the node default.",
            StaleModelReference.Describe("the node default", "qwen:Q4_K_M"));
    }

    [Test]
    public void Describe_WithASuggestion_AppendsTheInstalledRoutingId()
    {
        AssertEx.Equal(
            "'qwen:Q4_K_M' is not a model id this node can route. Re-select the model for the node default. Installed as rt:llamacpp/qwen:Q4_K_M.",
            StaleModelReference.Describe("the node default", "qwen:Q4_K_M", "rt:llamacpp/qwen:Q4_K_M"));
    }

    [Test]
    public void Exception_CarriesTheSharedTextAndItsParts()
    {
        var exception = new StaleModelReferenceException("this agent", "qwen:Q4_K_M", "rt:llamacpp/qwen:Q4_K_M");

        AssertEx.Equal(StaleModelReference.Describe("this agent", "qwen:Q4_K_M", "rt:llamacpp/qwen:Q4_K_M"), exception.Message);
        AssertEx.Equal("qwen:Q4_K_M", exception.Value);
        AssertEx.Equal("rt:llamacpp/qwen:Q4_K_M", exception.Suggestion);
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("   ")]
    [Arguments("ext:conn/model")]
    [Arguments("rt:llamacpp/my-model:Q4_K_M")]
    [Arguments("rt:vllm/custom-qwen-1a2b3c4d")]
    public void IsStale_WhenBlankExternalOrAWellFormedRoutingId_ReturnsFalse(string? value)
    {
        AssertEx.False(StaleModelReference.IsStale(value, NoCloudName));
    }

    [Test]
    [Arguments("my-model:Q4_K_M")]
    [Arguments("unsloth/Qwen3.5-9B-GGUF:Q4_K_M")]
    [Arguments("RT:llamacpp/model")]
    [Arguments("rt:LlamaCpp/model")]
    [Arguments("rt:Q4_K_M")]
    [Arguments("rt:llamacpp/")]
    public void IsStale_WhenABareNameOrAMalformedRoutingId_ReturnsTrue(string value)
    {
        AssertEx.True(StaleModelReference.IsStale(value, NoCloudName));
    }

    [Test]
    public void IsStale_WhenTheCloudClassifiesTheName_ReturnsFalse()
    {
        AssertEx.False(StaleModelReference.IsStale("azure-deployment", static name => name == "azure-deployment"));
    }

    [Test]
    public void IsStale_WhenAMalformedRoutingIdIsAlsoACloudName_IsStaleWithoutAskingTheCloud()
    {
        var asked = new List<string>();

        var stale = StaleModelReference.IsStale("RT:llamacpp/model", name =>
        {
            asked.Add(name);
            return true;
        });

        AssertEx.True(stale);
        AssertEx.Empty(asked);
    }

    [Test]
    public void IsStale_WithTheTrustResolver_TreatsOnlyACloudClassificationAsACloudName()
    {
        var trust = new FakeModelTrustResolver();

        AssertEx.False(StaleModelReference.IsStale(CodexModelCatalog.ModelIds[0], trust));
        AssertEx.True(StaleModelReference.IsStale("my-model:Q4_K_M", trust));
    }

    [Test]
    [Arguments("rt:llamacpp/model")]
    [Arguments("RT:llamacpp/model")]
    [Arguments("Rt:anything")]
    public void IsRuntimeReserved_WhenTheValueStartsWithTheSchemeInAnyCase_ReturnsTrue(string value)
    {
        AssertEx.True(StaleModelReference.IsRuntimeReserved(value));
    }

    [Test]
    [Arguments(null)]
    [Arguments("my-model:Q4_K_M")]
    [Arguments("ext:conn/model")]
    [Arguments("ext:xe-vllm-box/model")]
    public void IsRuntimeReserved_WhenTheValueIsNeitherAnRtIdNorOnTheRetiredSlug_ReturnsFalse(string? value)
    {
        AssertEx.False(StaleModelReference.IsRuntimeReserved(value));
    }

    /// <summary>The retired vLLM slug is reserved and always stale, before any cloud-name match, whatever the scheme's or the connection's case.</summary>
    [Test]
    [Arguments("ext:xe-vllm/qwen3.5-9b-nvfp4")]
    [Arguments("ext:XE-VLLM/qwen3.5-9b-nvfp4")]
    [Arguments("EXT:xe-vllm/qwen3.5-9b-nvfp4")]
    [Arguments("Ext:Xe-Vllm/qwen3.5-9b-nvfp4")]
    public void TheRetiredSlug_IsReservedAndAlwaysStale_WithoutAskingTheCloud(string value)
    {
        var asked = new List<string>();

        var stale = StaleModelReference.IsStale(value, name =>
        {
            asked.Add(name);
            return true;
        });

        AssertEx.True(StaleModelReference.IsRuntimeReserved(value));
        AssertEx.True(StaleModelReference.IsRetiredSlug(value, out var recordId));
        AssertEx.Equal("qwen3.5-9b-nvfp4", recordId);
        AssertEx.True(stale);
        AssertEx.Empty(asked);
    }

    /// <summary>A retired-slug id whose wire id fails the grammar is reserved by its connection segment alone, as reconciliation keeps it.</summary>
    [Test]
    [Arguments("ext:XE-vllm/bad wire id")]
    [Arguments("ext:xe-vllm/..")]
    public void AMalformedRetiredSlugId_IsReservedAndAlwaysStale_WithoutAskingTheCloud(string value)
    {
        var asked = new List<string>();

        var stale = StaleModelReference.IsStale(value, name =>
        {
            asked.Add(name);
            return true;
        });

        AssertEx.True(StaleModelReference.IsRuntimeReserved(value));
        AssertEx.True(stale);
        AssertEx.Empty(asked);
    }

    [Test]
    public async Task FindSuggestion_ForTheRetiredSlug_NamesTheVllmModel_AndForABareKey_TheGgufIgnoringCase()
    {
        var engine = Substitute.For<ILocalModelProvider>();
        engine.ListModelsAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<LocalModelDescriptor>>(
        [
            Listed(RuntimeIds.LlamaCpp, "qwen:Q4_K_M"),
            // The same text as a vLLM key: the retired slug must name the vLLM model, never this GGUF.
            Listed(RuntimeIds.LlamaCpp, "qwen3.5-9b-nvfp4"),
            Listed(RuntimeIds.Vllm, "qwen3.5-9b-nvfp4")
        ]));

        AssertEx.Equal("rt:vllm/qwen3.5-9b-nvfp4", await StaleModelReference.FindSuggestionAsync("ext:xe-vllm/qwen3.5-9b-nvfp4", engine, CancellationToken.None));
        AssertEx.Equal("rt:llamacpp/qwen:Q4_K_M", await StaleModelReference.FindSuggestionAsync(" QWEN:q4_k_m ", engine, CancellationToken.None));
        AssertEx.Null(await StaleModelReference.FindSuggestionAsync("ext:xe-vllm/not-installed", engine, CancellationToken.None));
        AssertEx.Null(await StaleModelReference.FindSuggestionAsync("", engine, CancellationToken.None));
    }

    private static LocalModelDescriptor Listed(string runtimeId, string artifactKey) =>
        new()
        {
            ModelName = RuntimeModelId.Format(runtimeId, artifactKey),
            ProviderName = "engine",
            RuntimeId = runtimeId,
            ArtifactKey = artifactKey,
            IsAvailable = true,
            SizeBytes = null,
            ModifiedAt = null,
            MaxContextTokens = null
        };
}
