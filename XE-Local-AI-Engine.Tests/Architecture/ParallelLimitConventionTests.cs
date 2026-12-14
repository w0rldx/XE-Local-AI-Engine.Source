namespace XE_Local_AI_Engine.Tests.Architecture;

using System.Text.RegularExpressions;
using XE_Local_AI_Engine.Tests.Architecture.Support;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     Keeps the parallel cap of eight on the in-process host test assemblies, and nothing overriding it: a class-level limiter
///     or <c>ClearParallelLimiter</c> takes precedence and reopens TUnit's 4 × cores default.
/// </summary>
[Category(TestCategories.Unit)]
public sealed partial class ParallelLimitConventionTests
{
    /// <summary>Every solution test project is capped unless excluded here with its reason.</summary>
    private static string[] CappedProjects() =>
        SolutionTestProjects.Except(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["XE-Local-AI-Engine.AI.Agent.Tests"] = "Starts no in-process web host (it references only AI.Agent and Providers.Abstractions), so the default width costs no host RSS.",
            ["XE-Local-AI-Engine.Tests.E2ETests"] = "Opt-in Playwright suite outside the backend gate; its test bases carry their own class-level browser limiters by design.",
            ["XE-Local-AI-Engine.Client.Testing"] = "Shared support library, not a test assembly: it runs no tests.",
            ["XE-Local-AI-Engine.Testing.FakeDocker"] = "Fixture app, not a test assembly: it runs no tests.",
            ["XE-Local-AI-Engine.Testing.FakeOpenAiGateway"] = "Fixture app, not a test assembly: it runs no tests."
        });

    [GeneratedRegex(@"\[assembly:\s*ParallelLimiter<[A-Za-z_.]*AssemblyParallelLimit>\]")]
    private static partial Regex AssemblyCap();

    [GeneratedRegex(@"public int Limit => 8;")]
    private static partial Regex LimitOfEight();

    [GeneratedRegex(@"ParallelLimiter(Attribute)?<")]
    private static partial Regex ClassOrMethodLimiter();

    public static IEnumerable<Func<string>> CappedProjectNames() =>
        CappedProjects().Select(project => (Func<string>)(() => project));

    [Test]
    [MethodDataSource(nameof(CappedProjectNames))]
    public void TheAssembly_CapsParallelTestsAtEight(string project)
    {
        var source = SourceCommentStripper.StripComments(File.ReadAllText(RepositoryPaths.Combine(project, "AssemblyParallelLimit.cs")));

        AssertEx.True(AssemblyCap().IsMatch(source),
            $"{project}/AssemblyParallelLimit.cs lost its [assembly: ParallelLimiter<AssemblyParallelLimit>]: a bare host run would start 4 × cores tests at once.");
        AssertEx.True(LimitOfEight().IsMatch(source), $"{project}/AssemblyParallelLimit.cs no longer caps at eight; raise it only with a new RSS measurement.");
    }

    [Test]
    public void NoTest_OverridesTheAssemblyCap()
    {
        var offenders = new List<string>();
        foreach (var project in CappedProjects())
        {
            foreach (var file in Directory.EnumerateFiles(RepositoryPaths.Combine(project), "*.cs", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(RepositoryPaths.Root, file).Replace('\\', '/');
                if (relative.Contains("/bin/", StringComparison.Ordinal) || relative.Contains("/obj/", StringComparison.Ordinal)
                                                                         || relative.EndsWith("/AssemblyParallelLimit.cs", StringComparison.Ordinal) ||
                                                                         relative.EndsWith("/ParallelLimitConventionTests.cs", StringComparison.Ordinal))
                {
                    continue;
                }

                var source = SourceCommentStripper.StripComments(File.ReadAllText(file));
                if (ClassOrMethodLimiter().IsMatch(source) || source.Contains("ClearParallelLimiter", StringComparison.Ordinal))
                {
                    offenders.Add(relative);
                }
            }
        }

        AssertEx.Empty(offenders, $"A class or method limiter takes precedence over the assembly cap. Offenders: {string.Join(", ", offenders)}");
    }
}
