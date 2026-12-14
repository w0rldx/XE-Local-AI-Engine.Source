namespace XE_Local_AI_Engine.Client.Services.Benchmarks;

/// <summary>The judging modes a policy may name. A missing mode selects pointwise judging.</summary>
public static class BenchmarkJudgePolicyModes
{
    public const string Pointwise = "pointwise";
    public const string Pairwise = "pairwise";

    internal const string ProjectRejudgeRequired = "A pairwise project must be re-judged as a whole.";

    public static string Normalize(string? mode) =>
        string.IsNullOrWhiteSpace(mode) ? Pointwise : mode;
}
