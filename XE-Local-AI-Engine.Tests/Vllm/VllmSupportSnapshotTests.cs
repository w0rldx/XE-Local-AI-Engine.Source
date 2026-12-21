namespace XE_Local_AI_Engine.Tests.Vllm;

using System.Text;
using System.Text.RegularExpressions;
using XE_Local_AI_Engine.Client.Services.Vllm.Catalog;
using XE_Local_AI_Engine.Client.Services.Vllm.ModelConfig;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Tests.Providers.Vllm;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>The committed support snapshot: bound to the locked vLLM and transformers versions, and covering every name the engine emits.</summary>
[Category(TestCategories.Unit)]
public sealed partial class VllmSupportSnapshotTests
{
    [Test]
    public void TheSnapshot_IsBoundToTheVllmAndTransformersVersionsOfTheLock()
    {
        var lockText = File.ReadAllText(RepositoryPaths.Combine("tools", "vllm", "uv.lock"));
        var snapshot = VllmSupportSnapshot.Current;

        AssertEx.Equal(LockedVersion(lockText, "vllm"), snapshot.VllmVersion, "regenerate VllmSupportSnapshot.json after a vLLM bump");
        AssertEx.Equal(LockedVersion(lockText, "transformers"), snapshot.TransformersVersion, "regenerate VllmSupportSnapshot.json after a transformers bump");
    }

    [Test]
    public async Task BeforeInstall_TheBundledChoiceMatchesTheShippedLock()
    {
        using var harness = new VllmRuntimeHarness(VllmRuntimeHarness.FakeRunner());
        var path = RepositoryPaths.Combine("tools", "vllm", "uv.lock");
        File.Copy(path, harness.Layout.ShippedLockfilePath, overwrite: true);
        var lockText = await File.ReadAllTextAsync(path);

        var choice = (await harness.Service.ListVersionsAsync(CancellationToken.None)).Choices.Single();
        var components = choice.Components.ToDictionary(static c => c.Name, static c => c.Version, StringComparer.Ordinal);

        AssertEx.Equal("xe-" + await FileSha256.ComputeAsync(path, CancellationToken.None), choice.Id);
        AssertEx.Equal(LockedVersion(lockText, "vllm"), choice.Version);
        AssertEx.Equal(LockedVersion(lockText, "torch"), components["torch"]);
        AssertEx.Equal(LockedVersion(lockText, "flashinfer-python"), components["FlashInfer"]);
        AssertEx.Contains(components["torch"], "+cu" + components["CUDA"].Replace(".", string.Empty, StringComparison.Ordinal));
    }

    [Test]
    public void EveryParserTheEngineCanEmit_IsRegisteredInTheSnapshot()
    {
        var snapshot = VllmSupportSnapshot.Current;

        foreach (var parser in Enum.GetValues<VllmToolParser>().Where(static parser => parser != VllmToolParser.None))
        {
            AssertEx.True(snapshot.HasToolParser(VllmCatalog.ToolParserName(parser)!), $"tool parser {parser}");
        }

        foreach (var parser in Enum.GetValues<VllmReasoningParser>().Where(static parser => parser != VllmReasoningParser.None))
        {
            AssertEx.True(snapshot.HasReasoningParser(VllmCatalog.ReasoningParserName(parser)!), $"reasoning parser {parser}");
        }

        AssertEx.Null(VllmCatalog.ToolParserName(VllmToolParser.None));
        AssertEx.Null(VllmCatalog.ReasoningParserName(VllmReasoningParser.None));
    }

    [Test]
    public void EveryFamilyArchitecture_IsTextGeneration_AndBothCatalogArchitecturesAreListed()
    {
        var snapshot = VllmSupportSnapshot.Current;

        foreach (var architecture in VllmModelFamilies.KnownArchitectures)
        {
            AssertEx.Equal(VllmArchitectureKind.TextGeneration, snapshot.ArchitectureKind(architecture), architecture);
        }

        // The catalog entries carry no architecture field; these are their config.json values at the pinned revisions.
        AssertEx.NotEqual(VllmArchitectureKind.Unknown, snapshot.ArchitectureKind("Qwen3_5ForConditionalGeneration"));
        AssertEx.NotEqual(VllmArchitectureKind.Unknown, snapshot.ArchitectureKind("Gemma4ForConditionalGeneration"));
        AssertEx.Equal(VllmArchitectureKind.Unknown, snapshot.ArchitectureKind("NotARealForCausalLM"));
        AssertEx.True(snapshot.IsKnownModelType("qwen3") && !snapshot.IsKnownModelType("not-a-model-type"));
    }

    [Test]
    public void AnOversizedDocument_IsRefusedBeforeParsing()
    {
        using var stream = new MemoryStream(new byte[VllmSupportSnapshot.MaxResourceBytes + 1]);

        _ = AssertEx.Throws<InvalidDataException>(() => VllmSupportSnapshot.Parse(stream));
    }

    [Test]
    [Arguments("""{"vllmVersion":"1","transformersVersion":"2","architectures":{"A":"bogus"},"modelTypes":[],"toolParsers":[],"reasoningParsers":[]}""")]
    [Arguments("""{"vllmVersion":"1","architectures":{},"modelTypes":[],"toolParsers":[],"reasoningParsers":[]}""")]
    [Arguments("[]")]
    public void AMalformedDocument_IsRefused(string json)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));

        _ = AssertEx.Throws<InvalidDataException>(() => VllmSupportSnapshot.Parse(stream));
    }

    private static string LockedVersion(string lockText, string package)
    {
        var match = PackageVersion().Matches(lockText).SingleOrDefault(match => string.Equals(match.Groups["name"].Value, package, StringComparison.Ordinal));
        return AssertEx.NotNull(match, $"uv.lock has a [[package]] entry for {package}").Groups["version"].Value;
    }

    [GeneratedRegex("""^\[\[package\]\]\r?\nname = "(?<name>[^"]+)"\r?\nversion = "(?<version>[^"]+)"$""", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex PackageVersion();
}
