namespace XE_Local_AI_Engine.Tests.Vllm;

using System.Net;
using XE_Local_AI_Engine.Client.Services.Vllm.CustomModels;
using XE_Local_AI_Engine.Tests.Providers.HuggingFace;
using XE_Local_AI_Engine.Tests.Testing;
using static VllmCustomModelInspectorTestData;
using IssueCode = Client.Services.Vllm.CustomModels.VllmCustomModelReport.IssueCode;

/// <summary>
///     The custom-model pre-check over the real discovery and checkpoint resolve on a scripted Hub: what a passing repo
///     becomes, one test per refusal, and that no inspect ever requests a weight file.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class VllmCustomModelInspectorTests
{
    [Test]
    public async Task APassingRepo_BecomesAHashedPinnedDefinition_WithoutAWeightRequest()
    {
        using var hub = Repo();

        var report = await Inspector(hub).InspectAsync("Qwen/Qwen3-4B-AWQ", revision: null, CancellationToken.None);

        AssertEx.True(report.IsAccepted, Why(report));
        var definition = report.Definition!;
        AssertEx.Equal(SafetensorsHubFake.Sha, definition.Revision);
        AssertEx.Equal(VllmCustomModelDefinition.DeriveId("Qwen/Qwen3-4B-AWQ"), definition.Id);
        AssertEx.Equal("config.json,model.safetensors,tokenizer.json,tokenizer_config.json", Join(definition.Manifest.Select(static file => file.Name).Order(StringComparer.Ordinal)));
        foreach (var file in definition.Manifest.Where(static file => file.Role != "Weights"))
        {
            AssertEx.Equal(SafetensorsHubFake.Sha256(hub.Files[file.Name]), file.Sha256, $"{file.Name} carries the hash of the bytes the inspect read.");
        }

        AssertEx.Equal(SafetensorsHubFake.Sha256(Bytes("model.safetensors")), definition.Manifest.Single(static file => file.Role == "Weights").Sha256);
        AssertEx.Equal(VllmCustomModelDefinition.ComputeManifestDigest(definition.Manifest), definition.ManifestDigest);
        AssertEx.Equal(definition.Manifest.Sum(static file => file.SizeBytes), report.DownloadBytes);
        AssertEx.Equal("Awq", definition.Quantization);
        AssertEx.Equal("8.0", definition.MinComputeCapability);
        AssertEx.Equal("hermes", definition.ToolParser);
        AssertEx.Equal("qwen3", definition.ReasoningParser);
        AssertEx.Contains(definition.Capabilities, "ThinkingSwitch");
        AssertEx.Equal(16384, definition.MaxModelLen);
        AssertEx.Equal(4, definition.MaxNumSeqs);
        AssertEx.Equal(GpuMiB, report.GpuTotalMiB);
        _ = definition.ToEntry();
        AssertEx.True(report.IsTrustedPublisher);
        AssertEx.Equal("UntrustedContent", Join(report.Warnings.Select(static warning => warning.Code)));
        AssertEx.Equal(0, hub.WeightRequests);
        AssertEx.True(hub.Requests.All(static request => request.Authorization is null), "A public inspect is anonymous.");
    }

    [Test]
    public async Task TheRepoId_IsTheCanonicalOneTheHubAnswers()
    {
        using var hub = Repo();

        var report = await Inspector(hub).InspectAsync("qwen/qwen3-4b-awq", revision: null, CancellationToken.None);

        AssertEx.True(report.IsAccepted, Why(report));
        AssertEx.Equal("Qwen/Qwen3-4B-AWQ", report.Definition!.Repo);
    }

    [Test]
    [Arguments("8.9", true)]
    [Arguments("8.6", false)]
    public async Task Fp8_NeedsAda(string capability, bool accepted)
    {
        using var hub = Repo("Qwen/Qwen3-4B-FP8", Fp8);

        var report = await Inspector(hub, capability: capability).InspectAsync(hub.RepoId, revision: null, CancellationToken.None);

        AssertEx.Equal(accepted, report.IsAccepted);
        if (!accepted)
        {
            AssertEx.Equal(IssueCode.GpuTooOld, report.Refusals.Single().Code);
        }

        AssertEx.Equal(0, hub.WeightRequests);
    }

    [Test]
    [Arguments("8.9", false)]
    [Arguments("12.0", true)]
    public async Task Nvfp4_NeedsCapabilityTen(string capability, bool accepted)
    {
        using var hub = Repo("nvidia/Qwen3-4B-NVFP4", configExtra: string.Empty);
        hub.Files["hf_quant_config.json"] = Bytes("""{"quantization":{"quant_algo":"NVFP4"}}""");

        var report = await Inspector(hub, capability: capability).InspectAsync(hub.RepoId, revision: null, CancellationToken.None);

        AssertEx.Equal(accepted, report.IsAccepted, Why(report));
        if (accepted)
        {
            AssertEx.Equal("DisableFlashInferAutotune", Join(report.Definition!.Switches));
        }
    }

    [Test]
    public async Task AWeightIndex_SelectsExactlyItsShards_AndDropsOtherRootSafetensors()
    {
        using var hub = Repo();
        hub.Weights.Clear();
        hub.Weights["model-00001-of-00002.safetensors"] = 1_000_000_000;
        hub.Weights["model-00002-of-00002.safetensors"] = 900_000_000;
        hub.Weights["consolidated.safetensors"] = 1_900_000_000;
        hub.Files["model.safetensors.index.json"] = Bytes("""{"weight_map":{"a":"model-00001-of-00002.safetensors","b":"model-00002-of-00002.safetensors","c":"model-00001-of-00002.safetensors"}}""");

        var report = await Inspector(hub).InspectAsync(hub.RepoId, revision: null, CancellationToken.None);

        AssertEx.True(report.IsAccepted, Why(report));
        AssertEx.Equal("model-00001-of-00002.safetensors,model-00002-of-00002.safetensors",
            Join(report.Definition!.Manifest.Where(static file => file.Role == "Weights").Select(static file => file.Name).Order(StringComparer.Ordinal)));
        AssertEx.Equal(0, hub.WeightRequests);
    }

    [Test]
    public async Task AnUntrustedPublisher_AndAnUnclearLicense_AreWarned()
    {
        using var hub = Repo("someone/Qwen3-Tune");
        hub.License = "other";

        var report = await Inspector(hub).InspectAsync(hub.RepoId, revision: null, CancellationToken.None);

        AssertEx.True(report.IsAccepted, Why(report));
        AssertEx.False(report.IsTrustedPublisher);
        AssertEx.Equal("UntrustedPublisher,LicenseReview,UntrustedContent", Join(report.Warnings.Select(static warning => warning.Code)));
        AssertEx.Contains(report.Warnings[1].Message, "https://huggingface.co/someone/Qwen3-Tune");
    }

    [Test]
    public async Task TheManifestDigest_IsStable_AndAChangedFileOfTheSameSizeChangesIt()
    {
        using var hub = Repo();
        var inspector = Inspector(hub);

        var first = await inspector.InspectAsync(hub.RepoId, SafetensorsHubFake.Sha, CancellationToken.None);
        var again = await inspector.InspectAsync(hub.RepoId, SafetensorsHubFake.Sha, CancellationToken.None);
        hub.Files["tokenizer.json"] = Bytes("{\"version\":\"2.0\"}");
        var changed = await inspector.InspectAsync(hub.RepoId, SafetensorsHubFake.Sha, CancellationToken.None);

        AssertEx.Equal(first.Definition!.ManifestDigest, again.Definition!.ManifestDigest);
        AssertEx.NotEqual(first.Definition.ManifestDigest, changed.Definition!.ManifestDigest);
        AssertEx.Equal(first.DownloadBytes, changed.DownloadBytes);
    }

    [Test]
    [Arguments("not-a-repo")]
    [Arguments("org--x/model")]
    public async Task AnInvalidRepoId_IsRefused(string repoId)
    {
        using var hub = Repo();
        await AssertRefusedAsync(hub, IssueCode.InvalidRepo, repoId: repoId);
        AssertEx.Empty(hub.Requests);
    }

    [Test]
    public async Task ARevisionThatIsNotACommit_IsRefused()
    {
        using var hub = Repo();
        await AssertRefusedAsync(hub, IssueCode.InvalidRevision, revision: "main");
        AssertEx.Empty(hub.Requests);
    }

    [Test]
    public async Task AnUnreadableRepo_IsNotFound()
    {
        using var hub = Repo();
        hub.Override = static _ => new HttpResponseMessage(HttpStatusCode.NotFound);
        await AssertRefusedAsync(hub, IssueCode.NotFound);
    }

    [Test]
    public async Task FilesThatEachArriveInsideTheirOwnBound_StillStopAtTheInspectionBound_AsUnreachable()
    {
        // Every root file arrives in two reads 50 s apart, well inside the per-file bound; five of them pass the inspection's.
        var time = new ManualTimeProvider();
        using var hub = Repo();
        hub.Files["tokenizer.model"] = Bytes("model-bytes");
        hub.Files["merges.txt"] = Bytes("a b");
        hub.Override = request =>
            request.RequestUri!.AbsolutePath.Contains("/resolve/", StringComparison.Ordinal) && hub.Files.TryGetValue(Path.GetFileName(request.RequestUri.AbsolutePath), out var bytes)
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = SafetensorsHubFake.Chunked(bytes, (bytes.Length + 1) / 2, () => time.Advance(TimeSpan.FromSeconds(50)))
                }
                : null;

        await AssertRefusedAsync(hub, IssueCode.Unreachable, inspector: Inspector(hub, time: time));
    }

    [Test]
    public async Task AnUnreachableHub_IsUnreachable()
    {
        using var hub = Repo();
        hub.Override = static _ => throw new HttpRequestException("offline");
        await AssertRefusedAsync(hub, IssueCode.Unreachable);
    }

    [Test]
    [Arguments(null)]
    [Arguments("Qwen/Another-Repo")]
    public async Task ARepoTheHubDoesNotNameAsItself_IsRefused(string? canonicalId)
    {
        using var hub = Repo();
        hub.CanonicalId = canonicalId;
        await AssertRefusedAsync(hub, IssueCode.NotCanonical);
    }

    [Test]
    [Arguments(true)]
    [Arguments(null)]
    public async Task ARepoNotExplicitlyPublic_IsRefused(bool? isPrivate)
    {
        using var hub = Repo();
        hub.IsPrivate = isPrivate;
        await AssertRefusedAsync(hub, IssueCode.Private);
    }

    [Test]
    public async Task ACatalogRepo_IsRefused()
    {
        using var hub = Repo("RedHatAI/Qwen3.5-9B-NVFP4");
        await AssertRefusedAsync(hub, IssueCode.InCatalog);
    }

    [Test]
    public async Task TooManyFiles_AreRefused()
    {
        using var hub = Repo();
        hub.ExtraSiblings.AddRange(Enumerable.Range(0, VllmCustomModelInspector.MaxSiblings).Select(static index => $"extra/{index}.txt"));
        await AssertRefusedAsync(hub, IssueCode.TooManyFiles);
    }

    [Test]
    [Arguments("modeling_qwen3.py")]
    [Arguments("configuration_qwen3.py")]
    [Arguments("tokenization_qwen3.py")]
    [Arguments("processing_qwen3.py")]
    public async Task RootModelCode_IsRefused(string fileName)
    {
        using var hub = Repo();
        hub.ExtraSiblings.Add(fileName);
        await AssertRefusedAsync(hub, IssueCode.RemoteCode);
    }

    [Test]
    public async Task AutoMapInTheConfig_IsRefused()
    {
        using var hub = Repo(configExtra: ",\"auto_map\":{\"AutoModel\":\"modeling.Model\"}");
        await AssertRefusedAsync(hub, IssueCode.UnsupportedConfig);
    }

    [Test]
    [Arguments("generation_config.json")]
    [Arguments("special_tokens_map.json")]
    [Arguments("preprocessor_config.json")]
    public async Task AutoMapInAnyOtherSmallJson_IsRefusedAsRemoteCode(string fileName)
    {
        using var hub = Repo();
        hub.Files[fileName] = Bytes("""{"auto_map":{"AutoProcessor":"processing.Processor"}}""");

        var report = await AssertRefusedAsync(hub, IssueCode.RemoteCode);

        AssertEx.Contains(Why(report)!, "auto_map", StringComparison.Ordinal);
    }

    [Test]
    public async Task AnotherSmallJsonThatIsNotJson_IsRefused()
    {
        using var hub = Repo();
        hub.Files["generation_config.json"] = Bytes("{not json");

        await AssertRefusedAsync(hub, IssueCode.UnsupportedConfig);
    }

    /// <summary>A remote-code declaration counts at any depth (the download refuses it the same way).</summary>
    [Test]
    [Arguments("""{"extra":{"auto_map":{}}}""")]
    [Arguments("""{"list":[{"auto_map":{"AutoModel":"modeling.Model"}}]}""")]
    public async Task AutoMapNestedBelowTheRootOfAnotherJson_IsRefusedAsRemoteCode(string json)
    {
        using var hub = Repo();
        hub.Files["generation_config.json"] = Bytes(json);

        var report = await AssertRefusedAsync(hub, IssueCode.RemoteCode);

        AssertEx.Contains(Why(report)!, "auto_map", StringComparison.Ordinal);
    }

    /// <summary>A JSON past the parsed-config cap but under its own cap gets the same check: staging would refuse it after registration.</summary>
    [Test]
    [Arguments("tokenizer.json")]
    [Arguments("model.safetensors.index.json")]
    public async Task AutoMapInAJsonLargerThanTheParsedConfigCap_IsRefusedAsRemoteCode(string fileName)
    {
        using var hub = Repo();
        var padding = new string(' ', (int)VllmCustomModelInspector.ParsedConfigCapBytes);
        hub.Files[fileName] = Bytes("""{"weight_map":{"a":"model.safetensors"},"extra":{"auto_map":{}}""" + padding + "}");

        var report = await AssertRefusedAsync(hub, IssueCode.RemoteCode);

        AssertEx.Contains(Why(report)!, "auto_map", StringComparison.Ordinal);
    }

    /// <summary>Weights in a subfolder are refused even beside a usable root set, which the resolve alone would select.</summary>
    [Test]
    [Arguments("original/model.safetensors")]
    [Arguments("original/consolidated.00.pth")]
    public async Task WeightsInASubfolder_BesideUsableRootWeights_AreRefused(string fileName)
    {
        using var hub = Repo();
        hub.ExtraSiblings.Add(fileName);

        await AssertRefusedAsync(hub, IssueCode.BadWeights);
    }

    [Test]
    public async Task ARootPickle_IsRefused()
    {
        using var hub = Repo();
        hub.ExtraSiblings.Add("training_args.bin");
        await AssertRefusedAsync(hub, IssueCode.PickleWeights);
    }

    [Test]
    public async Task AGatedRepoWithoutAToken_IsRefused()
    {
        using var hub = Repo();
        hub.IsGated = true;
        await AssertRefusedAsync(hub, IssueCode.GatedNoToken);
    }

    [Test]
    public async Task AGatedRepoThroughAMirror_IsRefused_AndTheTokenGoesNowhere()
    {
        using var hub = Repo();
        hub.IsGated = true;
        var options = SafetensorsHubFake.Options("https://hf-mirror.example");

        await AssertRefusedAsync(hub, IssueCode.GatedUntrustedOrigin, inspector: Inspector(hub, SafetensorsHubFake.SentinelToken, options: options));

        AssertEx.True(hub.Requests.All(static request => request.Authorization is null));
    }

    [Test]
    public async Task AGatedRepoTheTokenCannotRead_IsRefused()
    {
        using var hub = Repo();
        hub.IsGated = true;
        hub.Override = static request => request.RequestUri!.AbsolutePath.Contains("/resolve/", StringComparison.Ordinal) ? new HttpResponseMessage(HttpStatusCode.Forbidden) : null;

        await AssertRefusedAsync(hub, IssueCode.NoAccess, inspector: Inspector(hub, SafetensorsHubFake.SentinelToken));
    }

    [Test]
    public async Task AGgufOnlyRepo_HasNoWeights()
    {
        using var hub = Repo();
        hub.Weights.Clear();
        hub.ExtraSiblings.Add("model-Q4_K_M.gguf");
        await AssertRefusedAsync(hub, IssueCode.NoWeights);
    }

    [Test]
    public async Task AnEmptyWeightIndex_HasNoWeights()
    {
        using var hub = Repo();
        hub.Files["model.safetensors.index.json"] = Bytes("""{"weight_map":{}}""");
        await AssertRefusedAsync(hub, IssueCode.NoWeights);
    }

    [Test]
    [Arguments("pytorch_model-00001-of-00001.bin")]
    [Arguments("missing.safetensors")]
    public async Task AnIndexNamingAFileThatIsNotAListedSafetensorsFile_IsRefused(string weightName)
    {
        using var hub = Repo();
        hub.Files["model.safetensors.index.json"] = Bytes("""{"weight_map":{"a":""" + "\"" + weightName + "\"}}");
        await AssertRefusedAsync(hub, IssueCode.BadWeights);
    }

    [Test]
    public async Task AFileOverItsCap_IsRefusedBeforeItIsRequested()
    {
        using var hub = Repo();
        hub.DeclaredSizes["config.json"] = VllmCustomModelInspector.ParsedConfigCapBytes + 1;

        await AssertRefusedAsync(hub, IssueCode.FileTooLarge);

        AssertEx.False(hub.Requests.Any(static request => request.Uri.AbsolutePath.EndsWith("/config.json", StringComparison.Ordinal)));
    }

    [Test]
    public async Task NonWeightFilesOverTheTotalCap_AreRefusedBeforeAnyIsRequested()
    {
        using var hub = Repo();
        foreach (var name in new[]
                 {
                     "tokenizer.json",
                     "vocab.json",
                     "merges.txt",
                     "special_tokens_map.json",
                     "added_tokens.json"
                 })
        {
            hub.Files[name] = Bytes("{}");
            hub.DeclaredSizes[name] = 60 * 1024 * 1024;
        }

        await AssertRefusedAsync(hub, IssueCode.FileTooLarge);

        AssertEx.False(hub.Requests.Any(static request => request.Uri.AbsolutePath.Contains("/resolve/", StringComparison.Ordinal)));
    }

    [Test]
    public async Task AFileThatDoesNotMatchItsPublishedHash_IsRefused()
    {
        using var hub = Repo();
        hub.PublishedSha["tokenizer.json"] = SafetensorsHubFake.Sha256(Bytes("something else"));
        await AssertRefusedAsync(hub, IssueCode.FileMismatch);
    }

    [Test]
    public async Task AFileShorterThanDeclared_IsRefused()
    {
        using var hub = Repo();
        hub.DeclaredSizes["tokenizer.json"] = hub.Files["tokenizer.json"].Length + 10;
        await AssertRefusedAsync(hub, IssueCode.FileMismatch);
    }

    [Test]
    public async Task AFileTheHubFailsToServe_IsUnreachable()
    {
        using var hub = Repo();
        hub.Override = static request => request.RequestUri!.AbsolutePath.EndsWith("/tokenizer.json", StringComparison.Ordinal) ? new HttpResponseMessage(HttpStatusCode.BadGateway) : null;
        await AssertRefusedAsync(hub, IssueCode.Unreachable);
    }

    [Test]
    public async Task AMultimodalArchitecture_IsRefused()
    {
        using var hub = Repo(architecture: "Qwen2VLForConditionalGeneration", modelType: "qwen2_vl");

        var report = await AssertRefusedAsync(hub, IssueCode.UnsupportedConfig);

        AssertEx.Contains(report.Refusals.Single().Message, "Multimodal models are not supported yet");
    }

    [Test]
    public async Task ARepoWithoutATokenizer_IsRefused()
    {
        using var hub = Repo();
        hub.Files.Remove("tokenizer.json");
        await AssertRefusedAsync(hub, IssueCode.NoTokenizer);
    }

    [Test]
    public async Task AnUnlistedQuantization_IsRefused()
    {
        using var hub = Repo(configExtra: ",\"quantization_config\":{\"quant_method\":\"bitsandbytes\",\"load_in_4bit\":true}");
        await AssertRefusedAsync(hub, IssueCode.UnsupportedQuantization);
    }

    /// <summary>A compressed-tensors group that is null or a scalar, with no top-level format, is a refusal, not a failed inspect.</summary>
    [Test]
    [Arguments("null")]
    [Arguments("\"int4\"")]
    public async Task ACompressedTensorsGroupThatIsNotAnObject_IsRefused(string group)
    {
        using var hub = Repo(configExtra: ",\"quantization_config\":{\"quant_method\":\"compressed-tensors\",\"config_groups\":{\"group_0\":" + group + "}}");
        await AssertRefusedAsync(hub, IssueCode.UnsupportedQuantization);
    }

    [Test]
    public async Task AnUnreadableGpu_IsRefused()
    {
        using var hub = Repo();
        await AssertRefusedAsync(hub, IssueCode.GpuUnavailable, inspector: Inspector(hub, capability: "garbage"));
    }

    [Test]
    public async Task AModelThatCannotFitEvenAtTheFloor_IsRefused()
    {
        using var hub = Repo();
        hub.Weights["model.safetensors"] = 40_000_000_000;
        await AssertRefusedAsync(hub, IssueCode.TooLarge);
    }

    [Test]
    [Arguments("model+1.safetensors")]
    [Arguments("model (1).safetensors")]
    [Arguments("model..1.safetensors")]
    public async Task AWeightNameTheEngineDoesNotAccept_IsRefusedAsSuch_NotAsAPathEscape(string weightName)
    {
        using var hub = Repo();
        hub.Weights.Clear();
        hub.Weights[weightName] = 2_600_000_000;

        var report = await AssertRefusedAsync(hub, IssueCode.BadWeights);

        AssertEx.Contains(Why(report)!, "a file name the engine does not accept", StringComparison.Ordinal);
    }

    private static string Join<T>(IEnumerable<T> values) =>
        string.Join(',', values);

    private static string? Why(VllmCustomModelReport report) =>
        report.Refusals.Count > 0 ? report.Refusals[0].Message : null;

    private static async Task<VllmCustomModelReport> AssertRefusedAsync(SafetensorsHubFake hub, IssueCode code, string? repoId = null, string? revision = null,
        VllmCustomModelInspector? inspector = null)
    {
        var report = await (inspector ?? Inspector(hub)).InspectAsync(repoId ?? hub.RepoId, revision, CancellationToken.None);

        AssertEx.False(report.IsAccepted);
        AssertEx.Null(report.Definition);
        AssertEx.Equal(code, report.Refusals.Single().Code, report.Refusals.Single().Message);
        AssertEx.Equal(0, hub.WeightRequests, "No refusal ever requests a weight file.");
        return report;
    }
}
