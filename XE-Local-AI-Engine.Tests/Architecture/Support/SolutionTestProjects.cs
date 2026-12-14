namespace XE_Local_AI_Engine.Tests.Architecture.Support;

using System.Xml.Linq;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     The test and test-support projects the solution file lists, for the guards that judge test code. A guard
///     scans all of them except the ones it excludes by name, each with its reason.
/// </summary>
/// <remarks>
///     A hand-kept list let a project added to the solution escape a guard without anyone deciding that; deriving
///     the list enrolls it the day it is added, and leaving it out takes a written exclusion.
/// </remarks>
internal static class SolutionTestProjects
{
    /// <summary>
    ///     The project directory names that sit under a <c>/Tests/</c> solution folder or are named as test code
    ///     (<see cref="EnforcedSourceFiles.IsProduction" /> is false), sorted.
    /// </summary>
    internal static string[] All() =>
        XDocument.Load(RepositoryPaths.Combine("XE-Local-AI-Engine.slnx"))
                 .Descendants("Project")
                 .Select(project => new
                 {
                     Path = (string?)project.Attribute("Path"),
                     UnderTests = project.Ancestors("Folder")
                                         .Select(folder => (string?)folder.Attribute("Name"))
                                         .Any(name => name is not null && name.StartsWith("/Tests/", StringComparison.Ordinal))
                 })
                 .Where(project => project.Path is not null && project.Path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                 .Select(project => new
                 {
                     Name = Path.GetFileNameWithoutExtension(project.Path!.Replace('\\', '/')),
                     project.UnderTests
                 })
                 .Where(project => project.UnderTests || !EnforcedSourceFiles.IsProduction($"{project.Name}/"))
                 .Select(project => project.Name)
                 .Order(StringComparer.Ordinal)
                 .ToArray();

    /// <summary>
    ///     <see cref="All" /> minus <paramref name="exclusions" /> (project name to reason). An exclusion without a
    ///     reason, or naming no solution test project, throws: a stale one would hide a rename.
    /// </summary>
    internal static string[] Except(IReadOnlyDictionary<string, string> exclusions)
    {
        var all = All();

        var stale = exclusions.Keys.Where(project => !all.Contains(project, StringComparer.Ordinal)).ToList();
        var unreasoned = exclusions.Where(exclusion => string.IsNullOrWhiteSpace(exclusion.Value)).Select(exclusion => exclusion.Key).ToList();

        if (stale.Count > 0 || unreasoned.Count > 0)
        {
            throw new InvalidOperationException($"Exclusions naming no test project in XE-Local-AI-Engine.slnx: [{string.Join(", ", stale)}]; "
                                                + $"exclusions without a reason: [{string.Join(", ", unreasoned)}].");
        }

        return [.. all.Where(project => !exclusions.ContainsKey(project))];
    }
}
