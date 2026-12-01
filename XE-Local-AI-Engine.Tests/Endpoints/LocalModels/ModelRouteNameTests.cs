namespace XE_Local_AI_Engine.Tests.Endpoints.LocalModels;

using XE_Local_AI_Engine.Client.Endpoints.LocalModels.V1;
using XE_Local_AI_Engine.Client.Services.Models;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Tests.Testing;

[Category(TestCategories.Unit)]
public sealed class ModelRouteNameTests
{
    [Test]
    public void Decode_WhenValueIsNull_ReturnsNull()
    {
        AssertEx.Null(ModelRouteName.Decode(null));
    }

    [Test]
    public void Decode_WhenValueContainsEncodedSlash_RestoresHuggingFaceReference()
    {
        // The bound route value still carries literal %2F (Kestrel leaves encoded slashes encoded by design), while
        // %3A has already been decoded to ':' by route binding — both forms must round-trip to the canonical name.
        AssertEx.Equal("hf.co/unsloth/gemma-4-12b-it-GGUF:UD-Q4_K_XL",
            ModelRouteName.Decode("hf.co%2Funsloth%2Fgemma-4-12b-it-GGUF:UD-Q4_K_XL"));
        AssertEx.Equal("hf.co/unsloth/gemma-4-12b-it-GGUF:UD-Q4_K_XL",
            ModelRouteName.Decode("hf.co%2Funsloth%2Fgemma-4-12b-it-GGUF%3AUD-Q4_K_XL"));
    }

    [Test]
    [Arguments("llama3:8b")]
    [Arguments("qwen3.5:0.8b")]
    public void Decode_WhenValueIsPlainTag_IsIdempotent(string modelName)
    {
        AssertEx.Equal(modelName, ModelRouteName.Decode(modelName));
    }

    [Test]
    public void Decode_DoesNotTurnPlusIntoSpace()
    {
        // Uri.UnescapeDataString (not WebUtility.UrlDecode) is used precisely so a literal '+' survives.
        AssertEx.Equal("a+b", ModelRouteName.Decode("a+b"));
    }

    [Test]
    [Arguments("..%2F..%2Fetc", "../../etc")]
    [Arguments("hf.co%2F..%2Fsecret", "hf.co/../secret")]
    [Arguments("foo%5Cbar", "foo\\bar")]
    public void Decode_DoesNotSmuggleTraversalPastTheGuard(string encoded, string expected)
    {
        // Decoding restores the dangerous characters so ModelNameValidator's "..", "\\" and "://" guards can reject them.
        AssertEx.Equal(expected, ModelRouteName.Decode(encoded));
    }

    [Test]
    [Arguments("rt:llamacpp%2Fhf.co%2Forg%2Frepo-GGUF:Q4_K_M", "hf.co/org/repo-GGUF:Q4_K_M")]
    [Arguments("org%2Frepo-GGUF:Q4_K_M", "org/repo-GGUF:Q4_K_M")]
    public void DecodeArtifactKey_ALlamaIdOrABareKey_IsTheRegistryKey(string routeValue, string expected)
    {
        AssertEx.Equal(expected, ModelRouteName.DecodeArtifactKey(routeValue));
    }

    [Test]
    [Arguments("rt:vllm%2Forg%2Fmodel")]
    [Arguments("rt:sglang%2Fx")]
    public void DecodeArtifactKey_AnotherRuntimesId_IsRefusedAsUnsupported(string routeValue)
    {
        AssertEx.Throws<ModelOperationNotSupportedByProviderException>(() => ModelRouteName.DecodeArtifactKey(routeValue));
    }

    [Test]
    [Arguments("RT:llamacpp%2Fx")]
    [Arguments("rt:%2Fx")]
    [Arguments("ext:xe-vllm%2Fx")]
    public void DecodeArtifactKey_AReservedButMalformedId_IsStale(string routeValue)
    {
        AssertEx.Throws<StaleModelReferenceException>(() => ModelRouteName.DecodeArtifactKey(routeValue));
    }
}
