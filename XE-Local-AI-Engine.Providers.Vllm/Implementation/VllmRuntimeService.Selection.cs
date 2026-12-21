namespace XE_Local_AI_Engine.Providers.Vllm.Implementation;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Python;
using XE_Local_AI_Engine.Providers.Python.Implementation;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;

internal sealed partial class VllmRuntimeService
{
    private const string DistributionProbe = """
                                             import importlib.metadata as md, json, re
                                             print("XE-DISTRIBUTIONS " + json.dumps({re.sub(r"[-_.]+", "-", p.name).lower(): p.version for p in md.distributions()}))
                                             """;

    private string PythonPath(VllmProfile profile) =>
        Path.Combine(_toolchain.PythonInstallDirectory, $"cpython-{profile.Python}-linux-x86_64-gnu", "bin", "python" + ManagedPythonPins.PythonMinor);

    private bool BootstrapPresent(VllmProfile profile) =>
        File.Exists(_toolchain.PinnedUvExecutable) && File.Exists(PythonPath(profile));

    // A verified, content-identical metadata change needs one full check per host, not one per start.
    private volatile string? _verifiedEnvironment;

    public Task<bool> VerifyBeforeStartAsync(InstalledVllmRuntime installed, CancellationToken ct) =>
        VerifyFilesAsync(installed, allowStamp: true, ct);

    private async Task<bool> VerifyFilesAsync(InstalledVllmRuntime installed, bool allowStamp, CancellationToken ct)
    {
        if (installed.VersionId is not { } id || !VllmProfile.IsDigest(id) || !IsCommittedInterpreter(installed))
        {
            return false;
        }

        var directory = _layout.Project(id);
        try
        {
            var stamp = await VllmEnvironmentIntegrity.ComputeAsync(directory, ct, metadataOnly: true).ConfigureAwait(false);
            var identity = $"{id}:{installed.EnvironmentSha256}:{stamp}";
            if (allowStamp && (stamp == installed.EnvironmentStamp || identity == _verifiedEnvironment))
            {
                return true;
            }

            if (await VllmEnvironmentIntegrity.ComputeAsync(directory, ct, allowStamp ? null : AppendLog).ConfigureAwait(false) == installed.EnvironmentSha256)
            {
                _verifiedEnvironment = identity;
                return true;
            }
        }
        catch (ManagedPythonException exception)
        {
            _logger.LogWarning(exception, "The vLLM environment contains a missing or unexpected entry.");
        }

        // A confirmed mismatch invalidates the receipt on every node, even when the caller leaves.
        var writer = await _catalog.AcquireAsync(CancellationToken.None).ConfigureAwait(false);
        await using (writer.ConfigureAwait(false))
        {
            var policy = _catalog.Read();
            if (!policy.Broken && !policy.Saved.Damaged.Contains(id, StringComparer.Ordinal) &&
                InstalledVllmRuntimeStore.SameInstallation(FindInstallation(id), installed))
            {
                await _catalog.WriteAsync(policy.Saved with
                {
                    Generation = policy.NextGeneration(_store.Read()),
                    Damaged = [.. policy.Saved.Damaged, id]
                }, CancellationToken.None).ConfigureAwait(false);
            }
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
        return false;
    }

    private async Task RunSelectionAsync(string gpuUuid, long expected, VllmProfile? profile, InstalledVllmRuntime? installed, bool download, bool preparing, CancellationToken ct)
    {
        try
        {
            var directory = _layout.Project(profile?.Id);
            if (!TrustedDirectory(directory))
            {
                throw new ManagedPythonException("A linked vLLM installation directory cannot be used.");
            }

            CreateOwnerOnlyDirectory(_layout.Root);
            CreateOwnerOnlyDirectory(_layout.WorkDirectory);
            var home = Path.Combine(_layout.WorkDirectory, ".home");
            var tmp = Path.Combine(_layout.WorkDirectory, ".tmp");
            CreateOwnerOnlyDirectory(home);
            CreateOwnerOnlyDirectory(tmp);
            var fresh = installed is null;
            if (installed is not null)
            {
                SetPhase(VllmRuntimePhase.Verifying);
            }

            if (installed?.VersionId is not null && !await VerifyFilesAsync(installed, allowStamp: false, ct).ConfigureAwait(false))
            {
                throw new ManagedPythonException("The vLLM environment changed. Check runtime versions before reinstalling.");
            }

            if (profile is not null)
            {
                await PrepareProfileAsync(profile, directory, home, tmp, fresh, download, ct).ConfigureAwait(false);
            }

            FileStream? acquired = null;
            if (preparing)
            {
                AppendLog("Waiting for exclusive access to verify the GPU. Stop any running vLLM server.");
                acquired = await AcquireExclusiveOrNullAsync(ct, TimeSpan.FromMinutes(2)).ConfigureAwait(false) ?? throw new ManagedPythonException(InUse);
            }

            await using var release = (acquired ?? Stream.Null).ConfigureAwait(false);
            var policy = _catalog.Read();
            if (policy.Generation(_store.Read()) != expected || policy.Blocked(profile?.Id ?? BuiltInId) is not null || fresh && !Fresh(policy))
            {
                throw new ManagedPythonException(policy.Blocked(profile?.Id ?? BuiltInId) ?? Refresh);
            }

            SetPhase(VllmRuntimePhase.Verifying);
            if (installed is not null)
            {
                await CheckProjectAsync(directory, installed, ct).ConfigureAwait(false);
            }

            var verified = await VerifyAsync(directory, home, tmp, gpuUuid, ct).ConfigureAwait(false);
            var candidate = installed ?? await CreateReceiptAsync(profile!, directory, ct).ConfigureAwait(false);
            CheckVersions(candidate, verified);
            await ActivateAsync(candidate, expected, swap: false, fresh, ct).ConfigureAwait(false);
            AppendLog($"Verified vLLM {candidate.VllmVersion}, torch {candidate.TorchVersion}, CUDA {candidate.TorchCudaVersion} and FlashInfer {candidate.FlashInferVersion}.");
            SetTerminal(VllmRuntimePhase.Ready, null, candidate);
        }
        catch (OperationCanceledException)
        {
            TerminalizeFailure("The vLLM version change was cancelled.");
        }
        catch (ManagedPythonException exception)
        {
            TerminalizeFailure(exception.Message);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Preparing a vLLM version failed.");
            TerminalizeFailure("The selected vLLM installation could not be verified. The previous selection was kept.");
        }
        finally
        {
            BestEffortFile.TryDeleteDirectory(_layout.WorkDirectory);
            if (installed is null && profile is not null && OperatingSystem.IsLinux())
            {
                await DiscardIncompleteAsync(profile.Id, profile, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private async Task PrepareProfileAsync(VllmProfile profile, string directory, string home, string tmp, bool fresh, bool download, CancellationToken ct)
    {
        var uv = _toolchain.PinnedUvExecutable;
        var python = PythonPath(profile);
        var environment = ManagedPythonEnvironment.BuildUvEnvironment(home, tmp, Path.Combine(_layout.WorkDirectory, "uv"), _toolchain.PythonInstallDirectory);
        if (!File.Exists(uv) && download && fresh)
        {
            uv = await _acquirer.EnsureUvAsync(_toolchain.Root, AppendLog, ct).ConfigureAwait(false);
        }

        if (!File.Exists(uv) || !await FileSha256.MatchesAsync(uv, profile.UvSha256, ct).ConfigureAwait(false))
        {
            throw new ManagedPythonException("The pinned uv executable is missing or changed.");
        }

        if (!File.Exists(python) && fresh && download && await _runner.RunAsync(uv, ["python", "install", "--no-bin", profile.Python],
                environment, _layout.WorkDirectory, AppendLog, SyncTimeout, ct).ConfigureAwait(false) != 0)
        {
            throw new ManagedPythonException("Could not provision the exact managed Python interpreter.");
        }

        if (!File.Exists(python) || !await FileSha256.MatchesAsync(python, profile.PythonSha256, ct).ConfigureAwait(false))
        {
            throw new ManagedPythonException("The managed Python interpreter is missing or changed.");
        }

        environment["UV_OFFLINE"] = "1";
        environment["UV_PYTHON_DOWNLOADS"] = "never";
        environment["UV_LINK_MODE"] = "copy";
        if (fresh)
        {
            SetPhase(VllmRuntimePhase.InstallingPackages);
            var repair = await PrepareCandidateAsync(directory, profile.Id, ct).ConfigureAwait(false);
            using var client = _clients?.CreateClient(nameof(VllmWheelhouse)) ?? throw new ManagedPythonException("The vLLM installer is unavailable.");
            await VllmWheelhouse.StageAsync(client, profile, directory, download, AppendLog, ct).ConfigureAwait(false);
            // A repair owns the old environment only after every replacement wheel passed verification.
            if (repair)
            {
                await MarkInstallingAsync(directory, profile.Id, ct).ConfigureAwait(false);
            }

            DeleteDirectoryRequired(Path.Combine(directory, ".venv"));
            AppendLog("Installing the verified wheels locally.");
            // Pin the patch. A path request makes uv prefer its moving minor-version alias.
            if (await _runner.RunAsync(uv, [
                    "sync", "--quiet", "--project", directory, "--frozen", "--no-build", "--no-index", "--offline",
                    "--no-python-downloads", "--python", profile.Python
                ], environment, directory, AppendLog, SyncTimeout, ct).ConfigureAwait(false) != 0)
            {
                throw new ManagedPythonException("Installing the verified wheel set failed.");
            }
        }

        var interpreter = VllmRuntimeLayout.InterpreterIn(directory);
        var homeLine = "home = " + Path.GetDirectoryName(python);
        var config = new FileInfo(Path.Combine(directory, ".venv", "pyvenv.cfg"));
        if (!PinnedInterpreter(directory, profile) || config.LinkTarget is not null || config.Length > 8192
            || !(await File.ReadAllLinesAsync(config.FullName, ct).ConfigureAwait(false)).Contains(homeLine, StringComparer.Ordinal))
        {
            throw new ManagedPythonException("The selected vLLM environment is not pinned to its exact Python installation.");
        }

        if (!await FileSha256.MatchesAsync(Path.Combine(directory, VllmRuntimeLayout.ProjectFileName), Hash(VllmWheelhouse.Project(profile)), ct).ConfigureAwait(false)
            || !await FileSha256.MatchesAsync(Path.Combine(directory, VllmRuntimeLayout.LockfileName), Hash(VllmWheelhouse.Lock(profile)), ct).ConfigureAwait(false))
        {
            throw new ManagedPythonException("The vLLM environment no longer matches the signed project and interpreter.");
        }

        if (await _runner.RunAsync(uv, ["pip", "check", "--offline", "--no-python-downloads", "--python", interpreter],
                environment, directory, AppendLog, VerifyTimeout, ct).ConfigureAwait(false) != 0)
        {
            throw new ManagedPythonException("The selected vLLM environment contains conflicting dependencies.");
        }

        string? versions = null;
        const string marker = "XE-DISTRIBUTIONS ";
        var exit = await _runner.RunAsync(interpreter, ["-I", "-B", "-c", DistributionProbe], environment, directory, line =>
        {
            if (line.StartsWith(marker, StringComparison.Ordinal) && line.Length <= 65536)
            {
                versions = line[marker.Length..];
            }
        }, VerifyTimeout, ct).ConfigureAwait(false);
        if (exit != 0 || versions is null || JsonSerializer.Deserialize<Dictionary<string, string>>(versions) is not { } found
            || profile.Wheels.Length != found.Count || profile.Wheels.Any(wheel => found.GetValueOrDefault(wheel.Name) != wheel.Version))
        {
            throw new ManagedPythonException("Installed distributions differ from the signed vLLM wheel set.");
        }
    }

    private bool PinnedInterpreter(string directory, VllmProfile profile)
    {
        var python = PythonPath(profile);
        var path = VllmRuntimeLayout.InterpreterIn(directory);
        return new DirectoryInfo(Path.GetDirectoryName(path)!).LinkTarget is null &&
               new DirectoryInfo(Path.GetDirectoryName(python)!).LinkTarget is null &&
               new DirectoryInfo(Path.GetDirectoryName(Path.GetDirectoryName(python))!).LinkTarget is null &&
               new FileInfo(python).LinkTarget is null && new FileInfo(path).LinkTarget == python;
    }

    private static Task MarkInstallingAsync(string directory, string id, CancellationToken ct) =>
        SecureFilePermissions.WriteAllBytesAtomicAsync(Path.Combine(directory, InstallMarker), Encoding.UTF8.GetBytes(id), ct);

    private async Task<bool> PrepareCandidateAsync(string directory, string id, CancellationToken ct)
    {
        CreateOwnerOnlyDirectory(_layout.VersionsDirectory);
        CreateOwnerOnlyDirectory(directory);
        var marker = new FileInfo(Path.Combine(directory, InstallMarker));
        var receipt = new InstalledVllmRuntimeStore(VllmRuntimeLayout.TreeStatePathIn(directory));
        var installed = receipt.Read();
        var repair = installed?.VersionId == id && (_catalog.Read().Saved.Damaged.Contains(id, StringComparer.Ordinal) || !IsCommittedInterpreter(installed));
        if ((!repair && (!receipt.IsConfirmedAbsent() || _store.Read()?.SelectionId == id)) || marker.LinkTarget is not null)
        {
            throw new ManagedPythonException("This vLLM installation has an unreadable or active receipt. Restore it before reinstalling.");
        }

        if (marker.Exists)
        {
            if (!await OwnsStagingAsync(marker, id, ct).ConfigureAwait(false))
            {
                throw new ManagedPythonException("The interrupted vLLM installation belongs to another profile.");
            }

            return false;
        }

        if (!repair)
        {
            if (Directory.EnumerateFileSystemEntries(directory).Any(static path => Path.GetFileName(path) != "wheels"))
            {
                throw new ManagedPythonException("The vLLM version directory contains unrecognized files. No files were replaced.");
            }

            await MarkInstallingAsync(directory, id, ct).ConfigureAwait(false);
        }

        return repair;
    }

    private async Task<InstalledVllmRuntime> CreateReceiptAsync(VllmProfile profile, string directory, CancellationToken ct) =>
        new()
        {
            VersionId = profile.Id,
            EnvironmentStamp = await VllmEnvironmentIntegrity.ComputeAsync(directory, ct, metadataOnly: true).ConfigureAwait(false),
            EnvironmentSha256 = await VllmEnvironmentIntegrity.ComputeAsync(directory, ct, AppendLog).ConfigureAwait(false),
            ProfileId = VllmRuntimeLayout.ProfileId,
            ProfileRevision = profile.Revision,
            Rid = profile.Rid,
            PythonMinor = ManagedPythonPins.PythonMinor,
            PythonInstallDirectory = _toolchain.PythonInstallDirectory,
            UvVersion = profile.Uv,
            PythonVersion = profile.Python,
            VllmVersion = profile.Package("vllm"),
            TorchVersion = profile.Package("torch"),
            TorchCudaVersion = profile.Cuda,
            FlashInferVersion = profile.Package("flashinfer-python"),
            InstalledAtUtc = _timeProvider.GetUtcNow(),
            InstalledBytes = DirectoryBytes(directory),
            ProjectSha256 = Hash(VllmWheelhouse.Project(profile)),
            LockfileSha256 = await FileSha256.ComputeAsync(Path.Combine(directory, VllmRuntimeLayout.LockfileName), ct).ConfigureAwait(false),
            SnapshotSha256 = Convert.ToHexStringLower(SHA256.HashData(profile.Snapshot))
        };

    private static string Hash(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static void CheckVersions(InstalledVllmRuntime candidate, JsonElement actual)
    {
        if (actual.GetProperty("python").GetString() != candidate.PythonVersion || actual.GetProperty("torch").GetString() != candidate.TorchVersion
                                                                                || actual.GetProperty("vllm").GetString() != candidate.VllmVersion ||
                                                                                actual.GetProperty("flashinfer").GetString() != candidate.FlashInferVersion
                                                                                || actual.GetProperty("cuda").GetString() != candidate.TorchCudaVersion)
        {
            throw new ManagedPythonException("The probed Python, vLLM, CUDA, torch or FlashInfer version differs from the selected profile.");
        }
    }

    private async Task CheckProjectAsync(string directory, InstalledVllmRuntime installed, CancellationToken ct)
    {
        var projectSha = installed.ProjectSha256 ?? await FileSha256.ComputeAsync(_layout.ShippedProjectPath, ct).ConfigureAwait(false);
        if (Mismatches(installed).Count != 0
            || !await FileSha256.MatchesAsync(Path.Combine(directory, VllmRuntimeLayout.LockfileName), installed.LockfileSha256, ct).ConfigureAwait(false)
            || !await FileSha256.MatchesAsync(Path.Combine(directory, VllmRuntimeLayout.ProjectFileName), projectSha, ct).ConfigureAwait(false))
        {
            throw new ManagedPythonException("The selected environment has changed. Check the vLLM project and lockfile.");
        }
    }

    private async Task ActivateAsync(InstalledVllmRuntime candidate, long expected, bool swap, bool fresh, CancellationToken ct)
    {
        var writer = await _catalog.AcquireAsync(ct).ConfigureAwait(false);
        await using var release = writer.ConfigureAwait(false);
        var previous = _store.Read();
        var policy = PolicyFor(previous);
        var repair = fresh && candidate.VersionId is { } target && policy.Saved.Damaged.Contains(target, StringComparer.Ordinal);
        if (expected != policy.Generation(previous) || policy.Blocked(candidate.SelectionId) is not null
                                                    || (!repair && Blocked(policy, candidate) is not null)
                                                    || fresh && candidate.VersionId is { } version && (!Fresh(policy) || policy.Retained.Contains(version)))
        {
            throw new ManagedPythonException(Refresh);
        }

        candidate.Generation = policy.NextGeneration(previous);
        candidate.PreviousId = previous?.SelectionId == candidate.SelectionId ? previous.PreviousId : previous?.SelectionId;
        ct.ThrowIfCancellationRequested();
        if (swap)
        {
            await SwapAsync(candidate).ConfigureAwait(false);
        }
        else
        {
            await PreserveLegacyReceiptAsync(previous, ct).ConfigureAwait(false);
            // Only a verified, still-authorized target may receive a reusable offline receipt.
            if (fresh && candidate.VersionId is { } id)
            {
                var document = policy.Saved.Document ?? throw new ManagedPythonException(VllmCatalogStore.Recovery);
                await SecureFilePermissions.WriteAllBytesAtomicAsync(VllmCatalogStore.ReceiptPath(_layout.Project(id)), Encoding.UTF8.GetBytes(document),
                    CancellationToken.None).ConfigureAwait(false);
                var receipt = new InstalledVllmRuntimeStore(VllmRuntimeLayout.TreeStatePathIn(_layout.Project(id)));
                await receipt.WriteAsync(candidate).ConfigureAwait(false);
                if (repair)
                {
                    await _catalog.WriteAsync(policy.Saved with
                    {
                        Generation = candidate.Generation,
                        Damaged = [.. policy.Saved.Damaged.Where(item => item != id)]
                    }, CancellationToken.None).ConfigureAwait(false);
                }

                // The tree is now verified. Failure to clear its marker must leave the active pointer untouched.
                File.Delete(Path.Combine(_layout.Project(id), InstallMarker));
            }

            await _store.WriteAsync(candidate).ConfigureAwait(false);
        }
    }
}
