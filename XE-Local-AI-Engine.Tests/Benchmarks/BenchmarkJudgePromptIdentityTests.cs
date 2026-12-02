namespace XE_Local_AI_Engine.Tests.Benchmarks;

using System.Security.Cryptography;
using System.Text;
using XE_Local_AI_Engine.Client.Services.Benchmarks;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>Pins every judge prompt and output schema TEXT to the version constant that names it.</summary>
/// <remarks>
///     The texts are hashed nowhere at runtime (not in the policy hash, not in the judge execution key), so a wording change
///     that does not bump its constant puts verdicts asked two different questions into one cohort. <see cref="KnownPairs" />
///     records every shipped (version, SHA-256 of the UTF-8 text) pair per text. Rows are only ever ADDED: an edit bumps the
///     constant and appends its new pair, leaving the old one as history.
/// </remarks>
[Category(TestCategories.Unit)]
public sealed class BenchmarkJudgePromptIdentityTests
{
    /// <summary>Text id to its shipped version-to-hash pairs, oldest first. Append; never edit or delete a pair.</summary>
    private static readonly Dictionary<string, Dictionary<int, string>> KnownPairs = new(StringComparer.Ordinal)
    {
        ["judge.prompt.complete"] = new()
        {
            {
                3, "6ae3c3e58ef78bbd46afccc57ef8aec116f9735f316f54563a88d364f7acc2a9"
            }
        },
        ["judge.prompt.truncated"] = new()
        {
            {
                3, "3feabdafc7d33db0393d78c66cf851e186a5926bd3730466d31a5bd52bc31d1d"
            }
        },
        ["judge.prompt.incomplete"] = new()
        {
            {
                3, "316393f091d75900deff9e673ebcf54ca443464547c24a7f08848246100219e8"
            }
        },
        ["judge.schema.json"] = new()
        {
            {
                2, "cf0b7c7660d6d3a6bcdf27f18b5788bb2084ddeb21b2c6611426eb07ae04517f"
            }
        },
        ["judge.schema.responseFormat"] = new()
        {
            {
                2, "53809d14de7cd04bc04bfaad30a0f5779a40d12c42c7c690c7bc361073c4eb11"
            }
        },
        ["pairwise.prompt.complete"] = new()
        {
            {
                1, "9d47993ef460cecc874a09788f456e9ee841db7d82c41488f4dc1966a3e43d3c"
            }
        },
        ["pairwise.prompt.truncated"] = new()
        {
            {
                1, "7684a6c6e437ac1f67c0538d970e9f8c193963d1a149ecdeff33adaae97dc86e"
            }
        },
        ["pairwise.schema.json"] = new()
        {
            {
                1, "83c08006595aee1c07d517b8535570d3ae859ea895db51e7e9b80b993ae89d9d"
            }
        },
        ["pairwise.schema.responseFormat"] = new()
        {
            {
                1, "04b269206b546f5f4e7a729b0d60482aae9e3499e2f5bb5dd9a46c1484a0ad5f"
            }
        }
    };

    [Test]
    public void EveryJudgeTextMatchesAShippedPairForItsCurrentVersion()
    {
        const string prompt = nameof(BenchmarkJudgePolicyVersions.PromptVersion);
        const string schema = nameof(BenchmarkJudgePolicyVersions.OutputSchemaVersion);
        const string pairwisePrompt = nameof(BenchmarkJudgePolicyVersions.PairwisePromptVersion);
        const string pairwiseSchema = nameof(BenchmarkJudgePolicyVersions.PairwiseOutputSchemaVersion);
        var failures = new List<string>();

        Check(failures, "judge.prompt.complete", BenchmarkJudgePromptV2.SystemPromptFor(primaryOutputTruncated: false),
            BenchmarkJudgePolicyVersions.PromptVersion, prompt);
        Check(failures, "judge.prompt.truncated", BenchmarkJudgePromptV2.SystemPromptFor(primaryOutputTruncated: true),
            BenchmarkJudgePolicyVersions.PromptVersion, prompt);
        Check(failures, "judge.prompt.incomplete", BenchmarkJudgePromptV2.SystemPromptFor(primaryOutputTruncated: false, primaryOutputIncomplete: true),
            BenchmarkJudgePolicyVersions.PromptVersion, prompt);
        Check(failures, "judge.schema.json", BenchmarkJudgeOutputSchemaV2.Json, BenchmarkJudgePolicyVersions.OutputSchemaVersion, schema);
        Check(failures, "judge.schema.responseFormat", BenchmarkJudgeOutputSchemaV2.ResponseFormatJson, BenchmarkJudgePolicyVersions.OutputSchemaVersion,
            schema);
        Check(failures, "pairwise.prompt.complete", BenchmarkPairwisePromptV1.SystemPromptFor(anyAnswerTruncated: false),
            BenchmarkJudgePolicyVersions.PairwisePromptVersion, pairwisePrompt);
        Check(failures, "pairwise.prompt.truncated", BenchmarkPairwisePromptV1.SystemPromptFor(anyAnswerTruncated: true),
            BenchmarkJudgePolicyVersions.PairwisePromptVersion, pairwisePrompt);
        Check(failures, "pairwise.schema.json", BenchmarkPairwiseOutputSchemaV1.Json, BenchmarkJudgePolicyVersions.PairwiseOutputSchemaVersion,
            pairwiseSchema);
        Check(failures, "pairwise.schema.responseFormat", BenchmarkPairwiseOutputSchemaV1.ResponseFormatJson,
            BenchmarkJudgePolicyVersions.PairwiseOutputSchemaVersion, pairwiseSchema);

        AssertEx.Empty(failures, string.Join(Environment.NewLine, failures));
    }

    private static void Check(List<string> failures, string text, string value, int version, string constant)
    {
        var sha = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
        var known = KnownPairs.GetValueOrDefault(text) ?? [];
        if (known.TryGetValue(version, out var recorded) && string.Equals(recorded, sha, StringComparison.Ordinal))
        {
            return;
        }

        failures.Add(recorded is not null
            ? $"'{text}' changed (SHA-256 {sha}) but {nameof(BenchmarkJudgePolicyVersions)}.{constant} is still {version}: bump {constant} and add the new pair {{ <new version>, \"{sha}\" }} under \"{text}\" in {nameof(KnownPairs)}."
            : $"'{text}' at {nameof(BenchmarkJudgePolicyVersions)}.{constant} = {version} has no recorded pair: add {{ {version}, \"{sha}\" }} under \"{text}\" in {nameof(KnownPairs)}, keeping the older pairs.");
    }
}
