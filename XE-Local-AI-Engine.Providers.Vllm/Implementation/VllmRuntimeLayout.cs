namespace XE_Local_AI_Engine.Providers.Vllm.Implementation;

using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Python;

/// <summary>
///     Where the managed vLLM runtime lives: <c>vllm-runtime/</c> under the machine-global runtime cache, holding the venv,
///     its staged and parked copies, the redirected caches and the installed record, plus the sibling lock file.
/// </summary>
/// <remarks>
///     The lock file sits beside the tree, never inside it, so Remove can delete the whole tree while the lock inode stays:
///     a new inode at the same path would hand out a second holder (ADR 0016 §3).
/// </remarks>
internal sealed class VllmRuntimeLayout
{
    internal const string ProfileId = "vllm";
    internal const string ProjectFileName = "pyproject.toml";
    internal const string LockfileName = "uv.lock";
    internal const string StateFileName = "installed-vllm-runtime.json";

    /// <summary>Bump when the environment's shape changes without its lockfile changing; a mismatch means an update is required.</summary>
    internal const int ProfileRevision = 1;

    private const string PublishedScriptsDirectoryName = "vllm-scripts";
    private const string RepositoryScriptsRelativePath = "tools/vllm";

    /// <param name="runtimeCacheRoot">The machine-global runtime cache (<see cref="RuntimeCacheDirectory.Resolve()" /> in production).</param>
    public VllmRuntimeLayout(string runtimeCacheRoot, string scriptsDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runtimeCacheRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(scriptsDirectory);
        Root = Path.Combine(runtimeCacheRoot, "vllm-runtime");
        LockPath = Path.Combine(runtimeCacheRoot, "vllm-runtime.lock");
        ScriptsDirectory = scriptsDirectory;
    }

    public string Root { get; }

    public string LockPath { get; }

    public string ScriptsDirectory { get; }

    /// <summary>The uv project directory of the adopted runtime: the copied project files and the <c>.venv</c> beside them.</summary>
    public string VenvDirectory => Path.Combine(Root, "venv");

    public string StagingDirectory => Path.Combine(Root, "venv.staging");

    public string BackupDirectory => Path.Combine(Root, "venv.backup");

    public string WorkDirectory => Path.Combine(Root, ".work");

    public string CacheDirectory => Path.Combine(Root, "cache");

    public string StatePath => Path.Combine(Root, StateFileName);

    /// <summary>The adopted tree's own copy of its record, written into staging before the swap: the record names the live tree only while both match.</summary>
    public string TreeStatePath => TreeStatePathIn(VenvDirectory);

    public string InterpreterPath => InterpreterIn(VenvDirectory);

    public string ShippedProjectPath => Path.Combine(ScriptsDirectory, ProjectFileName);

    public string ShippedLockfilePath => Path.Combine(ScriptsDirectory, LockfileName);

    /// <summary>Digest directories, separate from the bundled environment.</summary>
    public string VersionsDirectory => Path.Combine(Root, "versions");

    public string Project(string? versionId)
    {
        if (versionId is null)
        {
            return VenvDirectory;
        }

        return VllmProfile.IsDigest(versionId)
            ? Path.Combine(VersionsDirectory, versionId)
            : throw new InvalidDataException("Invalid vLLM installation identity.");
    }

    public string Cache(string name, string? interpreter = null)
    {
        var project = interpreter is null ? null : Directory.GetParent(interpreter)?.Parent?.Parent;
        if (project?.Parent?.FullName == VersionsDirectory && VllmProfile.IsDigest(project.Name))
        {
            return Path.Combine(CacheDirectory, project.Name, name);
        }

        return Path.Combine(CacheDirectory, name);
    }

    public static string TreeStatePathIn(string projectDirectory)
    {
        return Path.Combine(projectDirectory, StateFileName);
    }

    public static string InterpreterIn(string projectDirectory)
    {
        return ManagedPythonToolchain.VenvInterpreterPath(Path.Combine(projectDirectory, ".venv"));
    }

    public static VllmRuntimeLayout Default()
    {
        return new VllmRuntimeLayout(RuntimeCacheDirectory.Resolve(), ResolveScriptsDirectory());
    }

    /// <summary>The shipped <c>pyproject.toml</c> + <c>uv.lock</c>: beside the executable when published, else <c>tools/vllm</c> in the working tree.</summary>
    /// <remarks>Mirrors <c>TrainingRuntimeLayout.ResolveScriptsDirectory</c>: the repo root is outside the publish glob, so the walk is the dev fallback.</remarks>
    public static string ResolveScriptsDirectory()
    {
        var published = Path.Combine(AppContext.BaseDirectory, PublishedScriptsDirectoryName);
        if (File.Exists(Path.Combine(published, LockfileName)))
        {
            return published;
        }

        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, RepositoryScriptsRelativePath);
            if (File.Exists(Path.Combine(candidate, LockfileName)))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        // Nothing found: the published path, so the missing-lockfile row names where a shipped install looks.
        return published;
    }
}
