namespace XE_Local_AI_Engine.Providers.Vllm.Implementation;

using System.Security.Cryptography;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.Python;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;

internal sealed partial class VllmRuntimeService
{
    // Announcement only. A newer stable build needs a qualified signed wheel set before it is selectable.
    private const string LastObservedRelease = "0.35.0";
    private static readonly DateTimeOffset ReleaseCheckedAt = new(2026, 12, 20, 19, 23, 0, TimeSpan.Zero);

    private const string Refresh = "The vLLM selection changed. Refresh versions and retry.";
    private const string Expired = "The catalog expired or the clock moved back. Import a current signed catalog before installing.";
    private const string InUse = "A server or another installation is using vLLM. Stop it and retry.";

    public string RuntimeId => RuntimeIds.Vllm;

    private string BuiltInId => "xe-" + _shippedLockfileSha256.Value;

    public async Task<RuntimeVersionList> ListVersionsAsync(CancellationToken ct)
    {
        var report = await _probe.ProbeAsync(ct).ConfigureAwait(false);
        var current = _store.Read();
        var policy = PolicyFor(current);
        var choices = new List<RuntimeVersionChoice>();
        Add(BuiltInId, null);
        foreach (var profile in policy.Profiles.Values)
        {
            Add(profile.Id, profile);
        }

        if (current is not null && current.SelectionId != BuiltInId && !policy.Profiles.ContainsKey(current.SelectionId))
        {
            choices.Add(new RuntimeVersionChoice
            {
                Id = current.SelectionId,
                Source = current.VersionId is null ? "XE" : "XE signed",
                Version = current.VllmVersion,
                Installed = true,
                InstalledBytes = current.InstalledBytes,
                BlockedReason = Blocked(policy, current) ?? "This older bundled environment has a different lock. Select the current XE bundle or a signed profile.",
                Components = []
            });
        }

        var recommended = policy.Catalog?.RecommendedId ?? BuiltInId;
        return new RuntimeVersionList
        {
            Generation = policy.Generation(current),
            ActiveId = current?.SelectionId,
            PreviousId = current?.PreviousId,
            RecommendedId = choices.FirstOrDefault(row => row.Id == recommended && row.BlockedReason is null)?.Id,
            LatestStable = policy.Catalog?.LatestStable ?? LastObservedRelease,
            ObservedAtUtc = policy.Catalog?.IssuedAtUtc ?? ReleaseCheckedAt,
            CanImport = _catalog.CanImport && !policy.Broken,
            Notice = Notice(policy, current),
            RetainedBytes = choices.Where(row => row.Id != current?.SelectionId).Sum(static row => row.InstalledBytes ?? 0),
            Choices = choices
        };

        void Add(string id, VllmProfile? profile)
        {
            var installed = ReceiptFor(id);
            var damaged = policy.Saved.Damaged.Contains(id, StringComparer.Ordinal) || (installed is not null && !IsCommittedInterpreter(installed));
            var needsInstall = installed is null || damaged;
            var reason = policy.Blocked(id) ?? profile?.Blocked(report.Gpu);
            if (installed is not null && !damaged)
            {
                reason ??= Blocked(policy, installed);
            }

            if (!report.Supported)
            {
                reason ??= "This host does not meet the Linux x64 and NVIDIA prerequisites.";
            }

            if (needsInstall && profile is not null && !Fresh(policy))
            {
                reason ??= Expired;
            }

            if (needsInstall && policy.Retained.Contains(id))
            {
                reason ??= "This version needs a current signed catalog before it can be reinstalled.";
            }

            var components = new List<RuntimeComponentVersion>();
            if (profile is not null)
            {
                foreach (var name in new[]
                         {
                             "torch",
                             "torchvision",
                             "torchaudio",
                             "flashinfer-python",
                             "flashinfer-cubin",
                             "flashinfer-jit-cache",
                             "transformers",
                             "xgrammar"
                         })
                {
                    components.Add(Component(name, profile.Package(name)));
                }

                components.Add(Component("Driver ≥", profile.MinDriver));
                components.Add(Component("Compute", profile.Compute));
            }
            else
            {
                components.Add(Component("torch", installed?.TorchVersion ?? "2.14.0+cu130"));
                components.Add(Component("FlashInfer", installed?.FlashInferVersion ?? "0.7.3"));
            }

            components.Add(Component("Python", profile?.Python ?? installed?.PythonVersion ?? ManagedPythonPins.PythonMinor));
            components.Add(Component("uv", ManagedPythonPins.UvVersion));
            components.Add(Component("CUDA", profile?.Cuda ?? installed?.TorchCudaVersion ?? "13.0"));
            choices.Add(new RuntimeVersionChoice
            {
                Id = id,
                Version = profile is null ? "0.34.0" : $"{profile.Package("vllm")} (r{profile.Revision})",
                Source = profile is null ? "XE" : "XE signed",
                Installed = installed is not null || id == current?.SelectionId,
                InstallationVerified = !needsInstall && reason is null && (id != current?.SelectionId || InstalledVllmRuntimeStore.SameInstallation(installed, current)),
                InstalledBytes = installed is { InstalledBytes: 0, VersionId: null } ? _legacyBytes.Value : installed?.InstalledBytes,
                DownloadBytes = needsInstall ? profile?.DownloadBytes : 0,
                RequiredFreeBytes = needsInstall ? profile?.FreeBytes ?? VllmRuntimePrerequisiteProbe.RequiredFreeDiskBytes : 0,
                BlockedReason = reason,
                Components = components
            });
        }
    }

    public async Task<RuntimeActionResult> ImportAsync(string document, CancellationToken ct)
    {
        if (!_catalog.CanImport)
        {
            return Refuse(VllmCatalogStore.NoRoot, RuntimeActionOutcome.Unsupported);
        }

        try
        {
            if (await _catalog.ImportAsync(document, _store, ct).ConfigureAwait(false))
            {
                StateChanged?.Invoke(this, EventArgs.Empty);
            }

            return new RuntimeActionResult
            {
                Outcome = RuntimeActionOutcome.Completed
            };
        }
        catch (InvalidDataException exception)
        {
            return Refuse(exception.Message);
        }
        catch (Exception exception) when (exception is CryptographicException or UnauthorizedAccessException or IOException or ManagedPythonException or FormatException)
        {
            return Refuse("Could not verify or store the signed vLLM catalog. The previous policy is unchanged.");
        }
    }

    public async Task<RuntimeActionResult> SelectAsync(string versionId, long expectedGeneration, bool allowDownload, CancellationToken ct)
    {
        var list = await ListVersionsAsync(ct).ConfigureAwait(false);
        var choice = list.Choices.FirstOrDefault(row => row.Id == versionId);
        if (list.Generation != expectedGeneration || choice is null)
        {
            return Refuse(Refresh);
        }

        if (choice.BlockedReason is { } blocked)
        {
            return Refuse(blocked);
        }

        if (!choice.InstallationVerified && !allowDownload)
        {
            var profile = _catalog.Read().Profiles.GetValueOrDefault(versionId);
            if (profile is null || !BootstrapPresent(profile))
            {
                return Refuse("Offline installation needs the pinned uv, Python and wheel set. Confirm a download to install missing components.");
            }

            var directory = _layout.Project(versionId);
            var missing = profile.Wheels.FirstOrDefault(w => !File.Exists(Path.Combine(directory, "wheels", w.Filename)));
            if (missing is not null)
            {
                return Refuse($"The offline wheel set is missing {missing.Name} {missing.Version}. Confirm a download before retrying.");
            }
        }

        var result = await StartAsync(versionId, expectedGeneration, allowDownload, ct).ConfigureAwait(false);
        return result.Outcome switch
        {
            VllmRuntimeInstallOutcome.Started => new RuntimeActionResult
            {
                Outcome = RuntimeActionOutcome.Started
            },
            VllmRuntimeInstallOutcome.Repaired => new RuntimeActionResult
            {
                Outcome = RuntimeActionOutcome.Completed
            },
            VllmRuntimeInstallOutcome.SelectionChanged => Refuse(Refresh),
            VllmRuntimeInstallOutcome.Revoked => Refuse(VllmCatalogStore.Revoked),
            VllmRuntimeInstallOutcome.InvalidPolicy => Refuse(VllmCatalogStore.Recovery),
            VllmRuntimeInstallOutcome.InsufficientDisk => Refuse("The selected environment and staging files will not fit.", RuntimeActionOutcome.InsufficientDisk),
            VllmRuntimeInstallOutcome.AlreadyRunning or VllmRuntimeInstallOutcome.InUse => Refuse(InUse, RuntimeActionOutcome.Busy),
            _ => Refuse("Check the profile, hardware and installation prerequisites before retrying.")
        };
    }

    private static RuntimeActionResult Refuse(string reason, RuntimeActionOutcome outcome = RuntimeActionOutcome.Refused) =>
        new()
        {
            Outcome = outcome,
            Message = reason
        };

    private static RuntimeComponentVersion Component(string name, string version) =>
        new()
        {
            Name = name,
            Version = version
        };

    private static string? Blocked(VllmCatalogStore.State policy, InstalledVllmRuntime installed)
    {
        var denied = policy.Blocked(installed.SelectionId);
        if (denied is not null || installed.VersionId is null)
        {
            return denied;
        }

        if (policy.Saved.Damaged.Contains(installed.VersionId, StringComparer.Ordinal))
        {
            return VllmCatalogStore.DamageNotice;
        }

        return policy.Profiles.TryGetValue(installed.VersionId, out var profile)
               && installed.SnapshotSha256 == Convert.ToHexStringLower(SHA256.HashData(profile.Snapshot))
               && installed.VllmVersion == profile.Package("vllm") && installed.TorchVersion == profile.Package("torch")
               && installed.PythonVersion == profile.Python && installed.FlashInferVersion == profile.Package("flashinfer-python")
               && installed.TorchCudaVersion == profile.Cuda && installed.ProfileRevision == profile.Revision
            ? null
            : "The active profile cannot be verified against this catalog. Select another verified version.";
    }

    private bool Fresh(VllmCatalogStore.State policy)
    {
        var now = _timeProvider.GetUtcNow();
        return policy.Saved.AcceptedAtUtc <= now && policy.Catalog?.ExpiresAtUtc > now;
    }

    private string? Notice(VllmCatalogStore.State policy, InstalledVllmRuntime? current)
    {
        if (policy.Broken)
        {
            return VllmCatalogStore.Recovery;
        }

        if (current is not null && Blocked(policy, current) is { } reason)
        {
            return reason;
        }

        return policy.Catalog is not null && !Fresh(policy) ? Expired : null;
    }

    private InstalledVllmRuntime? FindInstallation(string id)
    {
        var installed = ReceiptFor(id);
        return IsCommittedInterpreter(installed) ? installed : null;
    }

    private InstalledVllmRuntime? ReceiptFor(string id)
    {
        var directory = _layout.Project(id == BuiltInId ? null : id);
        var state = new InstalledVllmRuntimeStore(VllmRuntimeLayout.TreeStatePathIn(directory)).Read();
        return state?.SelectionId == id ? state : null;
    }

    private long? LegacyBytes()
    {
        try
        {
            return DirectoryBytes(_layout.VenvDirectory);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static long DirectoryBytes(string path) =>
        new DirectoryInfo(path)
            .EnumerateFiles("*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = false
            })
            .Sum(static file => file.Length);

    private bool TrustedDirectory(string directory) =>
        new DirectoryInfo(_layout.Root).LinkTarget is null && new DirectoryInfo(_layout.VersionsDirectory).LinkTarget is null
                                                           && new DirectoryInfo(directory).LinkTarget is null && new DirectoryInfo(Path.Combine(directory, ".venv")).LinkTarget is null;
}
