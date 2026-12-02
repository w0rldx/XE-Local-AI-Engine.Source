namespace XE_Local_AI_Engine.Tests.Vllm;

using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using XE_Local_AI_Engine.Client.Services.ModelFit.Catalog.Implementation;
using XE_Local_AI_Engine.Client.Services.Vllm.Catalog;
using XE_Local_AI_Engine.Client.Services.Vllm.CustomModels;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>The static vLLM catalog: every entry is pinned, licensed, typed, and cannot express remote code.</summary>
[Category(TestCategories.Unit)]
public sealed partial class VllmCatalogTests
{
    [Test]
    public void EveryEntry_IsPinnedLicensedTypedAndFreeOfRemoteCode()
    {
        AssertEx.Equal(2, VllmCatalog.Entries.Count);
        AssertEx.Equal(VllmCatalog.Entries.Count, VllmCatalog.Entries.Select(static entry => entry.Id).Distinct(StringComparer.Ordinal).Count());

        foreach (var entry in VllmCatalog.Entries)
        {
            var name = entry.Id;
            AssertEx.True(RepoGrammar().IsMatch(entry.Repo), $"{name}: repo must be org/name.");
            AssertEx.True(RevisionGrammar().IsMatch(entry.Revision), $"{name}: revision must be a 40-hex commit.");
            AssertEx.NotNullOrEmpty(entry.License);
            AssertEx.True(ExternalModelId.IsValidWireId(entry.Id) && !entry.Id.Contains('/', StringComparison.Ordinal), $"{name}: the id is a wire id and one route segment.");
            AssertEx.True(ReferenceEquals(entry, VllmCatalog.Find(entry.Id)), $"{name}: Find returns the entry.");

            AssertEx.True(Enum.IsDefined(entry.ToolParser) && Enum.IsDefined(entry.ReasoningParser), $"{name}: parsers must be known values.");
            AssertEx.Equal(entry.Capabilities.HasFlag(VllmModelCapabilities.Tools), VllmCatalog.ToolParserName(entry.ToolParser) is not null);
            AssertEx.Equal(entry.Capabilities.HasFlag(VllmModelCapabilities.Reasoning), VllmCatalog.ReasoningParserName(entry.ReasoningParser) is not null);
            AssertEx.True(!entry.Capabilities.HasFlag(VllmModelCapabilities.ThinkingSwitch) || entry.Capabilities.HasFlag(VllmModelCapabilities.Reasoning),
                $"{name}: a thinking switch needs reasoning.");
            AssertEx.True(!entry.Capabilities.HasFlag(VllmModelCapabilities.ThinkingBudgetCandidate) || entry.Capabilities.HasFlag(VllmModelCapabilities.ThinkingSwitch),
                $"{name}: a budget is only sent while thinking is switched on.");
            AssertEx.Equal(VllmServeSwitches.None, entry.Switches & ~VllmServeSwitches.DisableFlashInferAutotune, $"{name}: only known switches.");

            // Both v1 entries are NVFP4, which stalls in FlashInfer's autotune.
            AssertEx.True(entry.Switches.HasFlag(VllmServeSwitches.DisableFlashInferAutotune), $"{name}: NVFP4 needs autotune off.");

            AssertEx.True(entry is { MaxModelLen: > 0, MaxNumSeqs: > 0, GpuMemoryGiB: > 0, HostRamGiB: > 0, ApproxDownloadBytes: > 0 }, $"{name}: sizes must be positive.");
            AssertEx.Equal(new Version(12, 0), entry.MinComputeCapability);

            if (entry.Sampling is { } sampling)
            {
                AssertEx.True(sampling.Temperature is null or >= 0 and <= 2, $"{name}: temperature 0-2.");
                AssertEx.True(sampling.TopP is null or > 0 and <= 1, $"{name}: top-p (0,1].");
                AssertEx.True(sampling.TopK is null or >= 1, $"{name}: top-k at least 1.");
                AssertEx.True(sampling.PresencePenalty is null or >= -2 and <= 2, $"{name}: presence penalty -2..2.");
            }

            // Every string the server could see comes from the entry; none may carry a flag of its own.
            string?[] serverStrings = [entry.Id, entry.Repo, entry.Revision, VllmCatalog.ToolParserName(entry.ToolParser), VllmCatalog.ReasoningParserName(entry.ReasoningParser)];
            AssertEx.True(serverStrings.All(static value => value is null || (!value.StartsWith('-') && !value.Contains("remote", StringComparison.OrdinalIgnoreCase))),
                $"{name}: no server string may be a flag or name remote code.");
        }
    }

    [Test]
    public void NoCatalogId_HasTheCustomModelShape() =>
        AssertEx.Empty(VllmCatalog.Entries.Where(static entry => VllmCustomModelDefinition.IsCustomId(entry.Id)));

    [Test]
    [Arguments(VllmToolParser.Hermes, "hermes")]
    [Arguments(VllmToolParser.Llama3Json, "llama3_json")]
    [Arguments(VllmToolParser.Qwen3Coder, "qwen3_coder")]
    [Arguments(VllmToolParser.Gemma4, "gemma4")]
    public void EachToolParser_HasItsServerName(VllmToolParser parser, string name)
    {
        AssertEx.Equal(name, VllmCatalog.ToolParserName(parser));
        AssertEx.True(ParserName().IsMatch(name), "the builder's parser grammar");
    }

    [Test]
    public void Qwen_UsesTheCardsPreciseThinkingPreset_WithoutPresencePenalty()
    {
        var sampling = AssertEx.NotNull(VllmCatalog.Find("qwen3.5-9b-nvfp4")?.Sampling);

        AssertEx.Equal(0.6f, sampling.Temperature);
        AssertEx.Equal(0.95f, sampling.TopP);
        AssertEx.Equal(20, sampling.TopK);
        AssertEx.Equal(0f, sampling.PresencePenalty);
    }

    /// <summary>A curated add names the catalog model id, so an entry without one, or with one the seed does not list, could never be added.</summary>
    [Test]
    public void EveryEntry_NamesTheSeedCatalogModelItServes()
    {
        var seedIds = ModelCatalogBundledLoader.Load(NullLogger.Instance).Models.Select(static model => model.Id).ToHashSet(StringComparer.Ordinal);

        foreach (var entry in VllmCatalog.Entries)
        {
            AssertEx.True(entry.CatalogModelId is not null && seedIds.Contains(entry.CatalogModelId), $"{entry.Id}: CatalogModelId '{entry.CatalogModelId}' is not a seed model.");
        }

        AssertEx.Equal(VllmCatalog.Entries.Count, VllmCatalog.Entries.Select(static entry => entry.CatalogModelId).Distinct(StringComparer.Ordinal).Count());
    }

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]*/[A-Za-z0-9][A-Za-z0-9._-]*$")]
    private static partial Regex RepoGrammar();

    [GeneratedRegex("^[0-9a-f]{40}$")]
    private static partial Regex RevisionGrammar();

    [GeneratedRegex("^[a-z0-9_]{1,64}$")]
    private static partial Regex ParserName();
}
