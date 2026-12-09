namespace XE_Local_AI_Engine.Client.Services.Development.Implementation;

using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Unicode;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using XE_Local_AI_Engine.Client.Common;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.AgentHome.Implementation;

internal sealed partial class TrustedDevelopmentHostApplyPort : IDevelopmentHostApplyPort
{
    /// <summary>
    ///     The operator settings re-pinned on the command line, with the words passed on; <see langword="null" /> means
    ///     an absolute path. They decide whether a CRLF checkout reads as clean and what the status check calls untracked.
    /// </summary>
    private static readonly Dictionary<string, string[]?> OperatorConfigKeys = new(StringComparer.Ordinal)
    {
        ["core.autocrlf"] = ["input"],
        ["core.eol"] = ["lf", "crlf", "native"],
        ["core.safecrlf"] = ["warn"],
        ["core.excludesFile"] = null
    };

    /// <summary>The keys that take any git boolean besides their own words; git itself converts the value.</summary>
    private static readonly string[] BooleanConfigKeys = ["core.autocrlf", "core.safecrlf"];

    /// <summary>The scopes git reads <c>safe.directory</c> from; a repository-local entry never grants trust.</summary>
    private static readonly string[] ProtectedScopes = ["system", "global", "command"];

    private static readonly IReadOnlyDictionary<string, string> NoEnvironment = new Dictionary<string, string>(StringComparer.Ordinal);

    private readonly IDevelopmentArtifactBlobStore _blobStore;
    private readonly ILogger<TrustedDevelopmentHostApplyPort> _logger;
    private readonly IReadOnlyDictionary<string, string> _operatorEnvironment;
    private readonly DevelopmentOptions _options;

    public TrustedDevelopmentHostApplyPort(IDevelopmentArtifactBlobStore blobStore,
        IOptions<DevelopmentOptions> options,
        ILogger<TrustedDevelopmentHostApplyPort> logger)
        : this(blobStore, options, logger, NoEnvironment)
    {
    }

    /// <summary>
    ///     Test seam: <paramref name="operatorEnvironment" /> is layered over the inherited environment of every Git
    ///     this port starts, standing in for the operator's own without touching the test host's process environment.
    /// </summary>
    internal TrustedDevelopmentHostApplyPort(IDevelopmentArtifactBlobStore blobStore,
        IOptions<DevelopmentOptions> options,
        ILogger<TrustedDevelopmentHostApplyPort> logger,
        IReadOnlyDictionary<string, string> operatorEnvironment)
    {
        ArgumentNullException.ThrowIfNull(blobStore);
        _blobStore = blobStore;
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value;
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        ArgumentNullException.ThrowIfNull(operatorEnvironment);
        _operatorEnvironment = operatorEnvironment;
    }

    public async Task<DevelopmentHostApplyState> InspectAsync(DevelopmentApprovedApplySubject subject,
        string repositoryRoot,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subject);
        var state = await ResolveAsync(subject, repositoryRoot, cancellationToken);
        return state.State;
    }

    public async Task ApplyAsync(DevelopmentApprovedApplySubject subject,
        string repositoryRoot,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subject);
        var before = await ResolveAsync(subject, repositoryRoot, cancellationToken);
        if (before.State != DevelopmentHostApplyState.UnappliedBaseUnchanged)
        {
            throw new DevelopmentInvalidTransitionException("The trusted host repository is not at the exact approved unapplied base.");
        }

        var apply = await RunGitAsync(before.RepositoryRoot,
            before.OperatorConfig,
            ["apply", "--index", "--whitespace=error-all", "-"],
            before.Patch,
            cancellationToken);
        if (apply.ExitCode != 0)
        {
            throw new InvalidOperationException("The exact approved Development patch could not be applied to the trusted host repository.");
        }

        var after = await ResolveAsync(subject, repositoryRoot, cancellationToken);
        if (after.State != DevelopmentHostApplyState.ExactApprovedResultPresent)
        {
            throw new InvalidOperationException("The trusted host repository did not reach the exact approved result after apply.");
        }
    }

    private async Task<ResolvedApplyState> ResolveAsync(DevelopmentApprovedApplySubject subject,
        string repositoryRoot,
        CancellationToken cancellationToken)
    {
        ValidateSubject(subject);
        var canonicalRoot = DevelopmentWorkspaceSecurity.CanonicalRepositoryRoot(repositoryRoot);
        if (!string.Equals(DevelopmentWorkspaceSecurity.RepositoryIdentityHash(canonicalRoot),
                subject.RepositoryIdentityHash,
                StringComparison.OrdinalIgnoreCase))
        {
            return new ResolvedApplyState
            {
                State = DevelopmentHostApplyState.Ambiguous,
                RepositoryRoot = canonicalRoot,
                Patch = ReadOnlyMemory<byte>.Empty,
                OperatorConfig = []
            };
        }

        var patch = await ReadArtifactAsync(subject.ProjectId,
            subject.PatchArtifactId,
            subject.PatchArtifactReference,
            subject.PatchHash,
            subject.PatchByteCount,
            cancellationToken);
        _ = await ReadArtifactAsync(subject.ProjectId,
            subject.ManifestArtifactId,
            subject.ManifestArtifactReference,
            subject.ManifestHash,
            subject.ManifestByteCount,
            cancellationToken);

        if (await ReadOperatorConfigAsync(canonicalRoot, cancellationToken) is not { } config)
        {
            return new ResolvedApplyState
            {
                State = DevelopmentHostApplyState.Ambiguous,
                RepositoryRoot = canonicalRoot,
                Patch = patch,
                OperatorConfig = []
            };
        }

        var topLevel = await RunGitAsync(canonicalRoot, config, ["rev-parse", "--show-toplevel"], null, cancellationToken);
        var branch = await RunGitAsync(canonicalRoot, config, ["symbolic-ref", "--quiet", "--short", "HEAD"], null, cancellationToken);
        var head = await RunGitAsync(canonicalRoot, config, ["rev-parse", "--verify", "HEAD^{commit}"], null, cancellationToken);
        if (topLevel.ExitCode != 0
            || branch.ExitCode != 0
            || head.ExitCode != 0
            || topLevel.StandardOutputText is not { } topLevelText
            || !PathEquals(canonicalRoot, topLevelText.Trim())
            || !string.Equals(branch.StandardOutputText?.Trim(), subject.BaseBranch, StringComparison.Ordinal)
            || head.StandardOutputText is not { } headText
            || !string.Equals(headText.Trim(), subject.BaseCommit, StringComparison.OrdinalIgnoreCase))
        {
            return new ResolvedApplyState
            {
                State = DevelopmentHostApplyState.Ambiguous,
                RepositoryRoot = canonicalRoot,
                Patch = patch,
                OperatorConfig = config
            };
        }

        var resultTree = await RunGitAsync(canonicalRoot, config, ["write-tree"], null, cancellationToken);
        var unstaged = await RunGitAsync(canonicalRoot, config, ["diff", "--quiet", "--", "."], null, cancellationToken);
        if (resultTree.ExitCode == 0
            && unstaged.ExitCode == 0
            && string.Equals(resultTree.StandardOutputText?.Trim(), subject.ExpectedResultHash, StringComparison.OrdinalIgnoreCase))
        {
            var appliedPatch = await RunGitAsync(canonicalRoot,
                config,
                ["diff", "--cached", "--binary", "--full-index", "--no-ext-diff", "HEAD", "--", "."],
                null,
                cancellationToken);
            if (appliedPatch.ExitCode == 0
                && string.Equals(Hash(appliedPatch.StandardOutput), subject.PatchHash, StringComparison.OrdinalIgnoreCase))
            {
                return new ResolvedApplyState
                {
                    State = DevelopmentHostApplyState.ExactApprovedResultPresent,
                    RepositoryRoot = canonicalRoot,
                    Patch = patch,
                    OperatorConfig = config
                };
            }
        }

        var status = await RunGitAsync(canonicalRoot, config, ["status", "--porcelain=v1", "--untracked-files=all"], null, cancellationToken);
        if (status.ExitCode != 0 || status.StandardOutput.Length != 0)
        {
            return new ResolvedApplyState
            {
                State = DevelopmentHostApplyState.Ambiguous,
                RepositoryRoot = canonicalRoot,
                Patch = patch,
                OperatorConfig = config
            };
        }

        var check = await RunGitAsync(canonicalRoot,
            config,
            ["apply", "--check", "--whitespace=error-all", "-"],
            patch,
            cancellationToken);
        return new ResolvedApplyState
        {
            State = check.ExitCode == 0
                ? DevelopmentHostApplyState.UnappliedBaseUnchanged
                : DevelopmentHostApplyState.Ambiguous,
            RepositoryRoot = canonicalRoot,
            Patch = patch,
            OperatorConfig = config
        };
    }

    private async Task<ReadOnlyMemory<byte>> ReadArtifactAsync(Guid projectId,
        Guid artifactId,
        string opaqueReference,
        string expectedHash,
        long expectedByteCount,
        CancellationToken cancellationToken)
    {
        var expectedReference = string.Concat(projectId.ToString("N"), "/", artifactId.ToString("N"));
        if (!string.Equals(opaqueReference, expectedReference, StringComparison.Ordinal))
        {
            throw new DevelopmentInvalidTransitionException("The approved artifact reference is not the engine-owned opaque key.");
        }

        var read = await _blobStore.ReadAsync(projectId,
            artifactId,
            expectedHash,
            expectedByteCount,
            cancellationToken);
        if (read.Status != DevelopmentArtifactReadStatus.Found)
        {
            throw new DevelopmentInvalidTransitionException($"The approved artifact failed immutable verification ({read.Status}).");
        }

        return read.Content;
    }

    /// <summary>
    ///     The operator's line-ending and ignore settings, read WITHOUT the hardening and returned as <c>-c</c> pairs, or
    ///     <see langword="null" /> when a read failed and the repository state cannot be judged.
    /// </summary>
    /// <remarks>
    ///     The cut also drops these keys: Git for Windows sets <c>core.autocrlf=true</c> in its system file, and without
    ///     it a clean CRLF checkout reads as modified and the approved LF patch stops applying. <c>git config --get</c>
    ///     executes nothing, so this read reopens nothing. Exit 1 is "unset"; a value git or the allow-list rejects is
    ///     logged, never passed, and a value that is not UTF-8 fails the read. The cut drops <c>safe.directory</c> too: the protected entries are replayed verbatim, in
    ///     order, so the installed git decides ownership itself (wiki reference 04, §2.2).
    /// </remarks>
    private async Task<IReadOnlyList<string>?> ReadOperatorConfigAsync(string repositoryRoot, CancellationToken cancellationToken)
    {
        var pins = new List<string>();
        foreach (var (key, allowed) in OperatorConfigKeys)
        {
            var read = await StartGitAsync(repositoryRoot,
                allowed is null ? ["config", "--get", "--type=path", key] : ["config", "--get", key],
                NoEnvironment,
                null,
                cancellationToken);
            if (read.ExitCode == 1)
            {
                continue;
            }

            if (read.ExitCode != 0 || read.StandardOutputText is not { } value)
            {
                return null;
            }

            var accepted = AcceptedValue(value.TrimEnd('\r', '\n'), allowed);
            if (accepted is null && BooleanConfigKeys.Contains(key, StringComparer.Ordinal))
            {
                accepted = await ReadGitBooleanAsync(repositoryRoot, key, cancellationToken);
            }

            if (accepted is null)
            {
                LogOperatorConfigDropped(_logger, key);
                continue;
            }

            pins.Add("-c");
            pins.Add(string.Concat(key, "=", accepted));
        }

        var grants = await StartGitAsync(repositoryRoot,
            ["config", "--null", "--show-scope", "--get-all", "safe.directory"],
            NoEnvironment,
            null,
            cancellationToken);
        if (grants.ExitCode is not (0 or 1) || grants.StandardOutputText is not { } grantText)
        {
            return null;
        }

        // Scope NUL value NUL, in git's order. No --type=path: it fails on a value-less reset; git expands ~ on replay.
        // One argument per entry, so nothing escapes the -c value: git splits at the first '=' and a value holds no NUL.
        var fields = grantText.Split('\0');
        for (var index = 0; index + 1 < fields.Length; index += 2)
        {
            if (ProtectedScopes.Contains(fields[index], StringComparer.Ordinal))
            {
                pins.Add("-c");
                pins.Add("safe.directory=" + fields[index + 1]);
            }
        }

        return pins;
    }

    /// <summary>
    ///     <c>true</c> or <c>false</c> as git converts the key's value, or <see langword="null" /> when git reads no
    ///     boolean there: an implicit true and any nonzero integer are git's true.
    /// </summary>
    private async Task<string?> ReadGitBooleanAsync(string repositoryRoot, string key, CancellationToken cancellationToken)
    {
        var read = await StartGitAsync(repositoryRoot, ["config", "--get", "--type=bool", key], NoEnvironment, null, cancellationToken);
        return read.ExitCode == 0 ? read.StandardOutputText?.Trim() : null;
    }

    /// <summary>The value as it is passed on, or <see langword="null" /> when it is outside the key's allow-list.</summary>
    private static string? AcceptedValue(string value, string[]? allowed)
    {
        if (allowed is not null)
        {
            return Array.Find(allowed, candidate => string.Equals(candidate, value, StringComparison.OrdinalIgnoreCase));
        }

        return Path.IsPathFullyQualified(value) && !value.Any(char.IsControl) ? value : null;
    }

    /// <summary>
    ///     Runs one Git command under the same hardened <c>-c</c> vector and configuration cut the other host Git
    ///     launchers use, with the operator's re-pinned settings from <see cref="ReadOperatorConfigAsync" />.
    /// </summary>
    /// <remarks>
    ///     The pins keep the recomputed <c>PatchHash</c> equal to the evidence service's and stop a repository-local
    ///     <c>core.fsmonitor</c>; <see cref="AgentHomeGitHardening.Environment" /> stops a filter or textconv driver
    ///     DEFINED in the operator's global or system file. The re-pinned keys touch the worktree only, never the hash inputs.
    /// </remarks>
    private Task<GitBytesResult> RunGitAsync(string workingDirectory,
        IReadOnlyList<string> operatorConfig,
        IReadOnlyList<string> arguments,
        ReadOnlyMemory<byte>? standardInput,
        CancellationToken cancellationToken) =>
        StartGitAsync(workingDirectory,
            AgentHomeGit.Arguments([.. operatorConfig, .. arguments]),
            AgentHomeGitHardening.Environment,
            standardInput,
            cancellationToken);

    private async Task<GitBytesResult> StartGitAsync(string workingDirectory,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string> hardening,
        ReadOnlyMemory<byte>? standardInput,
        CancellationToken cancellationToken)
    {
#pragma warning disable S4036 // Git is the code-owned executable and must resolve cross-platform through the controlled PATH.
        var startInfo = new ProcessStartInfo
        {
            FileName = AgentHomeGit.Executable,
#pragma warning restore S4036
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = standardInput is not null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        // This port runs against repositoryRoot, the operator's registered repository, not the managed workspace, so
        // the engine-side .git/config rewrite deliberately does not run here. See RunGitAsync's remarks for the pins.
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        foreach (var (name, value) in _operatorEnvironment)
        {
            startInfo.Environment[name] = value;
        }

        foreach (var (name, value) in hardening)
        {
            startInfo.Environment[name] = value;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(_options.MaxAttemptDurationSeconds));
        using var process = new Process
        {
            StartInfo = startInfo
        };
        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException("The trusted Development host Git command could not be started.");
            }
        }
        catch (Win32Exception exception)
        {
            throw new InvalidOperationException("The trusted Development host Git command could not be started.", exception);
        }

        try
        {
            if (standardInput is { } input)
            {
                await process.StandardInput.BaseStream.WriteAsync(input, timeout.Token);
                process.StandardInput.Close();
            }

            var outputTask = ReadBoundedAsync(process.StandardOutput.BaseStream, _options.MaxPatchBytes, timeout.Token);
            var errorTask = ReadBoundedAsync(process.StandardError.BaseStream, _options.MaxCommandOutputBytes, timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            return new GitBytesResult
            {
                ExitCode = process.ExitCode,
                StandardOutput = await outputTask,
                StandardError = await errorTask
            };
        }
        catch
        {
            ProcessTermination.TryKill(process);
            throw;
        }
    }

    private static async Task<byte[]> ReadBoundedAsync(Stream stream, int maxBytes, CancellationToken cancellationToken)
    {
        var buffer = new byte[81920];
        using var output = new MemoryStream();
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                return output.ToArray();
            }

            if (output.Length + read > maxBytes)
            {
                throw new InvalidDataException("The trusted Development host Git output exceeded its configured bound.");
            }

            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
    }

    private static void ValidateSubject(DevelopmentApprovedApplySubject subject)
    {
        if (subject.PatchArtifactId == Guid.Empty
            || subject.ManifestArtifactId == Guid.Empty
            || string.IsNullOrWhiteSpace(subject.SubjectHash)
            || string.IsNullOrWhiteSpace(subject.RepositoryIdentityHash)
            || string.IsNullOrWhiteSpace(subject.BaseBranch)
            || string.IsNullOrWhiteSpace(subject.ExpectedResultHash)
            || subject.PatchByteCount <= 0
            || subject.ManifestByteCount <= 0)
        {
            throw new DevelopmentInvalidTransitionException("The approved apply subject is incomplete.");
        }
    }

    [LoggerMessage(EventId = 4840, Level = LogLevel.Warning,
        Message = "The operator's git setting {Key} holds a value the trusted apply does not pass on; it is ignored for this apply.")]
    private static partial void LogOperatorConfigDropped(ILogger logger, string key);

    private static string Hash(ReadOnlySpan<byte> content) =>
        Convert.ToHexString(SHA256.HashData(content));

    private static bool PathEquals(string first, string second) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(first)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(second)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private sealed record ResolvedApplyState
    {
        public required DevelopmentHostApplyState State { get; init; }

        public required string RepositoryRoot { get; init; }

        public required ReadOnlyMemory<byte> Patch { get; init; }

        public required IReadOnlyList<string> OperatorConfig { get; init; }
    }

    private sealed record GitBytesResult
    {
        public required int ExitCode { get; init; }

        public required byte[] StandardOutput { get; init; }

        public required byte[] StandardError { get; init; }

        /// <summary>
        ///     The output as UTF-8, or <see langword="null" /> when it is not valid UTF-8: a lossy decode could replay a
        ///     <c>safe.directory</c> entry or a path as another one, so every caller treats it as unjudgeable.
        /// </summary>
        public string? StandardOutputText => Utf8.IsValid(StandardOutput) ? Encoding.UTF8.GetString(StandardOutput) : null;
    }
}
