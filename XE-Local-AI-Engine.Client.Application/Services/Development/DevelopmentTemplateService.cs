namespace XE_Local_AI_Engine.Client.Services.Development;

using Microsoft.Extensions.Options;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.AgentHome;
using XE_Local_AI_Engine.Client.Services.AgentHome.Implementation;
using XE_Local_AI_Engine.Client.Services.Workspace;
using XE_Local_AI_Engine.Client.Services.Workspace.Implementation;
using XE_Local_AI_Engine.Providers.Abstractions;

/// <summary>
///     Creates a new Development repository from a template the operator already has on this host.
/// </summary>
/// <remarks>
///     A template is an ordinary Git repository, never a scaffolding engine: <c>clone</c> → drop <c>.git</c> →
///     <c>init</c> → one initial commit, with no token substitution or renaming, and any substitution added later
///     runs here in the engine before the initial commit, never as the agent's first task. <c>git worktree</c> is not
///     an option, because a worktree shares the template's object store, which would make every managed worktree a
///     child of the template's repository and leave an inherited <c>origin</c> a stray push can land in.
/// </remarks>
public sealed class DevelopmentTemplateService
{
    private readonly INodeDataDirectory _dataDirectory;
    private readonly DevelopmentOptions _options;
    private readonly IDevelopmentTemplateStore _templateStore;

    public DevelopmentTemplateService(IDevelopmentTemplateStore templateStore,
        INodeDataDirectory dataDirectory,
        IOptions<DevelopmentOptions> options)
    {
        ArgumentNullException.ThrowIfNull(dataDirectory);
        _dataDirectory = dataDirectory;
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value;
        ArgumentNullException.ThrowIfNull(templateStore);
        _templateStore = templateStore;
    }

    public async Task<IReadOnlyList<DevelopmentTemplateReference>> ListTemplatesAsync(CancellationToken cancellationToken = default)
    {
        var templates = await _templateStore.ListAsync(cancellationToken);
        var references = new List<DevelopmentTemplateReference>(templates.Count);
        foreach (var template in templates)
        {
            // A template lives on the host and can be moved or deleted behind the registry's back, so availability is
            // probed rather than assumed — the same treatment registered repositories get.
            var availability = await ProbeAvailabilityAsync(template.HostPath, cancellationToken);
            references.Add(new DevelopmentTemplateReference
            {
                Id = template.Id.ToString(),
                Alias = template.Alias,
                Availability = availability
            });
        }

        return references;
    }

    public async Task<DevelopmentTemplateReference> AddTemplateAsync(string templateAlias,
        string hostPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(templateAlias);
        var canonical = DevelopmentWorkspaceSecurity.CanonicalRepositoryRoot(hostPath);
        await EnsureGitTopLevelAsync(canonical, cancellationToken);
        var available = await ReadHeadAsync(canonical, cancellationToken) is not null;
        var template = await _templateStore.AddAsync(templateAlias.Trim(), canonical, cancellationToken);
        return new DevelopmentTemplateReference
        {
            Id = template.Id.ToString(),
            Alias = template.Alias,
            Availability = available ? "Available" : "Unavailable"
        };
    }

    /// <summary>Throws <see cref="DevelopmentNotFoundException" /> when no template has that id.</summary>
    public async Task RemoveTemplateAsync(Guid templateId, CancellationToken cancellationToken = default)
    {
        if (!await _templateStore.RemoveAsync(templateId, cancellationToken))
        {
            throw new DevelopmentNotFoundException($"Development template '{templateId}' was not found.");
        }
    }

    public async Task<DevelopmentTemplateMaterializationResult> CreateFromTemplateAsync(Guid templateId,
        string destinationPath,
        string repositoryAlias,
        string baseBranch,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryAlias);
        EnsureSafeBranch(baseBranch);

        var template = await _templateStore.GetAsync(templateId, cancellationToken);
        var templateRoot = DevelopmentWorkspaceSecurity.CanonicalRepositoryRoot(template.HostPath);
        await EnsureGitTopLevelAsync(templateRoot, cancellationToken);

        var alias = SelectedFolderResolver.ValidateRegistration(repositoryAlias, destinationPath);
        var destination = ResolveDestination(destinationPath, templateRoot);
        var existing = Directory.Exists(destination);
        var parent = existing ? destination : Path.GetDirectoryName(destination)!;
        var staging = Path.Combine(parent, $".xe-template-{Guid.NewGuid():N}");
        var repository = Path.Combine(staging, "repository");
        if (Path.Exists(staging) || PathContainment.IsLink(staging))
        {
            throw new DevelopmentWorkspaceSecurityException("The template staging directory is already in use.");
        }

        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(staging);
        }
        else
        {
            Directory.CreateDirectory(staging, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        try
        {
            var templateCommit = await MaterializeAsync(templateRoot, repository, template.Alias, baseBranch, cancellationToken);
            await EnsureGitTopLevelAsync(DevelopmentWorkspaceSecurity.CanonicalRepositoryRoot(repository), cancellationToken);
            var id = await _templateStore.RegisterMaterializationAsync(alias,
                destination,
                template,
                templateCommit,
                () => Publish(repository, staging, destination, existing),
                cancellationToken);
            return new DevelopmentTemplateMaterializationResult
            {
                Repository = new DevelopmentRepositoryReference
                {
                    Id = id.ToString(),
                    Alias = alias,
                    Availability = "Available"
                },
                TemplateAlias = template.Alias,
                TemplateCommit = templateCommit
            };
        }
        catch (SelectedFolderAliasConflictException exception)
        {
            throw new SelectedFolderConflictException($"A selected folder with alias '{alias}' is already registered.", exception);
        }
        finally
        {
            if (!HasLinkedComponent(staging))
            {
                StandaloneGitClone.TryDelete(staging);
            }
        }
    }

    private static void Publish(string repository, string staging, string destination, bool existing)
    {
        if (HasLinkedComponent(repository) || HasLinkedComponent(destination))
        {
            throw new DevelopmentWorkspaceSecurityException("The destination path cannot traverse a symbolic link.");
        }

        if (!existing)
        {
            Directory.Move(repository, destination);
            return;
        }

        // Preserve the supplied directory and its permissions. Never overwrite an entry or remove the destination.
        if (Directory.EnumerateFileSystemEntries(destination).Any(entry => !PathContainment.PathsEqual(entry, staging)))
        {
            throw new DevelopmentWorkspaceSecurityException("The destination directory is no longer empty.");
        }

        foreach (var entry in new DirectoryInfo(repository).GetFileSystemInfos().OrderBy(static entry => string.Equals(entry.Name, ".git", StringComparison.Ordinal)))
        {
            var target = Path.Combine(destination, entry.Name);
            if (entry is DirectoryInfo directory)
            {
                directory.MoveTo(target);
            }
            else
            {
                File.Move(entry.FullName, target);
            }
        }
    }

    /// <summary>
    ///     The materialization sequence. Every step is a separate bounded process and a non-zero exit stops the sequence, so a
    ///     partially cloned tree never reaches <c>git init</c>.
    /// </summary>
    private async Task<string> MaterializeAsync(string templateRoot,
        string destination,
        string templateAlias,
        string baseBranch,
        CancellationToken cancellationToken)
    {
        var git = new HostGitRunner(_options.TemplateMaterializationTimeoutSeconds);
        var parent = Path.GetDirectoryName(destination)
                     ?? throw new DevelopmentWorkspaceSecurityException("The destination path has no parent directory.");

        // Transport, flags and the standalone assertion are shared with the managed workspace via StandaloneGitClone.
        // file:// is mandatory: on a plain local path git ignores --depth and hardlinks the whole object store.
        var clone = await git.RunAsync(parent,
            AgentHomeGit.Arguments([.. StandaloneGitClone.Arguments(templateRoot, destination)]),
            cancellationToken);
        EnsureGitSuccess(clone, "The template could not be cloned.");

        if (!StandaloneGitClone.IsStandalone(destination))
        {
            throw new DevelopmentWorkspaceSecurityException("The template clone did not produce a standalone Git directory.");
        }

        var templateCommit = await ReadHeadAsync(destination, cancellationToken)
                             ?? throw new DevelopmentTemplateMaterializationException("The template has no resolvable HEAD commit.");

        // Dropping .git severs the template: the inherited origin, its history and any shared object state go with it.
        // The managed workspace must not do this — it detaches onto the base commit, or its patch cannot apply.
        StandaloneGitClone.Delete(Path.Combine(destination, ".git"));

        var init = await git.RunAsync(destination,
            AgentHomeGit.Arguments("init", "--initial-branch", baseBranch),
            cancellationToken);
        EnsureGitSuccess(init, "The materialized repository could not be initialized.");

        var add = await git.RunAsync(destination,
            AgentHomeGit.Arguments("add", "-A", "--", "."),
            cancellationToken);
        EnsureGitSuccess(add, "The materialized repository contents could not be staged.");

        // Identity is supplied per command rather than written into the new repository's config: the operator's own
        // may be unset here, and a commit failing for that leaves a HEADless repository that breaks far from the cause.
        var commit = await git.RunAsync(destination,
            AgentHomeGit.Arguments("-c", $"user.name={CommitAuthorName}",
                "-c", $"user.email={CommitAuthorEmail}",
                "commit", "--no-gpg-sign",
                "-m", $"Initial commit from template {templateAlias} @ {templateCommit}"),
            cancellationToken);
        EnsureGitSuccess(commit, "The materialized repository initial commit could not be created.");
        return templateCommit;
    }

    /// <summary>
    ///     Resolves and validates the operator-chosen destination. It must be a fresh directory outside node data and
    ///     outside the template.
    /// </summary>
    private string ResolveDestination(string destinationPath, string templateRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        if (destinationPath.Any(char.IsControl) || !Path.IsPathFullyQualified(destinationPath))
        {
            throw new DevelopmentWorkspaceSecurityException("The destination must be an absolute path.");
        }

        if (destinationPath.StartsWith("//", StringComparison.Ordinal) || destinationPath.StartsWith(@"\\", StringComparison.Ordinal))
        {
            throw new DevelopmentWorkspaceSecurityException("Network destination paths are not supported for Development execution.");
        }

        var destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destinationPath));
        if (HasLinkedComponent(destination))
        {
            throw new DevelopmentWorkspaceSecurityException("The destination path cannot traverse a symbolic link.");
        }

        if (Directory.Exists(destination) && Directory.EnumerateFileSystemEntries(destination).Any())
        {
            throw new DevelopmentWorkspaceSecurityException("The destination directory already exists and is not empty.");
        }

        if (File.Exists(destination))
        {
            throw new DevelopmentWorkspaceSecurityException("The destination path is an existing file.");
        }

        // A project created by the user is a user artifact. Node data is where the engine's own managed
        // worktrees and runtime state live, and it is deleted and rebuilt on the engine's terms.
        if (IsWithin(destination, Path.TrimEndingDirectorySeparator(Path.GetFullPath(_dataDirectory.Root))))
        {
            throw new DevelopmentWorkspaceSecurityException("A Development project created from a template cannot live inside the node data directory.");
        }

        if (IsWithin(destination, templateRoot) || IsWithin(templateRoot, destination))
        {
            throw new DevelopmentWorkspaceSecurityException("The destination must not be inside the template, or contain it.");
        }

        var parent = Path.GetDirectoryName(destination);
        if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
        {
            throw new DevelopmentWorkspaceSecurityException("The destination's parent directory does not exist.");
        }

        return destination;
    }

    private async Task<string?> ReadHeadAsync(string templateRoot, CancellationToken cancellationToken)
    {
        var git = new HostGitRunner(_options.TemplateMaterializationTimeoutSeconds);
        var head = await git.RunAsync(templateRoot,
            AgentHomeGit.Arguments("rev-parse", "--verify", "HEAD^{commit}"),
            cancellationToken);
        return head.ExitCode == 0 ? head.StandardOutput.Trim() : null;
    }

    private async Task<string> ProbeAvailabilityAsync(string hostPath, CancellationToken cancellationToken)
    {
        try
        {
            var canonical = DevelopmentWorkspaceSecurity.CanonicalRepositoryRoot(hostPath);
            await EnsureGitTopLevelAsync(canonical, cancellationToken);
            return await ReadHeadAsync(canonical, cancellationToken) is not null ? "Available" : "Unavailable";
        }
        catch (Exception exception) when (exception is DevelopmentWorkspaceSecurityException
                                              or DirectoryNotFoundException
                                              or IOException
                                              or UnauthorizedAccessException)
        {
            return "Unavailable";
        }
    }

    private async Task EnsureGitTopLevelAsync(string canonicalRoot, CancellationToken cancellationToken)
    {
        var git = new HostGitRunner(_options.TemplateMaterializationTimeoutSeconds);
        var result = await git.RunAsync(canonicalRoot,
            AgentHomeGit.Arguments("rev-parse", "--show-toplevel"),
            cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new DevelopmentWorkspaceSecurityException("The template must be a Git repository root.");
        }

        var topLevel = Path.TrimEndingDirectorySeparator(Path.GetFullPath(result.StandardOutput.Trim()));
        if (!PathContainment.PathsEqual(topLevel, canonicalRoot))
        {
            throw new DevelopmentWorkspaceSecurityException("The template must be the canonical Git repository root.");
        }
    }

    /// <summary>
    ///     Mirrors <c>DevelopmentWorkspaceProvider.ValidateBaseBranch</c>: the branch name becomes a literal argument
    ///     and later has to resolve as <c>refs/heads/{branch}</c> when the managed worktree is created.
    /// </summary>
    private static void EnsureSafeBranch(string baseBranch)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseBranch);
        if (baseBranch[0] == '-'
            || baseBranch.Contains("..", StringComparison.Ordinal)
            || baseBranch.Contains("@{", StringComparison.Ordinal)
            || baseBranch.Any(char.IsControl)
            || baseBranch.Any(char.IsWhiteSpace))
        {
            throw new DevelopmentWorkspaceSecurityException("The base branch is not a safe Git branch name.");
        }
    }

    private static bool HasLinkedComponent(string path) =>
        PathContainment.HasLinkBelow(Path.GetPathRoot(path)!, path);

    private static bool IsWithin(string candidate, string root) =>
        PathContainment.PathsEqual(candidate, root) || PathContainment.IsUnderRoot(candidate, root);

    private static void EnsureGitSuccess(HostGitResult result, string message)
    {
        if (result.ExitCode != 0)
        {
            throw new DevelopmentTemplateMaterializationException(message);
        }
    }

    private const string CommitAuthorName = "XE Local AI Engine";
    private const string CommitAuthorEmail = "development@xe-local-ai-engine.invalid";
}
