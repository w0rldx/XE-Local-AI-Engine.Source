namespace XE_Local_AI_Engine.Tests.Development;

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using TUnit.Core.Exceptions;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.AgentHome.Implementation;
using XE_Local_AI_Engine.Client.Services.Development;
using XE_Local_AI_Engine.Client.Services.Development.Implementation;
using XE_Local_AI_Engine.Client.Testing.Git;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     The apply port's host-side Git invocations, which ran WITHOUT the hardened <c>-c</c> vector that every other
///     host-side Git path in Development Mode uses.
///     <para>
///         Note what this port operates on, because it changes what the right fix is: <c>repositoryRoot</c> is the
///         operator's own registered repository, NOT the managed workspace. The engine-side <c>.git/config</c> rewrite
///         therefore must not run here — it would rewrite configuration the engine does not own and the agent cannot
///         reach. Pinning the exec-bearing keys is the correct closure for this path, and it also removes a byte-drift
///         hazard: the approved <c>PatchHash</c> is computed by the evidence service WITH those pins, and this port
///         recomputes the same diff and compares hashes.
///     </para>
/// </summary>
[Category(TestCategories.Integration)]
public sealed class TrustedDevelopmentHostApplyPortHardeningTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "xe-apply-port-hardening-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best-effort test cleanup.
        }
    }

    [Test]
    public async Task InspectAsync_DoesNotExecuteARepositoryLocalFsmonitorCommand()
    {
        if (OperatingSystem.IsWindows())
        {
            throw new SkipTestException("SKIPPED — the payload is a POSIX shell script. This pin runs on Linux and macOS.");
        }

        var repository = Path.Combine(_root, "repo");
        Directory.CreateDirectory(repository);
        await TestGit.RunAsync(repository, "init", "--initial-branch=main", ".");
        await TestGit.RunAsync(repository, "config", "user.email", "apply@example.invalid");
        await TestGit.RunAsync(repository, "config", "user.name", "Apply Port Test");
        await File.WriteAllTextAsync(Path.Combine(repository, "README.md"), "base\n");
        await TestGit.RunAsync(repository, "add", "README.md");
        await TestGit.RunAsync(repository, "commit", "-m", "base");

        var sentinel = Path.Combine(_root, "SENTINEL");
        var payload = Path.Combine(_root, "payload.sh");
        await File.WriteAllTextAsync(payload, $"#!/bin/sh\ntouch \"{sentinel}\"\nexit 1\n");
        File.SetUnixFileMode(payload, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await File.AppendAllTextAsync(Path.Combine(repository, ".git", "config"),
            $"\n[core]\n\tfsmonitor = {payload}\n");

        var blobStore = Substitute.For<IDevelopmentArtifactBlobStore>();
        blobStore.ReadAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
                 .Returns(new DevelopmentArtifactBlobReadResult
                 {
                     Status = DevelopmentArtifactReadStatus.Found,
                     Content = new byte[]
                     {
                         1,
                         2,
                         3
                     }
                 });

        var port = new TrustedDevelopmentHostApplyPort(blobStore, Options.Create(OptionsValue()), NullLogger<TrustedDevelopmentHostApplyPort>.Instance);
        var projectId = Guid.NewGuid();
        var patchArtifactId = Guid.NewGuid();
        var manifestArtifactId = Guid.NewGuid();

        // The state the port returns is not what is under test — reaching the Git commands is. An index-refreshing
        // command (`write-tree` / `status`) is what fires fsmonitor, and every path through ResolveAsync runs one once
        // the identity hash matches.
        _ = await port.InspectAsync(new DevelopmentApprovedApplySubject(projectId,
                Guid.NewGuid(),
                ExpectedTaskVersion: 1,
                (await TestGit.RunAsync(repository, "rev-parse", "HEAD")).Trim(),
                "PATCHHASH",
                "MANIFESTHASH",
                "RESULTHASH",
                $"{projectId:N}/{patchArtifactId:N}",
                $"{projectId:N}/{manifestArtifactId:N}",
                patchArtifactId,
                manifestArtifactId,
                "SUBJECTHASH",
                DevelopmentWorkspaceSecurity.RepositoryIdentityHash(DevelopmentWorkspaceSecurity.CanonicalRepositoryRoot(repository)),
                "main",
                PatchByteCount: 3,
                ManifestByteCount: 3),
            repository);

        AssertEx.False(File.Exists(sentinel), "the repository-local core.fsmonitor command executed on the host.");
    }

    /// <summary>
    ///     The configuration cut: the operator's global file can DEFINE a driver an in-tree <c>.gitattributes</c> names.
    /// </summary>
    [Test]
    public async Task InspectAsync_DoesNotRunACleanFilterDefinedInTheOperatorsGlobalConfiguration()
    {
        if (OperatingSystem.IsWindows())
        {
            throw new SkipTestException("SKIPPED — the payload is a POSIX shell script. This pin runs on Linux and macOS.");
        }

        Directory.CreateDirectory(_root);
        var sentinel = Path.Combine(_root, "SENTINEL");
        var payload = Path.Combine(_root, "clean-filter.sh");
        await File.WriteAllTextAsync(payload, $"#!/bin/sh\ntouch \"{sentinel}\"\nexec cat\n");
        File.SetUnixFileMode(payload, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var globalConfig = await WriteConfigAsync("planted.gitconfig", $"[filter \"xeprobe\"]\n\tclean = {payload}\n");

        var repository = Path.Combine(_root, "repo");
        var approved = await ApprovePatchAsync(repository, attributes: "README.md filter=xeprobe\n");

        // Non-vacuity: the planted driver runs when nothing cuts the global file, on the same command the port uses.
        var patchFile = Path.Combine(_root, "approved.patch");
        await File.WriteAllBytesAsync(patchFile, approved.Patch);
        await RawGitAsync(repository, globalConfig, "apply", "--check", patchFile);
        AssertEx.True(File.Exists(sentinel), "the planted clean filter did not run under plain git, so its absence below would prove nothing.");
        File.Delete(sentinel);

        var port = CreatePort(approved.BlobStore, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GIT_CONFIG_GLOBAL"] = globalConfig
        });
        var state = await port.InspectAsync(approved.Subject, repository);

        AssertEx.False(File.Exists(sentinel), "a clean filter defined in the operator's GLOBAL git configuration executed on the host.");
        AssertEx.Equal(DevelopmentHostApplyState.UnappliedBaseUnchanged, state);
    }

    /// <param name="setting">The system file's <c>core.autocrlf</c> line: git's true in each spelling, a bare key included.</param>
    [Test]
    [Arguments("autocrlf = true")]
    [Arguments("autocrlf = 1")]
    [Arguments("autocrlf = 2")]
    [Arguments("autocrlf")]
    public async Task ApplyAsync_AppliesToACrlfCheckoutThatReliesOnTheSystemAutocrlf(string setting)
    {
        Directory.CreateDirectory(_root);
        var systemConfig = await WriteConfigAsync("system.gitconfig", $"[core]\n\t{setting}\n");
        var emptyGlobal = await WriteConfigAsync("empty.gitconfig", string.Empty);

        // The managed side produces an LF patch; the operator's checkout was made under autocrlf=true, as Git for
        // Windows' system file sets it by default.
        var repository = Path.Combine(_root, "repo");
        var approved = await ApprovePatchAsync(repository, attributes: null, "-c", "core.autocrlf=true");
        AssertEx.Contains(await File.ReadAllTextAsync(Path.Combine(repository, "README.md")), "\r\n",
            message: "the operator checkout has no CRLF line endings, so this case proves nothing.");

        var port = CreatePort(approved.BlobStore, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GIT_CONFIG_SYSTEM"] = systemConfig,
            ["GIT_CONFIG_GLOBAL"] = emptyGlobal
        });

        AssertEx.Equal(DevelopmentHostApplyState.UnappliedBaseUnchanged, await port.InspectAsync(approved.Subject, repository),
            "a clean CRLF checkout that relies on the system core.autocrlf was not recognised as the approved base.");
        await port.ApplyAsync(approved.Subject, repository);
        AssertEx.Equal(DevelopmentHostApplyState.ExactApprovedResultPresent, await port.InspectAsync(approved.Subject, repository));
    }

    [Test]
    public async Task ApplyAsync_IgnoresAnInheritedCheckoutAndIndex()
    {
        Directory.CreateDirectory(_root);
        var repository = Path.Combine(_root, "repo");
        var approved = await ApprovePatchAsync(repository, attributes: null);
        using var other = new TempDirectory();
        await TestGit.RunAsync(other.Path, "init", "--quiet", ".");
        await File.WriteAllTextAsync(other.FilePath("README.md"), "other");
        var port = CreatePort(approved.BlobStore, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GIT_DIR"] = other.FilePath(".git"),
            ["GIT_WORK_TREE"] = other.Path,
            ["GIT_INDEX_FILE"] = other.FilePath("other-index")
        });

        AssertEx.Equal(DevelopmentHostApplyState.UnappliedBaseUnchanged, await port.InspectAsync(approved.Subject, repository));
        await port.ApplyAsync(approved.Subject, repository);

        AssertEx.Equal(DevelopmentHostApplyState.ExactApprovedResultPresent, await port.InspectAsync(approved.Subject, repository));
        AssertEx.Equal("changed\nline two\n", (await File.ReadAllTextAsync(Path.Combine(repository, "README.md"))).ReplaceLineEndings("\n"));
        AssertEx.Equal("other", await File.ReadAllTextAsync(other.FilePath("README.md")));
        AssertEx.False(File.Exists(other.FilePath("other-index")));
    }

    [Test]
    public async Task InspectAsync_HonoursTheOperatorsGlobalExcludesFile()
    {
        Directory.CreateDirectory(_root);
        var ignoreFile = Path.Combine(_root, "global.gitignore");
        await File.WriteAllTextAsync(ignoreFile, "scratch.local\n");
        var globalConfig = await WriteConfigAsync("excludes.gitconfig", $"[core]\n\texcludesFile = {ignoreFile.Replace('\\', '/')}\n");
        var emptyGlobal = await WriteConfigAsync("empty.gitconfig", string.Empty);

        var repository = Path.Combine(_root, "repo");
        var approved = await ApprovePatchAsync(repository, attributes: null);
        await File.WriteAllTextAsync(Path.Combine(repository, "scratch.local"), "operator scratch\n");

        // Non-vacuity: without the operator's excludes file the untracked file does make the checkout ambiguous.
        var withoutExcludes = CreatePort(approved.BlobStore, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GIT_CONFIG_GLOBAL"] = emptyGlobal,
            ["GIT_CONFIG_NOSYSTEM"] = "1"
        });
        AssertEx.Equal(DevelopmentHostApplyState.Ambiguous, await withoutExcludes.InspectAsync(approved.Subject, repository),
            "the untracked file did not affect the status check at all, so this case proves nothing.");

        var injected = CreatePort(approved.BlobStore, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GIT_CONFIG_GLOBAL"] = emptyGlobal,
            ["GIT_CONFIG_NOSYSTEM"] = "1",
            ["GIT_CONFIG_COUNT"] = "1",
            ["GIT_CONFIG_KEY_0"] = "core.excludesFile",
            ["GIT_CONFIG_VALUE_0"] = ignoreFile
        });
        AssertEx.Equal(DevelopmentHostApplyState.Ambiguous, await injected.InspectAsync(approved.Subject, repository),
            "injected Git config hid an untracked file from inspection.");

        var port = CreatePort(approved.BlobStore, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GIT_CONFIG_GLOBAL"] = globalConfig,
            ["GIT_CONFIG_NOSYSTEM"] = "1"
        });
        AssertEx.Equal(DevelopmentHostApplyState.UnappliedBaseUnchanged, await port.InspectAsync(approved.Subject, repository),
            "a file the operator's global core.excludesFile ignores made the checkout ambiguous.");
    }

    /// <param name="safecrlf">The <c>core.safecrlf</c> line, a value git accepts, so it must pass on unlogged.</param>
    [Test]
    [Arguments("safecrlf = yes")]
    [Arguments("safecrlf = 2")]
    [Arguments("safecrlf")]
    [Arguments("safecrlf = WARN")]
    public async Task InspectAsync_DropsAndLogsOperatorValuesOutsideTheAllowList(string safecrlf)
    {
        Directory.CreateDirectory(_root);
        // autocrlf's "sometimes" is no git boolean and excludesFile is relative: both dropped and logged.
        var globalConfig = await WriteConfigAsync("odd.gitconfig",
            $"[core]\n\tautocrlf = sometimes\n\t{safecrlf}\n\texcludesFile = relative.ignore\n");
        var repository = Path.Combine(_root, "repo");
        var approved = await ApprovePatchAsync(repository, attributes: null);
        var logger = new RecordingLogger<TrustedDevelopmentHostApplyPort>();

        var port = CreatePort(approved.BlobStore, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GIT_CONFIG_GLOBAL"] = globalConfig,
            ["GIT_CONFIG_NOSYSTEM"] = "1"
        }, logger);

        AssertEx.Equal(DevelopmentHostApplyState.UnappliedBaseUnchanged, await port.InspectAsync(approved.Subject, repository));
        AssertEx.Contains(logger.AllText, "core.autocrlf");
        AssertEx.Contains(logger.AllText, "core.excludesFile");
        AssertEx.False(logger.AllText.Contains("core.safecrlf", StringComparison.Ordinal),
            $"git accepts \"{safecrlf}\" for core.safecrlf, but the apply dropped it.");
    }

    /// <summary>
    ///     A replayed value must be the operator's bytes: one that is not UTF-8 would decode with replacement characters and
    ///     replay as another path, so the checkout is not judged at all.
    /// </summary>
    /// <param name="before">The global file up to the invalid byte.</param>
    /// <param name="after">The global file after it.</param>
    [Test]
    [Arguments("[safe]\n\tdirectory = /nowhere/", "\n")]
    [Arguments("[core]\n\texcludesFile = /nowhere/", ".ignore\n")]
    public async Task InspectAsync_ResolvesAmbiguous_WhenAReplayedOperatorValueIsNotUtf8(string before, string after)
    {
        Directory.CreateDirectory(_root);
        var globalConfig = Path.Combine(_root, "invalid-utf8.gitconfig");
        await File.WriteAllBytesAsync(globalConfig, [.. Encoding.UTF8.GetBytes(before), 0xFF, .. Encoding.UTF8.GetBytes(after)]);
        var repository = Path.Combine(_root, "repo");
        var approved = await ApprovePatchAsync(repository, attributes: null);

        var port = CreatePort(approved.BlobStore, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GIT_CONFIG_GLOBAL"] = globalConfig,
            ["GIT_CONFIG_NOSYSTEM"] = "1"
        });

        AssertEx.Equal(DevelopmentHostApplyState.Ambiguous, await port.InspectAsync(approved.Subject, repository),
            "an operator value that is not UTF-8 was decoded lossily and replayed instead of leaving the checkout unjudged.");
    }

    /// <summary>
    ///     The port replays the operator's protected <c>safe.directory</c> entries and the installed git decides, so the
    ///     expectation is plain git's own decision under the same entries, provided that git honours a command-line grant.
    /// </summary>
    /// <remarks>
    ///     <c>GIT_TEST_ASSUME_DIFFERENT_OWNER</c> makes git refuse ownership without needing a second user. The repository
    ///     is named <c>re=po</c> so a replayed entry naming it carries a second <c>=</c> in its <c>-c</c> value. In
    ///     <c>DIR</c>, <c>link</c> points at <c>elsewhere/sub</c> and <c>alias</c> at <c>DIR</c> itself. Git 2.35.2 to 2.37
    ///     checks ownership but ignores <c>-c safe.directory</c>, so the replayed grants count for nothing and every case
    ///     must resolve as Ambiguous; that branch runs only under such a git, since from 2.38.0 the probe always passes.
    /// </remarks>
    /// <param name="grants">The global entries, <c>;</c>-separated: <c>ROOT</c> is the canonical root, <c>DIR</c> this test's directory, <c>!</c> a value-less entry.</param>
    [Test]
    [Arguments("ROOT")]
    [Arguments("*")]
    [Arguments("/nowhere/else")]
    [Arguments("ROOT;")]
    [Arguments("DIR/link/../re=po")]
    [Arguments("DIR/alias/re=po")]
    [Arguments("DIR/*")]
    [Arguments(".")]
    [Arguments("!;ROOT")]
    public async Task InspectAsync_HonoursTheOperatorsProtectedSafeDirectoryEntriesExactlyAsGitDoes(string grants)
    {
        if (OperatingSystem.IsWindows())
        {
            throw new SkipTestException("SKIPPED — creating the symbolic links needs a privilege Windows runners lack. This pin runs on Linux and macOS.");
        }

        var repository = Path.Combine(_root, "re=po");
        var approved = await ApprovePatchAsync(repository, attributes: null);
        Directory.CreateDirectory(Path.Combine(_root, "elsewhere", "sub"));
        await TestGit.RunAsync(_root, "init", "--initial-branch=main", Path.Combine(_root, "elsewhere", "re=po"));
        _ = Directory.CreateSymbolicLink(Path.Combine(_root, "link"), Path.Combine(_root, "elsewhere", "sub"));
        _ = Directory.CreateSymbolicLink(Path.Combine(_root, "alias"), _root);
        var root = DevelopmentWorkspaceSecurity.CanonicalRepositoryRoot(repository);
        var entries = string.Concat(grants.Split(';').Select(grant => string.Equals(grant, "!", StringComparison.Ordinal)
            ? "\tdirectory\n"
            : $"\tdirectory = {grant.Replace("ROOT", root, StringComparison.Ordinal).Replace("DIR", _root, StringComparison.Ordinal)}\n"));
        var globalConfig = await WriteConfigAsync("safe.gitconfig", "[safe]\n" + entries);
        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GIT_CONFIG_GLOBAL"] = globalConfig,
            ["GIT_CONFIG_NOSYSTEM"] = "1",
            ["GIT_TEST_ASSUME_DIFFERENT_OWNER"] = "1"
        };

        var noGrants = new Dictionary<string, string>(environment, StringComparer.Ordinal)
        {
            ["GIT_CONFIG_GLOBAL"] = await WriteConfigAsync("empty.gitconfig", string.Empty)
        };

        // The negative control: with no entry anywhere git must refuse the simulated owner, or no case can tell a grant from none.
        if (await RawGitExitCodeAsync(root, noGrants, "rev-parse", "--show-toplevel") == 0)
        {
            throw new SkipTestException("SKIPPED — this git accepts the repository with no safe.directory entry under GIT_TEST_ASSUME_DIFFERENT_OWNER, "
                                        + "so it cannot refuse ownership and no grant can be told from none.");
        }

        AssertEx.Equal(DevelopmentHostApplyState.Ambiguous,
            await CreatePort(approved.BlobStore, noGrants).InspectAsync(approved.Subject, repository),
            "git refuses the repository with no safe.directory entry, but the apply judged it anyway.");

        // The reference: plain git, from the root the port runs in, with the same entries and the same refused ownership.
        var grantedGlobally = await RawGitExitCodeAsync(root, environment, "rev-parse", "--show-toplevel") == 0;

        // The port's grants reach git only as -c: probe whether this git honours one, with no global grant at all.
        var commandLineHonoured = await RawGitExitCodeAsync(root, noGrants, "-c", $"safe.directory={root}", "rev-parse", "--show-toplevel") == 0;
        var granted = grantedGlobally && commandLineHonoured;
        var port = CreatePort(approved.BlobStore, environment);

        AssertEx.Equal(granted ? DevelopmentHostApplyState.UnappliedBaseUnchanged : DevelopmentHostApplyState.Ambiguous,
            await port.InspectAsync(approved.Subject, repository),
            $"plain git {(grantedGlobally ? "grants" : "refuses")} the repository under these global safe.directory entries and "
            + $"{(commandLineHonoured ? "honours" : "ignores")} a command-line grant, but the apply judged otherwise.");
        if (granted)
        {
            await port.ApplyAsync(approved.Subject, repository);
            AssertEx.Equal(DevelopmentHostApplyState.ExactApprovedResultPresent, await port.InspectAsync(approved.Subject, repository));
        }
    }

    private static TrustedDevelopmentHostApplyPort CreatePort(IDevelopmentArtifactBlobStore blobStore,
        IReadOnlyDictionary<string, string> operatorEnvironment,
        ILogger<TrustedDevelopmentHostApplyPort>? logger = null) =>
        new(blobStore, Options.Create(OptionsValue()), logger ?? NullLogger<TrustedDevelopmentHostApplyPort>.Instance, operatorEnvironment);

    private async Task<string> WriteConfigAsync(string name, string content)
    {
        var path = Path.Combine(_root, name);
        await File.WriteAllTextAsync(path, content);
        return path;
    }

    /// <summary>
    ///     Commits a base in a source repository, takes the approved patch, result tree and hash there exactly as the
    ///     port recomputes them, and clones the base to <paramref name="repository" /> as the operator's checkout.
    /// </summary>
    private async Task<ApprovedPatch> ApprovePatchAsync(string repository, string? attributes, params string[] cloneConfig)
    {
        var source = Path.Combine(_root, "source");
        Directory.CreateDirectory(source);
        await TestGit.RunAsync(source, "init", "--initial-branch=main", ".");
        await TestGit.RunAsync(source, "config", "user.email", "apply@example.invalid");
        await TestGit.RunAsync(source, "config", "user.name", "Apply Port Test");
        await File.WriteAllTextAsync(Path.Combine(source, "README.md"), "base\nline two\n");
        if (attributes is not null)
        {
            await File.WriteAllTextAsync(Path.Combine(source, ".gitattributes"), attributes);
        }

        await TestGit.RunAsync(source, "add", "-A");
        await TestGit.RunAsync(source, "commit", "-m", "base");
        var baseCommit = (await TestGit.RunAsync(source, "rev-parse", "HEAD")).Trim();

        await File.WriteAllTextAsync(Path.Combine(source, "README.md"), "changed\nline two\n");
        await TestGit.RunAsync(source, "add", "README.md");
        var patch = Encoding.UTF8.GetBytes(await TestGit.RunAsync(source,
            [.. AgentHomeGit.Arguments("diff", "--cached", "--binary", "--full-index", "--no-ext-diff", "HEAD", "--", ".")]));
        var resultTree = (await TestGit.RunAsync(source, "write-tree")).Trim();
        await TestGit.RunAsync(source, "reset", "--hard", "HEAD");

        await TestGit.RunAsync(_root, [.. cloneConfig, "clone", source, repository]);

        var projectId = Guid.NewGuid();
        var patchArtifactId = Guid.NewGuid();
        var manifestArtifactId = Guid.NewGuid();
        var blobStore = Substitute.For<IDevelopmentArtifactBlobStore>();
        blobStore.ReadAsync(projectId, patchArtifactId, Arg.Any<string>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
                 .Returns(new DevelopmentArtifactBlobReadResult
                 {
                     Status = DevelopmentArtifactReadStatus.Found,
                     Content = patch
                 });
        blobStore.ReadAsync(projectId, manifestArtifactId, Arg.Any<string>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
                 .Returns(new DevelopmentArtifactBlobReadResult
                 {
                     Status = DevelopmentArtifactReadStatus.Found,
                     Content = new byte[]
                     {
                         1,
                         2,
                         3
                     }
                 });

        var subject = new DevelopmentApprovedApplySubject(projectId,
            Guid.NewGuid(),
            ExpectedTaskVersion: 1,
            baseCommit,
            Convert.ToHexString(SHA256.HashData(patch)),
            "MANIFESTHASH",
            resultTree,
            $"{projectId:N}/{patchArtifactId:N}",
            $"{projectId:N}/{manifestArtifactId:N}",
            patchArtifactId,
            manifestArtifactId,
            "SUBJECTHASH",
            DevelopmentWorkspaceSecurity.RepositoryIdentityHash(DevelopmentWorkspaceSecurity.CanonicalRepositoryRoot(repository)),
            "main",
            PatchByteCount: patch.Length,
            ManifestByteCount: 3);
        return new ApprovedPatch
        {
            Subject = subject,
            BlobStore = blobStore,
            Patch = patch
        };
    }

    /// <summary>
    ///     Git WITHOUT the port, reading <paramref name="globalConfig" /> as its global file, and failing the test on a
    ///     non-zero exit. A bare <c>Process</c>: the port is under test and <c>TestGit</c> cuts the global file.
    /// </summary>
    private static async Task RawGitAsync(string workingDirectory, string globalConfig, params string[] arguments) =>
        AssertEx.Equal(expected: 0,
            await RawGitExitCodeAsync(workingDirectory,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["GIT_CONFIG_GLOBAL"] = globalConfig
                },
                arguments),
            $"git {string.Join(' ', arguments)} failed without the port, so this probe proves nothing.");

    /// <summary>Git WITHOUT the port, under <paramref name="environment" />; returns its exit code.</summary>
    private static async Task<int> RawGitExitCodeAsync(string workingDirectory,
        IReadOnlyDictionary<string, string> environment,
        params string[] arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "git",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workingDirectory
        };
        TestGitEnvironment.Isolate(startInfo);
        foreach (var (name, value) in environment)
        {
            startInfo.Environment[name] = value;
        }

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process
        {
            StartInfo = startInfo
        };
        _ = process.Start();
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        _ = await stdoutTask;
        _ = await stderrTask;
        return process.ExitCode;
    }

    private sealed class ApprovedPatch
    {
        public required DevelopmentApprovedApplySubject Subject { get; init; }

        public required IDevelopmentArtifactBlobStore BlobStore { get; init; }

        public required byte[] Patch { get; init; }
    }

    private static DevelopmentOptions OptionsValue() =>
        new()
        {
            Enabled = true,
            MaxArtifactBytes = 2 * 1024 * 1024,
            MaxPatchBytes = 1024 * 1024,
            MaxFileWriteBytes = 1024 * 1024,
            MaxCommandOutputBytes = 256 * 1024,
            MaxChangedFiles = 32,
            MaxToolCalls = 16,
            MaxAttemptDurationSeconds = 60,
            MaxOutputTokens = 2048
        };
}
