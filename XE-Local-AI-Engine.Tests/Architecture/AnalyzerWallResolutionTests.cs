namespace XE_Local_AI_Engine.Tests.Architecture;

using System.Reflection;
using System.Xml.Linq;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     Proves the analyzer wall from what the compiler got: the <c>xe-analyzer-wall.txt</c> that the
///     <c>XeAnalyzerWallEvidence</c> target (Directory.Build.targets) writes per project after CoreCompile.
/// </summary>
/// <remarks>
///     A name predicate decides which projects get Meziantou and BannedApiAnalyzers, and a Configuration condition
///     decides whether analyzers run at all; a policy-only edit to either changes no source a test reads. Only evidence
///     stamped with the latest solution build's id (Directory.Solution.targets) counts, so a project that build skipped,
///     a project-only build or a RID publish is not read as current; missing or ambiguous evidence is red.
/// </remarks>
[Category(TestCategories.Unit)]
public sealed class AnalyzerWallResolutionTests
{
    private const string EvidenceFileName = "xe-analyzer-wall.txt";

    private const string SolutionBuildFileName = "xe-solution-build.txt";

    /// <summary>The solution projects built without Meziantou and BannedApiAnalyzers, each with its reason.</summary>
    private static readonly Dictionary<string, string> TestAndToolingProjects = new(StringComparer.Ordinal)
    {
        ["XE-Local-AI-Engine.AI.Agent.Tests"] = "test project",
        ["XE-Local-AI-Engine.AppHost"] = "Aspire development orchestrator; never shipped",
        ["XE-Local-AI-Engine.Cli.Tests"] = "test project",
        ["XE-Local-AI-Engine.Client.Persistence.Tests"] = "test project",
        ["XE-Local-AI-Engine.Client.Testing"] = "test support library",
        ["XE-Local-AI-Engine.Testing.FakeDocker"] = "test double server",
        ["XE-Local-AI-Engine.Testing.FakeOpenAiGateway"] = "test double server",
        ["XE-Local-AI-Engine.Tests"] = "test project",
        ["XE-Local-AI-Engine.Tests.E2ETests"] = "test project"
    };

    private static readonly Dictionary<string, string> RequiredProperties = new(StringComparer.Ordinal)
    {
        ["TreatWarningsAsErrors"] = "true",
        ["AnalysisMode"] = "All",
        ["AnalysisLevel"] = "latest",
        ["EnforceCodeStyleInBuild"] = "true",
        ["EnableNETAnalyzers"] = "true"
    };

    private static readonly string[] AllowedNoWarn = ["CS1591", "CS1573", "CS1572"];

    /// <summary>Tokens CoreCompile appends to NoWarn itself; the repository contributes none of them.</summary>
    private static readonly string[] SdkNoWarn = ["1701", "1702", "8002"];

    /// <summary>Project to the extra NoWarn tokens it may carry; retiring one passes.</summary>
    private static readonly Dictionary<string, string[]> ProjectNoWarn = new(StringComparer.Ordinal)
    {
        ["XE-Local-AI-Engine.Providers.CodexOAuth"] = ["OPENAI001"]
    };

    private static readonly string[] EveryProjectAnalyzers = ["SonarAnalyzer.CSharp"];

    /// <summary>The C# BannedApiAnalyzers assembly holds the analyzer that reports RS0030; the shared one only its base.</summary>
    private static readonly string[] ProductionAnalyzers =
        ["Meziantou.Analyzer", "Microsoft.CodeAnalysis.BannedApiAnalyzers", "Microsoft.CodeAnalysis.CSharp.BannedApiAnalyzers"];

    [Test]
    public void EveryProject_CompiledBehindTheAnalyzerPolicy()
    {
        var problems = new List<string>();
        var evidence = ReadEvidence(problems);

        foreach (var project in evidence)
        {
            problems.AddRange(PolicyProblems(project));
            problems.AddRange(EveryProjectAnalyzers.Where(analyzer => !project.Analyzers.Contains(analyzer))
                                                   .Select(analyzer => $"{project.Name}: analyzer {analyzer} did not reach the compiler"));
        }

        AssertEx.True(evidence.Count > 0, "No project evidence was read; the solution file lists no C# project.");
        AssertEx.True(problems.Count == 0, Report("The analyzer policy did not reach the compiler", problems));
    }

    [Test]
    public void EveryProductionProject_CompiledWithMeziantouBannedApiAndBannedSymbols()
    {
        var problems = new List<string>();
        var bannedSymbols = Path.GetFullPath(RepositoryPaths.Combine("BannedSymbols.txt"));
        var production = ReadEvidence(problems).Where(project => !TestAndToolingProjects.ContainsKey(project.Name)).ToList();

        foreach (var project in production)
        {
            problems.AddRange(ProductionAnalyzers.Where(analyzer => !project.Analyzers.Contains(analyzer))
                                                 .Select(analyzer => $"{project.Name}: analyzer {analyzer} did not reach the compiler"));
            if (!project.AdditionalFiles.Contains(bannedSymbols))
            {
                problems.Add($"{project.Name}: {bannedSymbols} is not an additional file, so BannedApiAnalyzers bans nothing");
            }
        }

        AssertEx.True(production.Count >= 20, $"Expected at least twenty production projects; read {production.Count}.");
        AssertEx.True(problems.Count == 0, Report("A production project compiled outside the full analyzer wall", problems));
    }

    [Test]
    public void TheProjectsWithoutMeziantou_AreExactlyTheReasonedTestAndToolingList()
    {
        var problems = new List<string>();
        var evidence = ReadEvidence(problems);
        var without = evidence.Where(project => !project.Analyzers.Contains("Meziantou.Analyzer"))
                              .Select(project => project.Name)
                              .ToHashSet(StringComparer.Ordinal);

        problems.AddRange(without.Where(name => !TestAndToolingProjects.ContainsKey(name))
                                 .Select(name => $"{name}: built without Meziantou, but not in the reasoned test/tooling list"));
        problems.AddRange(TestAndToolingProjects.Where(entry => !without.Contains(entry.Key) || string.IsNullOrWhiteSpace(entry.Value))
                                                .Select(entry => $"{entry.Key}: listed as test/tooling, but not a solution project built without Meziantou, or without a reason"));

        AssertEx.True(problems.Count == 0, Report("The test/tooling set drifted from its reasoned list", problems));
    }

    private static IEnumerable<string> PolicyProblems(ProjectEvidence project)
    {
        string Property(string name) => project.Properties.GetValueOrDefault(name, string.Empty);

        foreach (var required in RequiredProperties)
        {
            if (!string.Equals(Property(required.Key), required.Value, StringComparison.OrdinalIgnoreCase))
            {
                yield return $"{project.Name}: {required.Key} is '{Property(required.Key)}', not '{required.Value}'";
            }
        }

        foreach (var name in new[] { "RunAnalyzers", "RunAnalyzersDuringBuild" })
        {
            if (string.Equals(Property(name).Trim(), "false", StringComparison.OrdinalIgnoreCase))
            {
                yield return $"{project.Name}: {name} is false, so the compiler skipped every analyzer";
            }
        }

        if (!string.IsNullOrWhiteSpace(Property("WarningsNotAsErrors")))
        {
            yield return $"{project.Name}: WarningsNotAsErrors is '{Property("WarningsNotAsErrors")}'";
        }

        var allowed = AllowedNoWarn.Concat(ProjectNoWarn.GetValueOrDefault(project.Name, [])).Concat(SdkNoWarn);
        var extra = Property("NoWarn").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                                      .Except(allowed, StringComparer.OrdinalIgnoreCase)
                                      .ToList();
        if (extra.Count > 0)
        {
            yield return $"{project.Name}: NoWarn adds {string.Join(", ", extra)}";
        }
    }

    /// <summary>The latest solution build's evidence of every C# project the solution lists, in this assembly's configuration.</summary>
    private static List<ProjectEvidence> ReadEvidence(List<string> problems)
    {
        var configuration = typeof(AnalyzerWallResolutionTests).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()?.Configuration;
        if (!string.Equals(configuration, "Release", StringComparison.Ordinal))
        {
            Skip.Test($"The analyzer wall is a Release property: this assembly is {configuration ?? "unconfigured"}, and Debug skips build-time analyzers on purpose (Directory.Build.targets).");
        }

        var stamp = RepositoryPaths.Combine("obj", configuration!, SolutionBuildFileName);
        var buildId = File.Exists(stamp) ? File.ReadAllText(stamp).Trim() : string.Empty;
        AssertEx.True(buildId.Length > 0, $"{stamp} is missing or empty; build the solution in {configuration}.");

        var evidence = new List<ProjectEvidence>();
        var projects = XDocument.Load(RepositoryPaths.Combine("XE-Local-AI-Engine.slnx"))
                                .Descendants("Project")
                                .Select(project => ((string?)project.Attribute("Path"))?.Replace('\\', '/'))
                                .Where(path => path is not null && path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase));

        foreach (var path in projects)
        {
            var name = Path.GetFileNameWithoutExtension(path!);
            var obj = RepositoryPaths.Combine(Path.GetDirectoryName(path!) ?? string.Empty, "obj", configuration!);
            var files = Directory.Exists(obj) ? Directory.GetFiles(obj, EvidenceFileName, SearchOption.AllDirectories) : [];
            var current = files.Select(file => Parse(name, file)).Where(project => project.BuildId == buildId).ToList();
            if (current.Count != 1)
            {
                problems.Add($"{name}: expected one {EvidenceFileName} from the latest solution build under {obj}, found {current.Count} of {files.Length}; build the solution in {configuration}");
                continue;
            }

            evidence.Add(current[0]);
        }

        return evidence;
    }

    private static ProjectEvidence Parse(string name, string file)
    {
        var project = new ProjectEvidence { Name = name };
        foreach (var line in File.ReadAllLines(file))
        {
            var parts = line.Split('|', 2);
            var value = parts.ElementAtOrDefault(1) ?? string.Empty;
            switch (parts[0])
            {
                case "build":
                    project.BuildId = value;
                    break;
                case "analyzer":
                    project.Analyzers.Add(value);
                    break;
                case "additional":
                    project.AdditionalFiles.Add(Path.GetFullPath(value));
                    break;
                case "property":
                    var property = value.Split('=', 2);
                    project.Properties[property[0]] = property.ElementAtOrDefault(1) ?? string.Empty;
                    break;
            }
        }

        return project;
    }

    private static string Report(string headline, List<string> problems) =>
        $"{headline}:{Environment.NewLine}{string.Join(Environment.NewLine, problems)}";

    private sealed class ProjectEvidence
    {
        public required string Name { get; init; }

        public string BuildId { get; set; } = string.Empty;

        public HashSet<string> Analyzers { get; } = new(StringComparer.Ordinal);

        public HashSet<string> AdditionalFiles { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, string> Properties { get; } = new(StringComparer.Ordinal);
    }
}
