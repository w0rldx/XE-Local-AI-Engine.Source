namespace XE_Local_AI_Engine.Providers.Vllm.Implementation;

using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.Python;
using XE_Local_AI_Engine.Providers.Python.Contracts;
using XE_Local_AI_Engine.Providers.Python.Implementation;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;

/// <summary>
///     Default <see cref="IVllmRuntimeService" />: a single-flight, cancellable background install that syncs the shipped
///     lock into <c>venv.staging/</c>, verifies the staged interpreter, then swaps it in under the exclusive runtime lock.
/// </summary>
/// <remarks>
///     The start transaction mirrors <c>TrainingRuntimeService</c>; the swap and its crash recovery mirror the compute
///     runtime's (ADR 0016 §3). Any failure before the swap leaves the adopted runtime in service, reported <c>Ready</c>
///     with the failure as its error.
/// </remarks>
internal sealed partial class VllmRuntimeService : IVllmRuntimeService, IRuntimeVersions, IDisposable
{
    internal const string VerifyMarker = "XE-VLLM-VERIFY ";

    /// <summary>How long a mutation waits for the runtime lock before it refuses <c>InUse</c>.</summary>
    internal static readonly TimeSpan DefaultLockWait = TimeSpan.FromSeconds(2);

    private const int LogRingCapacity = 400;
    private const string WslDriverDirectory = "/usr/lib/wsl/lib";

    // A fixed string, run with -I: versions, CUDA reachability, and that FlashInfer's kernels resolve from this env's wheels.
    private const string VerifyScript = """
                                        import json, pathlib, sys
                                        import torch, vllm, flashinfer
                                        from flashinfer.jit import env
                                        if not torch.cuda.is_available() or torch.tensor([2., 3.], device="cuda").square().sum().item() != 13:
                                            raise RuntimeError("The CUDA calculation failed.")
                                        prefix = pathlib.Path(sys.prefix).resolve()
                                        cubins = pathlib.Path(env.FLASHINFER_CUBIN_DIR).resolve()
                                        print("XE-VLLM-VERIFY " + json.dumps({"python": sys.version.split()[0], "vllm": vllm.__version__, "torch": torch.__version__, "cuda": torch.version.cuda, "cudaAvailable": torch.cuda.is_available(), "flashinfer": flashinfer.__version__, "kernelsInEnv": prefix in cubins.parents and env.has_flashinfer_jit_cache()}))
                                        """;

    private static readonly TimeSpan SyncTimeout = TimeSpan.FromMinutes(90);
    private static readonly TimeSpan VerifyTimeout = TimeSpan.FromMinutes(10);

    private readonly UvBinaryAcquirer _acquirer;
    private readonly VllmCatalogStore _catalog;
    private readonly IHttpClientFactory? _clients;
    private readonly IFreeSpaceProbe _space;
    private readonly string _homeDirectory;
    private readonly VllmRuntimeLayout _layout;
    private readonly TimeSpan _lockWait;
    private readonly ILogger<VllmRuntimeService> _logger;
    private readonly IVllmRuntimePrerequisiteProbe _probe;
    private readonly IPythonToolRunner _runner;
    private readonly Lazy<string?> _shippedLockfileSha256;
    private readonly SemaphoreSlim _startGate = new(1, 1);
    private readonly Lock _stateLock = new();
    private readonly InstalledVllmRuntimeStore _store;
    private readonly TimeProvider _timeProvider;
    private readonly ManagedPythonToolchain _toolchain;

    private Task? _activeTask;
    private DateTimeOffset? _completedAtUtc;
    private readonly Lazy<long?> _legacyBytes;
    private CancellationTokenSource? _cts;
    private InstalledVllmRuntime? _installed;
    private bool _isRunning;
    private bool _preparingVersion;
    private List<string> _logLines = [];
    private VllmRuntimePhase _phase;
    private string? _sanitizedError;
    private DateTimeOffset? _startedAtUtc;

    public VllmRuntimeService(IVllmRuntimePrerequisiteProbe probe,
        UvBinaryAcquirer acquirer,
        IPythonToolRunner runner,
        ILogger<VllmRuntimeService> logger,
        VllmRuntimeLayout layout,
        TimeProvider timeProvider,
        ManagedPythonToolchain toolchain,
        TimeSpan lockWait,
        RuntimeProfileTrust? trust = null,
        IHttpClientFactory? clients = null,
        IFreeSpaceProbe? space = null)
    {
        ArgumentNullException.ThrowIfNull(probe);
        ArgumentNullException.ThrowIfNull(acquirer);
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(toolchain);
        _probe = probe;
        _acquirer = acquirer;
        _runner = runner;
        _logger = logger;
        _layout = layout;
        _timeProvider = timeProvider;
        _toolchain = toolchain;
        _lockWait = lockWait;
        _store = new InstalledVllmRuntimeStore(layout.StatePath);
        _catalog = new VllmCatalogStore(layout, trust ?? new RuntimeProfileTrust(new Dictionary<string, string>(StringComparer.Ordinal)), timeProvider);
        _clients = clients;
        _space = space ?? new DriveInfoFreeSpaceProbe();
        _shippedLockfileSha256 = new Lazy<string?>(ComputeShippedLockfileSha256);
        _legacyBytes = new Lazy<long?>(LegacyBytes);
        _homeDirectory = Environment.GetEnvironmentVariable("HOME") ?? string.Empty;
        _installed = _store.Read();
        _phase = _installed is not null ? VllmRuntimePhase.Ready : VllmRuntimePhase.Idle;
    }

    /// <inheritdoc />
    public event EventHandler? StateChanged;

    public void Dispose()
    {
        CancellationTokenSource? cts;
        lock (_stateLock)
        {
            cts = _cts;
        }

        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // A finished install may dispose its token concurrently with teardown.
        }

        cts?.Dispose();
        _startGate.Dispose();
    }

    /// <inheritdoc />
    public Task<VllmRuntimeInstallResult> InstallAsync(CancellationToken ct) =>
        StartAsync(null, null, true, ct);

    private async Task<VllmRuntimeInstallResult> StartAsync(string? versionId, long? expectedGeneration, bool allowDownload, CancellationToken ct)
    {
        var original = _store.Read();
        var policy = PolicyFor(original);
        var expected = expectedGeneration ?? policy.Generation(original);
        var target = versionId ?? original?.VersionId ?? BuiltInId;
        if (policy.Generation(original) != expected || policy.Blocked(target) is not null)
        {
            return PolicyRefusal(policy, target);
        }

        await _startGate.WaitAsync(ct).ConfigureAwait(false);
        FileStream? installer = null;
        FileStream? exclusive = null;
        TaskCompletionSource? startSignal = null;
        try
        {
            lock (_stateLock)
            {
                if (_isRunning)
                {
                    return Result(VllmRuntimeInstallOutcome.AlreadyRunning);
                }
            }

            var report = await _probe.ProbeAsync(ct).ConfigureAwait(false);
            if (!report.Supported || report.Gpu is null)
            {
                return Result(VllmRuntimeInstallOutcome.Unsupported, report);
            }

            installer = await AcquireInstallerOrNullAsync(ct).ConfigureAwait(false);
            if (installer is null)
            {
                return Result(VllmRuntimeInstallOutcome.InUse);
            }

            exclusive = await AcquireExclusiveOrNullAsync(ct).ConfigureAwait(false);
            if (exclusive is null)
            {
                return Result(VllmRuntimeInstallOutcome.InUse);
            }

            original = _store.Read();
            policy = PolicyFor(original);
            if (policy.Generation(original) != expected || policy.Blocked(target) is not null)
            {
                return PolicyRefusal(policy, target);
            }

            if (!TrustedStaging())
            {
                return Result(VllmRuntimeInstallOutcome.InvalidPolicy);
            }

            // Under the lock, so no other host is mid-swap: a lone parked venv is a swap that died between its renames. Settled before
            // the prerequisites admit a new install: restoring the committed tree takes renames, not the free space an install needs.
            var recovered = Recover();
            var damaged = policy.Saved.Damaged.Contains(target, StringComparer.Ordinal);
            if (damaged && versionId is null)
            {
                return Result(VllmRuntimeInstallOutcome.InvalidPolicy);
            }

            var installed = damaged ? null : FindInstallation(target);
            var cached = installed is not null && (versionId is not null || installed.VersionId is not null);
            if (recovered && !report.CanInstall && !cached)
            {
                StateChanged?.Invoke(this, EventArgs.Empty);
                return Result(VllmRuntimeInstallOutcome.Repaired, report);
            }

            if (!report.CanInstall && !cached)
            {
                var diskShort = report.Items.Any(static item =>
                    string.Equals(item.Key, VllmRuntimePrerequisiteKeys.FreeDisk, StringComparison.Ordinal) && !item.Satisfied);
                return Result(diskShort ? VllmRuntimeInstallOutcome.InsufficientDisk : VllmRuntimeInstallOutcome.MissingPrerequisites, report);
            }

            var profile = policy.Profiles.GetValueOrDefault(target);

            if (profile is null && target != BuiltInId || profile?.Blocked(report.Gpu) is not null)
            {
                return Result(VllmRuntimeInstallOutcome.Unsupported, report);
            }

            if (!cached && profile is not null && _space.GetAvailableFreeBytes(_layout.Root) < profile.FreeBytes)
            {
                return Result(VllmRuntimeInstallOutcome.InsufficientDisk, report);
            }

            if (!cached && (profile is null && !allowDownload || profile is not null && (!Fresh(policy) || policy.Retained.Contains(target))))
            {
                return Result(VllmRuntimeInstallOutcome.MissingPrerequisites, report);
            }

            // An explicit repair of the current, unusable tree holds the exclusive lease through verification.
            var preparing = installed is null && profile is not null && original?.SelectionId != target;
            if (preparing)
            {
                // A new digest has a private tree. Reacquire the usage lock before its first GPU probe.
                await exclusive.DisposeAsync().ConfigureAwait(false);
                exclusive = null;
            }

            var heldLock = exclusive;
            var heldInstaller = installer;
            installer = null;
            exclusive = null;
            var gpuUuid = report.Gpu.Uuid;
            var cts = new CancellationTokenSource();
            startSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var installTask = Task.Run(async () =>
            {
                await startSignal.Task.ConfigureAwait(false);
                await using (heldInstaller.ConfigureAwait(false))
                {
                    await using ((heldLock ?? Stream.Null).ConfigureAwait(false))
                    {
                        if (cached || profile is not null)
                        {
                            await RunSelectionAsync(gpuUuid, expected, profile, installed, allowDownload, preparing, cts.Token).ConfigureAwait(false);
                        }
                        else
                        {
                            await RunInstallAsync(gpuUuid, expected, cts.Token).ConfigureAwait(false);
                        }
                    }
                }
            }, CancellationToken.None);

            lock (_stateLock)
            {
                _isRunning = true;
                _preparingVersion = preparing;
                _phase = VllmRuntimePhase.AcquiringUv;
                _logLines = [];
                _sanitizedError = null;
                _startedAtUtc = _timeProvider.GetUtcNow();
                _completedAtUtc = null;
                _cts?.Dispose();
                _cts = cts;
                _activeTask = installTask;
            }
        }
        finally
        {
            if (exclusive is not null)
            {
                await exclusive.DisposeAsync().ConfigureAwait(false);
            }

            if (installer is not null)
            {
                await installer.DisposeAsync().ConfigureAwait(false);
            }

            _startGate.Release();
        }

        startSignal.SetResult();
        return Result(VllmRuntimeInstallOutcome.Started);
    }

    /// <inheritdoc />
    /// <remarks>Re-reads the installed record first: the runtime is machine-global, so another host may have adopted or removed one.</remarks>
    public VllmRuntimeStatus GetStatus()
    {
        RefreshInstalledFromDisk();
        var policy = _catalog.Read();
        lock (_stateLock)
        {
            var profile = _installed?.VersionId is { } id ? policy.Profiles.GetValueOrDefault(id) : null;
            var blocked = _installed is null ? null : Blocked(policy, _installed);
            if (_installed is null && !_isRunning && (policy.Broken || !_store.IsConfirmedAbsent()))
            {
                blocked = VllmCatalogStore.Recovery;
            }

            var present = blocked is null && IsCommittedInterpreter(_installed);
            if (!present && _installed?.VersionId is not null)
            {
                blocked ??= VllmCatalogStore.DamageNotice;
            }

            return new VllmRuntimeStatus
            {
                Phase = _phase == VllmRuntimePhase.Ready && blocked is not null ? VllmRuntimePhase.Failed : _phase,
                IsRunning = _isRunning,
                PreparingVersion = _isRunning && _preparingVersion,
                LogLines = [.. _logLines],
                SanitizedError = _sanitizedError,
                Installed = _installed,
                Target = profile?.Target,
                SupportSnapshot = profile is null ? (ReadOnlyMemory<byte>?)null : profile.Snapshot,
                BlockedReason = blocked,
                InterpreterPresent = present,
                Mismatches = _installed is null ? [] : Mismatches(_installed),
                StartedAtUtc = _startedAtUtc,
                CompletedAtUtc = _completedAtUtc
            };
        }
    }

    /// <inheritdoc />
    public async Task<VllmRuntimeRemoveOutcome> RemoveAsync(CancellationToken ct)
    {
        var expected = _catalog.Read().Generation(_store.Read());
        await _startGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_stateLock)
            {
                if (_isRunning)
                {
                    return VllmRuntimeRemoveOutcome.AlreadyRunning;
                }
            }

            var installer = await AcquireInstallerOrNullAsync(ct).ConfigureAwait(false);
            if (installer is null)
            {
                return VllmRuntimeRemoveOutcome.InUse;
            }

            await using var releaseInstaller = installer.ConfigureAwait(false);
            var exclusive = await AcquireExclusiveOrNullAsync(ct).ConfigureAwait(false);
            if (exclusive is null)
            {
                return VllmRuntimeRemoveOutcome.InUse;
            }

            await using (exclusive.ConfigureAwait(false))
            {
                var writer = await _catalog.AcquireAsync(ct).ConfigureAwait(false);
                await using var release = writer.ConfigureAwait(false);
                var policy = _catalog.Read();
                if (policy.Broken)
                {
                    return VllmRuntimeRemoveOutcome.InvalidPolicy;
                }

                if (policy.Generation(_store.Read()) != expected)
                {
                    return VllmRuntimeRemoveOutcome.InUse;
                }

                SetPhase(VllmRuntimePhase.Removing);
                try
                {
                    // Advance the generation outside the removable tree before unlinking the active record.
                    var next = policy.Saved with
                    {
                        Generation = checked(expected + 1)
                    };
                    await _catalog.WriteAsync(next, CancellationToken.None).ConfigureAwait(false);
                    DeleteDirectoryRequired(_layout.Root);
                    if (next.Damaged.Length != 0)
                    {
                        await _catalog.WriteAsync(next with
                        {
                            Damaged = []
                        }, CancellationToken.None).ConfigureAwait(false);
                    }
                }
                catch (Exception exception) when (exception is ManagedPythonException or IOException or UnauthorizedAccessException)
                {
                    var surviving = _store.Read();
                    const string message = "Removing the vLLM runtime failed. Check the runtime directory and permissions.";
                    SetTerminal(surviving is not null ? VllmRuntimePhase.Ready : VllmRuntimePhase.Idle, message, surviving);
                    throw new ManagedPythonException(message, exception);
                }

                SetTerminal(VllmRuntimePhase.Idle, sanitizedError: null, installed: null);
                return VllmRuntimeRemoveOutcome.Removed;
            }
        }
        finally
        {
            _startGate.Release();
        }
    }

    /// <inheritdoc />
    public bool Cancel()
    {
        lock (_stateLock)
        {
            if (!_isRunning || _cts is null)
            {
                return false;
            }

            try
            {
                _cts.Cancel();
                return true;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }
    }

    /// <inheritdoc />
    public string? ResolveInterpreterPath()
    {
        RefreshInstalledFromDisk();
        InstalledVllmRuntime? installed;
        lock (_stateLock)
        {
            installed = _installed;
        }

        return installed is not null && Blocked(_catalog.Read(), installed) is null && IsCommittedInterpreter(installed)
            ? VllmRuntimeLayout.InterpreterIn(_layout.Project(installed.VersionId))
            : null;
    }

    /// <summary>
    ///     True when <paramref name="installed" />'s interpreter is on disk and the live tree is the one it names: a swap that
    ///     died before its record write leaves a parked backup and a live tree naming another installation, which only
    ///     <see cref="Recover" /> (at the next install) settles.
    /// </summary>
    /// <remarks>
    ///     A tree from before the tree record existed has none; without a parked backup it is the committed one. A tree record
    ///     that exists and cannot be read or parsed names no installation, so it is never taken for that legacy case.
    /// </remarks>
    private bool IsCommittedInterpreter(InstalledVllmRuntime? installed)
    {
        if (installed is null || installed.VersionId is { } id && !VllmProfile.IsDigest(id))
        {
            return false;
        }

        var directory = _layout.Project(installed.VersionId);
        if (!File.Exists(VllmRuntimeLayout.InterpreterIn(directory)) || !TrustedDirectory(directory))
        {
            return false;
        }

        if (installed.VersionId is { } version && (!VllmProfile.IsDigest(installed.EnvironmentSha256)
                                                   || Path.Exists(Path.Combine(directory, InstallMarker))
                                                   || !_catalog.Read().Profiles.TryGetValue(version, out var profile) || !PinnedInterpreter(directory, profile)))
        {
            return false;
        }

        var treeStore = new InstalledVllmRuntimeStore(VllmRuntimeLayout.TreeStatePathIn(directory));
        var tree = treeStore.Read();
        return InstalledVllmRuntimeStore.SameInstallation(tree, installed)
               || (installed.VersionId is null && tree is null && treeStore.IsConfirmedAbsent() && !Directory.Exists(_layout.BackupDirectory));
    }

    /// <inheritdoc />
    public IDisposable? AcquireUseLockOrNull()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_layout.LockPath)!);
        try
        {
            // Read access with sharing is flock(LOCK_SH) on Unix: it coexists with other users and excludes LOCK_EX.
            var lease = new FileStream(_layout.LockPath, FileMode.OpenOrCreate, FileAccess.Read, FileShare.ReadWrite);
            if (_store.Read() is { } installed && (Blocked(_catalog.Read(), installed) is not null
                                                   || installed.VersionId is not null && !IsCommittedInterpreter(installed)))
            {
                lease.Dispose();
                return null;
            }

            return lease;
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>
    ///     Adopts the record on disk when it names another installation than this process last saw, and raises
    ///     <see cref="StateChanged" /> so the projection re-reads it. Skipped while this process installs or removes.
    /// </summary>
    /// <remarks>A starter takes the use lock and then reads the status, so the identity it checks cannot change under it.</remarks>
    private void RefreshInstalledFromDisk()
    {
        var onDisk = _store.Read();
        bool changed;
        lock (_stateLock)
        {
            changed = !_isRunning && _phase != VllmRuntimePhase.Removing && (!InstalledVllmRuntimeStore.SameInstallation(_installed, onDisk) || _installed?.Generation != onDisk?.Generation);
            if (changed)
            {
                _installed = onDisk;
                _phase = onDisk is null ? VllmRuntimePhase.Idle : VllmRuntimePhase.Ready;
                _sanitizedError = null;
            }
        }

        if (changed)
        {
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Waits for an in-flight install to finish, for deterministic tests.</summary>
    internal async Task DrainAsync(CancellationToken ct)
    {
        Task? active;
        lock (_stateLock)
        {
            active = _activeTask;
        }

        if (active is not null)
        {
            await active.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task RunInstallAsync(string gpuUuid, long expected, CancellationToken ct)
    {
        try
        {
            BestEffortFile.TryDeleteDirectory(_layout.WorkDirectory);
            BestEffortFile.TryDeleteDirectory(_layout.StagingDirectory);
            CreateOwnerOnlyDirectory(_layout.Root);
            CreateOwnerOnlyDirectory(_layout.WorkDirectory);
            var home = Path.Combine(_layout.WorkDirectory, ".home");
            var tmp = Path.Combine(_layout.WorkDirectory, ".tmp");
            CreateOwnerOnlyDirectory(home);
            CreateOwnerOnlyDirectory(tmp);
            var uvEnvironment = ManagedPythonEnvironment.BuildUvEnvironment(home, tmp, _toolchain.CacheDirectory, _toolchain.PythonInstallDirectory);

            SetPhase(VllmRuntimePhase.AcquiringUv);
            var uv = await _acquirer.EnsureUvAsync(_toolchain.Root, AppendLog, ct).ConfigureAwait(false);

            SetPhase(VllmRuntimePhase.InstallingPackages);
            CreateOwnerOnlyDirectory(_layout.StagingDirectory);
            var lockfileSha256 = await StageProjectFilesAsync(ct).ConfigureAwait(false);

            // --frozen installs the lock as written: --locked would re-resolve, and uv ignores the lock's metadata override under UV_NO_CONFIG.
            var syncExit = await _runner.RunAsync(uv,
                ["sync", "--frozen", "--no-build", "--project", _layout.StagingDirectory],
                uvEnvironment,
                _layout.StagingDirectory,
                AppendLog,
                SyncTimeout,
                ct).ConfigureAwait(false);
            if (syncExit != 0)
            {
                throw new ManagedPythonException("Installing the pinned vLLM runtime packages failed. See the install log for the failing step.");
            }

            SetPhase(VllmRuntimePhase.Verifying);
            var verified = await VerifyAsync(_layout.StagingDirectory, home, tmp, gpuUuid, ct).ConfigureAwait(false);
            var state = new InstalledVllmRuntime
            {
                ProfileId = VllmRuntimeLayout.ProfileId,
                PythonMinor = ManagedPythonPins.PythonMinor,
                LockfileSha256 = lockfileSha256,
                ProjectSha256 = await FileSha256.ComputeAsync(_layout.ShippedProjectPath, ct).ConfigureAwait(false),
                InstalledBytes = DirectoryBytes(_layout.StagingDirectory),
                ProfileRevision = VllmRuntimeLayout.ProfileRevision,
                Rid = ManagedPythonPins.Current.Rid,
                UvVersion = ManagedPythonPins.UvVersion,
                PythonInstallDirectory = _toolchain.PythonInstallDirectory,
                PythonVersion = verified.GetProperty("python").GetString() ?? "unknown",
                VllmVersion = verified.GetProperty("vllm").GetString() ?? "unknown",
                TorchVersion = verified.GetProperty("torch").GetString() ?? "unknown",
                TorchCudaVersion = verified.GetProperty("cuda").GetString() ?? "unknown",
                FlashInferVersion = verified.GetProperty("flashinfer").GetString() ?? "unknown",
                InstalledAtUtc = _timeProvider.GetUtcNow()
            };

            await ActivateAsync(state, expected, swap: true, fresh: true, ct).ConfigureAwait(false);
            BestEffortFile.TryDeleteDirectory(_layout.WorkDirectory);
            AppendLog($"vLLM runtime ready: vllm {state.VllmVersion}, torch {state.TorchVersion} (CUDA {state.TorchCudaVersion}), FlashInfer {state.FlashInferVersion}.");
            SetTerminal(VllmRuntimePhase.Ready, sanitizedError: null, state);
        }
        catch (OperationCanceledException)
        {
            CleanUpUnadopted();
            TerminalizeFailure("The vLLM runtime install was cancelled.");
        }
        catch (ManagedPythonException exception)
        {
            _logger.LogWarning(exception, "The vLLM runtime install failed.");
            CleanUpUnadopted();
            TerminalizeFailure(exception.Message);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "The vLLM runtime install failed unexpectedly.");
            CleanUpUnadopted();
            TerminalizeFailure("The vLLM runtime install failed unexpectedly.");
        }
    }

    /// <summary>Runs the staged interpreter on <see cref="VerifyScript" /> and returns its report once every check holds.</summary>
    private async Task<JsonElement> VerifyAsync(string directory, string home, string tmp, string gpuUuid, CancellationToken ct)
    {
        var interpreter = VllmRuntimeLayout.InterpreterIn(directory);
        if (!File.Exists(interpreter))
        {
            throw new ManagedPythonException("The installed vLLM runtime did not contain a Python interpreter.");
        }

        string? reportLine = null;
        var exitCode = await _runner.RunAsync(interpreter,
            ["-I", "-B", "-c", VerifyScript],
            BuildVerifyEnvironment(interpreter, home, tmp, gpuUuid),
            _layout.WorkDirectory,
            line =>
            {
                if (line.StartsWith(VerifyMarker, StringComparison.Ordinal))
                {
                    reportLine = line[VerifyMarker.Length..];
                    return;
                }

                AppendLog(line);
            },
            VerifyTimeout,
            ct).ConfigureAwait(false);
        if (exitCode != 0 || reportLine is null)
        {
            throw new ManagedPythonException("Verifying the installed vLLM runtime failed. See the install log.");
        }

        JsonElement report;
        try
        {
            using var document = JsonDocument.Parse(reportLine);
            report = document.RootElement.Clone();
        }
        catch (JsonException exception)
        {
            throw new ManagedPythonException("The vLLM runtime verification produced no usable result.", exception);
        }

        if (!report.TryGetProperty("cudaAvailable", out var cuda) || cuda.ValueKind != JsonValueKind.True)
        {
            throw new ManagedPythonException("The installed vLLM runtime cannot reach the GPU. Check the NVIDIA driver and try again.");
        }

        if (!report.TryGetProperty("kernelsInEnv", out var kernels) || kernels.ValueKind != JsonValueKind.True)
        {
            throw new ManagedPythonException("The installed vLLM runtime is missing its locked FlashInfer kernels.");
        }

        return report;
    }

    /// <summary>The verify process environment, built from empty: caches under the runtime tree, offline, telemetry off, no download.</summary>
    private Dictionary<string, string> BuildVerifyEnvironment(string interpreter, string home, string tmp, string gpuUuid)
    {
        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["PATH"] = $"{Path.GetDirectoryName(interpreter)}:/usr/bin:/bin",
            ["HOME"] = home,
            ["TMPDIR"] = tmp,
            ["XDG_CACHE_HOME"] = _layout.Cache("xdg", interpreter),
            ["HF_HOME"] = _layout.Cache("hf", interpreter),
            ["VLLM_CACHE_ROOT"] = _layout.Cache("vllm", interpreter),
            ["TORCHINDUCTOR_CACHE_DIR"] = _layout.Cache("torchinductor", interpreter),
            ["TRITON_CACHE_DIR"] = _layout.Cache("triton", interpreter),
            ["FLASHINFER_WORKSPACE_BASE"] = _layout.Cache("flashinfer", interpreter),
            ["CUDA_CACHE_PATH"] = _layout.Cache("cuda", interpreter),
            ["CUDA_VISIBLE_DEVICES"] = gpuUuid,
            ["HF_HUB_OFFLINE"] = "1",
            ["TRANSFORMERS_OFFLINE"] = "1",
            ["HF_HUB_DISABLE_TELEMETRY"] = "1",
            ["VLLM_NO_USAGE_STATS"] = "1",
            ["DO_NOT_TRACK"] = "1",
            ["PYTHONNOUSERSITE"] = "1",
            ["FLASHINFER_NO_DOWNLOAD"] = "1"
        };

        // WSL ships libcuda outside ld.so's default path; a native driver resolves through ld.so.cache instead.
        if (File.Exists(Path.Combine(WslDriverDirectory, "libcuda.so.1")))
        {
            environment["LD_LIBRARY_PATH"] = WslDriverDirectory;
        }

        return environment;
    }

    /// <summary>
    ///     Writes the record into staging, parks the adopted venv, renames staging in, replaces the record (the commit point),
    ///     drops the parked venv; no token, so nothing lands between the renames.
    /// </summary>
    /// <remarks>A failure before the record lands renames both trees back. A crash before the record lands is <see cref="Recover" />'s.</remarks>
    private async Task SwapAsync(InstalledVllmRuntime state)
    {
        var parked = false;
        var swapped = false;
        try
        {
            await new InstalledVllmRuntimeStore(VllmRuntimeLayout.TreeStatePathIn(_layout.StagingDirectory)).WriteAsync(state).ConfigureAwait(false);
            if (Directory.Exists(_layout.VenvDirectory))
            {
                Directory.Move(_layout.VenvDirectory, _layout.BackupDirectory);
                parked = true;
            }

            Directory.Move(_layout.StagingDirectory, _layout.VenvDirectory);
            swapped = true;
            await _store.WriteAsync(state).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (swapped)
            {
                Directory.Move(_layout.VenvDirectory, _layout.StagingDirectory);
            }

            if (parked)
            {
                Directory.Move(_layout.BackupDirectory, _layout.VenvDirectory);
            }

            throw new ManagedPythonException("Adopting the installed vLLM runtime failed; the previous runtime stays in service.", exception);
        }

        BestEffortFile.TryDeleteDirectory(_layout.BackupDirectory);
    }

    private void CleanUpUnadopted()
    {
        BestEffortFile.TryDeleteDirectory(_layout.WorkDirectory);
        BestEffortFile.TryDeleteDirectory(_layout.StagingDirectory);
    }

    /// <summary>A failure that left the adopted runtime in place ends <c>Ready</c> with the error; only one with nothing surviving ends <c>Failed</c>.</summary>
    private void TerminalizeFailure(string sanitizedError)
    {
        var surviving = _store.Read();
        if (surviving is not null && IsCommittedInterpreter(surviving))
        {
            SetTerminal(VllmRuntimePhase.Ready, sanitizedError, surviving);
            return;
        }

        SetTerminal(VllmRuntimePhase.Failed, sanitizedError, surviving);
    }

    private async Task<string> StageProjectFilesAsync(CancellationToken ct)
    {
        if (!File.Exists(_layout.ShippedProjectPath) || !File.Exists(_layout.ShippedLockfilePath))
        {
            throw new ManagedPythonException("The pinned vLLM runtime lockfile is missing from this installation.");
        }

        File.Copy(_layout.ShippedProjectPath, Path.Combine(_layout.StagingDirectory, VllmRuntimeLayout.ProjectFileName), overwrite: true);
        File.Copy(_layout.ShippedLockfilePath, Path.Combine(_layout.StagingDirectory, VllmRuntimeLayout.LockfileName), overwrite: true);
        return await FileSha256.ComputeAsync(_layout.ShippedLockfilePath, ct).ConfigureAwait(false);
    }

    private List<string> Mismatches(InstalledVllmRuntime installed)
    {
        var mismatches = new List<string>();
        Compare(installed.ProfileId, VllmRuntimeLayout.ProfileId, "profileId");
        Compare(installed.PythonMinor, ManagedPythonPins.PythonMinor, "pythonMinor");
        if (installed.VersionId is null && _shippedLockfileSha256.Value is { } shipped)
        {
            // A build missing its lockfile cannot compare; the installed runtime keeps working (Training's precedent).
            Compare(installed.LockfileSha256, shipped, "lockfile");
        }

        if (installed.VersionId is null)
        {
            Compare(installed.ProfileRevision.ToString(CultureInfo.InvariantCulture),
                VllmRuntimeLayout.ProfileRevision.ToString(CultureInfo.InvariantCulture),
                "profileRevision");
        }

        Compare(installed.UvVersion, ManagedPythonPins.UvVersion, "uvVersion");
        if (ManagedPythonPins.IsCurrentPlatformSupported)
        {
            Compare(installed.Rid, ManagedPythonPins.Current.Rid, "rid");
        }

        Compare(installed.PythonInstallDirectory, _toolchain.PythonInstallDirectory, "toolchainStore");
        return mismatches;

        void Compare(string actual, string expected, string name)
        {
            if (!string.Equals(actual, expected, StringComparison.Ordinal))
            {
                mismatches.Add(name);
            }
        }
    }

    private string? ComputeShippedLockfileSha256()
    {
        try
        {
            // Sync by contract: GetStatus() is synchronous, and this hashes a ~200 KB file once per process.
#pragma warning disable MA0045 // Contract-forced: sync GetStatus() contract.
            using var stream = new FileStream(_layout.ShippedLockfilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            return Convert.ToHexStringLower(SHA256.HashData(stream));
#pragma warning restore MA0045
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // All writers take installer, then usage, then policy. Import takes only policy and never waits on the network.
    private async Task<FileStream?> AcquireInstallerOrNullAsync(CancellationToken ct)
    {
        try
        {
            return await ManagedPythonToolchain.AcquireExclusiveLockAsync(_layout.LockPath + ".install", _lockWait, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is ManagedPythonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private async Task<FileStream?> AcquireExclusiveOrNullAsync(CancellationToken ct, TimeSpan? wait = null)
    {
        try
        {
            var lease = await ManagedPythonToolchain.AcquireExclusiveLockAsync(_layout.LockPath, wait ?? _lockWait, ct).ConfigureAwait(false);
            try
            {
                if (!OperatingSystem.IsLinux() || !VllmServerGroups.InUse(_layout))
                {
                    return lease;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(exception, "Could not check shared vLLM process groups.");
            }

            await lease.DisposeAsync().ConfigureAwait(false);
            return null;
        }
        catch (Exception exception) when (exception is ManagedPythonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void SetPhase(VllmRuntimePhase phase)
    {
        lock (_stateLock)
        {
            _phase = phase;
        }
    }

    private void SetTerminal(VllmRuntimePhase phase, string? sanitizedError, InstalledVllmRuntime? installed)
    {
        lock (_stateLock)
        {
            _phase = phase;
            _isRunning = false;
            _sanitizedError = sanitizedError;
            _installed = installed;
            _completedAtUtc = _timeProvider.GetUtcNow();
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    // Thread-safe: both process pipes call it. Host paths are redacted before a line is kept.
    private void AppendLog(string line)
    {
        var redacted = line.Replace(Path.GetDirectoryName(_layout.Root)!, "<cache>", StringComparison.Ordinal);
        if (_homeDirectory.Length > 0)
        {
            redacted = redacted.Replace(_homeDirectory, "<home>", StringComparison.Ordinal);
        }

        lock (_stateLock)
        {
            _logLines.Add(redacted);
            if (_logLines.Count > LogRingCapacity)
            {
                _logLines.RemoveRange(0, _logLines.Count - LogRingCapacity);
            }
        }
    }

    private static VllmRuntimeInstallResult PolicyRefusal(VllmCatalogStore.State policy, string target) =>
        Result(policy.Blocked(target) switch
        {
            VllmCatalogStore.Revoked => VllmRuntimeInstallOutcome.Revoked,
            VllmCatalogStore.Recovery => VllmRuntimeInstallOutcome.InvalidPolicy,
            _ => VllmRuntimeInstallOutcome.SelectionChanged
        });

    private static VllmRuntimeInstallResult Result(VllmRuntimeInstallOutcome outcome, VllmRuntimePrerequisiteReport? report = null)
    {
        return new VllmRuntimeInstallResult
        {
            Outcome = outcome,
            Prerequisites = report
        };
    }

    private static void CreateOwnerOnlyDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
            return;
        }

        Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static void DeleteDirectoryRequired(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new ManagedPythonException("The vLLM runtime could not be removed. Close anything using it and try again.", exception);
        }
    }
}
