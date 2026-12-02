namespace XE_Local_AI_Engine.Tests.Vllm;

using System.Text.Json;
using XE_Local_AI_Engine.Client.Services.Vllm.Catalog;
using XE_Local_AI_Engine.Client.Services.Vllm.CustomModels;
using XE_Local_AI_Engine.Tests.Testing;
using static VllmCustomModelTestData;
using ManifestFile = Client.Services.Vllm.CustomModels.VllmCustomModelDefinition.ManifestFile;

/// <summary>A custom model's definition: derived ids, the repo grammar, the entry it serves as, and the structural versus row-level refusals.</summary>
[Category(TestCategories.Unit)]
public sealed class VllmCustomModelDefinitionTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Test]
    public void DeriveId_IsTheReadableSlugPlusAHashOfTheLowercasedRepo()
    {
        var expectedHash = Sha256("qwen/qwen3-4b-awq")[..8];

        var id = VllmCustomModelDefinition.DeriveId("Qwen/Qwen3-4B-AWQ");

        AssertEx.Equal("custom-qwen3-4b-awq-" + expectedHash, id);
        AssertEx.Equal(id, VllmCustomModelDefinition.DeriveId("qwen/QWEN3-4b-awq"), "the repo id is case-insensitive on the Hub");
        AssertEx.True(VllmCustomModelDefinition.IsCustomId(id));
        AssertEx.NotEqual(id, VllmCustomModelDefinition.DeriveId("Other/Qwen3-4B-AWQ"));
    }

    [Test]
    [Arguments("org/Model.v2_Instruct", "custom-model-v2-instruct-")]
    [Arguments("org/a", "custom-a-")]
    [Arguments("org/Qwen2.5-1.5B-Instruct", "custom-qwen2-5-1-5b-instruct-")]
    [Arguments("org/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.bbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", "custom-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa-")]
    [Arguments("org/x__1", "custom-x-1-")]
    public void TheSlug_CollapsesSeparators_AndIsCutTo40WithoutATrailingDash(string repo, string expectedPrefix)
    {
        var id = VllmCustomModelDefinition.DeriveId(repo);

        AssertEx.True(id.StartsWith(expectedPrefix, StringComparison.Ordinal) && id.Length == expectedPrefix.Length + 8, id);
        AssertEx.True(VllmCustomModelDefinition.IsCustomId(id) && id.Length <= VllmCustomModelDefinition.MaxIdLength, id);
    }

    [Test]
    [Arguments("custom-demo")]
    [Arguments("custom-Qwen3-0123abcd")]
    [Arguments("custom--qwen3-0123abcd")]
    [Arguments("custom-qwen3-0123abcg")]
    [Arguments("custom-qwen3-0123abcd-")]
    [Arguments("xcustom-qwen3-0123abcd")]
    [Arguments("custom-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa-0123abcd")]
    [Arguments(null)]
    public void OnlyTheExactPattern_IsACustomId(string? id) =>
        AssertEx.False(VllmCustomModelDefinition.IsCustomId(id));

    [Test]
    [Arguments("a--b/c")]
    [Arguments("a/b--c")]
    [Arguments("_a/b")]
    [Arguments("a/.b")]
    [Arguments("a/b?c")]
    [Arguments("a/b/c")]
    [Arguments("a/../b")]
    [Arguments("noslash")]
    public void TheRepoGrammar_RefusesFlatteningCollisionsAndUnsafeShapes(string repo)
    {
        AssertEx.False(VllmCustomModelDefinition.IsValidRepo(repo));
        _ = AssertEx.Throws<ArgumentException>(() => VllmCustomModelDefinition.DeriveId(repo));
    }

    [Test]
    public void TheRepoGrammar_CapsEachSegmentAt96Characters()
    {
        AssertEx.True(VllmCustomModelDefinition.IsValidRepo("org/" + new string('a', 96)));
        AssertEx.False(VllmCustomModelDefinition.IsValidRepo("org/" + new string('a', 97)));
        AssertEx.False(VllmCustomModelDefinition.IsValidRepo(new string('a', 97) + "/model"));
    }

    [Test]
    public void ToEntry_CarriesTheEffectiveSettings_WithoutEngineSampling_AndSurvivesAJsonRoundTrip()
    {
        var definition = Definition();

        var entry = definition.ToEntry();

        AssertEx.Equal(definition.Id, entry.Id);
        AssertEx.Equal("Qwen/Qwen3-4B-AWQ", entry.DisplayName);
        AssertEx.Equal(definition.Repo, entry.Repo);
        AssertEx.Equal(definition.Revision, entry.Revision);
        AssertEx.Equal("apache-2.0", entry.License);
        AssertEx.Equal(definition.Manifest.Sum(static file => file.SizeBytes), entry.ApproxDownloadBytes);
        AssertEx.Equal(new Version(8, 0), entry.MinComputeCapability);
        AssertEx.Equal(16384, entry.MaxModelLen);
        AssertEx.Equal(4, entry.MaxNumSeqs);
        AssertEx.Equal(7.5, entry.GpuMemoryGiB);
        AssertEx.Equal(VllmToolParser.Hermes, entry.ToolParser);
        AssertEx.Equal(VllmReasoningParser.Qwen3, entry.ReasoningParser);
        AssertEx.Equal(VllmModelCapabilities.Tools | VllmModelCapabilities.Reasoning | VllmModelCapabilities.ThinkingSwitch | VllmModelCapabilities.ThinkingBudgetCandidate,
            entry.Capabilities);
        AssertEx.Equal(VllmServeSwitches.None, entry.Switches);
        AssertEx.Null(entry.Sampling);

        var copy = AssertEx.NotNull(JsonSerializer.Deserialize<VllmCustomModelDefinition>(JsonSerializer.Serialize(definition, Json), Json));
        AssertEx.Equal(entry, copy.ToEntry());
        AssertEx.Equal(2_600_000_000L, copy.WeightBytes());
        AssertEx.Equal(definition.ToKvShape(), copy.ToKvShape());
    }

    [Test]
    public void AMissingMember_DeserializesToAnInvalidRow_NotAnUnreadableDocument()
    {
        var json = JsonSerializer.Serialize(Definition() with
        {
            Capabilities = null!
        }, Json).Replace(",\"capabilities\":null", "", StringComparison.Ordinal);
        var copy = AssertEx.NotNull(JsonSerializer.Deserialize<VllmCustomModelDefinition>(json.Replace("\"maxNumSeqs\":4,", "", StringComparison.Ordinal), Json));

        AssertEx.Null(copy.ValidateStructure());
        AssertEx.NotNull(copy.ValidateRow());
        _ = AssertEx.Throws<InvalidOperationException>(() => copy.ToEntry());
    }

    [Test]
    public void TheManifestDigest_IsOrderIndependent_AndCoversNameSizeAndSha256()
    {
        var manifest = Definition().Manifest;
        var digest = VllmCustomModelDefinition.ComputeManifestDigest(manifest);

        AssertEx.Equal(digest, VllmCustomModelDefinition.ComputeManifestDigest(manifest.Reverse()));
        AssertEx.NotEqual(digest, VllmCustomModelDefinition.ComputeManifestDigest([
            .. manifest.Skip(1), manifest[0] with
            {
                SizeBytes = manifest[0].SizeBytes + 1
            }
        ]));
        AssertEx.NotEqual(digest, VllmCustomModelDefinition.ComputeManifestDigest([
            .. manifest.Skip(1), manifest[0] with
            {
                Sha256 = Sha256("other")
            }
        ]));
    }

    [Test]
    public void EachStructuralViolation_IsReported()
    {
        var valid = Definition();
        AssertEx.Null(valid.ValidateStructure());
        AssertEx.Null(valid.ValidateRow());

        VllmCustomModelDefinition[] broken =
        [
            valid with
            {
                Repo = "a--b/c"
            },
            valid with
            {
                Id = VllmCustomModelDefinition.DeriveId("Qwen/Qwen3-8B")
            },
            valid with
            {
                Id = "custom-demo"
            },
            valid with
            {
                Revision = new string('A', 40)
            },
            valid with
            {
                Revision = "main"
            },
            valid with
            {
                Revision = null!
            },
            valid with
            {
                Manifest = null!
            },
            valid with
            {
                Manifest = [.. valid.Manifest, File("../escape.json", 1, "Config")]
            },
            valid with
            {
                Manifest = [.. valid.Manifest, File("sub/config.json", 1, "Config")]
            },
            valid with
            {
                Manifest = [.. valid.Manifest, File(".hidden", 1, "Config")]
            },
            valid with
            {
                Manifest = [.. valid.Manifest, File("a..b", 1, "Config")]
            },
            valid with
            {
                Manifest = [.. valid.Manifest, File("CONFIG.json", 1, "Config")]
            }
        ];

        foreach (var definition in broken)
        {
            AssertEx.NotNull(definition.ValidateStructure(), $"{definition.Id} {definition.Repo} {definition.Revision}");
        }

        // A catalog repo is the store's row-level check: a later catalog may adopt an added repo.
        AssertEx.Null(Definition("RedHatAI/Qwen3.5-9B-NVFP4").ValidateStructure());
    }

    [Test]
    public void EachRowViolation_IsReported_AndBlocksToEntry()
    {
        var valid = Definition();
        var weights = valid.Manifest[^1];
        VllmCustomModelDefinition[] broken =
        [
            WithManifest(valid, weights with
            {
                Sha256 = "not-a-hash"
            }),
            WithManifest(valid, weights with
            {
                Sha256 = weights.Sha256.ToUpperInvariant()
            }),
            WithManifest(valid, weights with
            {
                SizeBytes = 0
            }),
            WithManifest(valid, weights with
            {
                Role = "Pickle"
            }),
            WithManifest(valid, weights with
            {
                Role = "2"
            }),
            WithManifest(valid, weights with
            {
                Role = "Config"
            }),
            valid with
            {
                ManifestDigest = Sha256("other")
            },
            valid with
            {
                Quantization = "Mxfp4"
            },
            valid with
            {
                Quantization = "6"
            },
            valid with
            {
                Architecture = ""
            },
            valid with
            {
                MinComputeCapability = "7.5"
            },
            valid with
            {
                MinComputeCapability = "ampere"
            },
            valid with
            {
                NativeMaxContext = 256,
                MaxModelLen = 256
            },
            valid with
            {
                MaxModelLen = 511
            },
            valid with
            {
                MaxModelLen = valid.NativeMaxContext + 1
            },
            valid with
            {
                MaxNumSeqs = 0
            },
            valid with
            {
                MaxNumSeqs = 65
            },
            valid with
            {
                KvBytesPerToken = 0
            },
            valid with
            {
                KvBytesPerToken = -1
            },
            valid with
            {
                SlidingKvBytesPerToken = 4096,
                SlidingWindow = 0
            },
            valid with
            {
                GpuMemoryGiB = 0
            },
            valid with
            {
                GpuMemoryGiB = double.PositiveInfinity
            },
            valid with
            {
                HostRamGiB = 0
            },
            valid with
            {
                ToolParser = "pythonic"
            },
            valid with
            {
                ReasoningParser = "deepseek_r1"
            },
            valid with
            {
                Capabilities = ["Tools", "Telepathy"]
            },
            valid with
            {
                Capabilities = ["Tools", "Vision"]
            },
            valid with
            {
                ToolParser = null
            },
            valid with
            {
                ReasoningParser = null
            },
            valid with
            {
                Capabilities = ["Tools", "Reasoning"]
            },
            valid with
            {
                Capabilities = ["Tools", "ThinkingSwitch"]
            },
            valid with
            {
                Capabilities = ["ThinkingBudgetCandidate"]
            },
            valid with
            {
                Switches = ["Turbo"]
            },
            valid with
            {
                Capabilities = null!
            }
        ];

        foreach (var definition in broken)
        {
            AssertEx.Null(definition.ValidateStructure());
            AssertEx.NotNull(definition.ValidateRow());
            _ = AssertEx.Throws<InvalidOperationException>(() => definition.ToEntry());
        }
    }

    [Test]
    public void AChatOnlyDefinition_WithoutParsersOrCapabilities_IsValid() =>
        AssertEx.Equal(VllmModelCapabilities.None, (Definition() with
        {
            ToolParser = null,
            ReasoningParser = null,
            Capabilities = []
        }).ToEntry().Capabilities);

    private static VllmCustomModelDefinition WithManifest(VllmCustomModelDefinition definition, ManifestFile weights)
    {
        ManifestFile[] manifest = [.. definition.Manifest.SkipLast(1), weights];
        return definition with
        {
            Manifest = manifest,
            ManifestDigest = VllmCustomModelDefinition.ComputeManifestDigest(manifest)
        };
    }
}
