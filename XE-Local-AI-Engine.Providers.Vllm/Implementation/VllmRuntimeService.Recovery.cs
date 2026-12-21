namespace XE_Local_AI_Engine.Providers.Vllm.Implementation;

using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Python;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;

internal sealed partial class VllmRuntimeService
{
    private VllmCatalogStore.State PolicyFor(InstalledVllmRuntime? active) =>
        active is null && !_store.IsConfirmedAbsent() ? VllmCatalogStore.State.Invalid : _catalog.Read();

    private bool TrustedStaging() =>
        TrustedDirectory(_layout.VenvDirectory) &&
        new DirectoryInfo(_layout.WorkDirectory).LinkTarget is null &&
        new DirectoryInfo(_layout.StagingDirectory).LinkTarget is null &&
        new DirectoryInfo(_layout.BackupDirectory).LinkTarget is null;

    public async Task RecoverInterruptedAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux() || !Directory.Exists(_layout.Root))
        {
            return;
        }

        try
        {
            var uid = LinuxFileStatus.EffectiveUserId;
            if (!LinuxFileStatus.IsOwnerOnlyDirectory(_layout.Root, uid))
            {
                return;
            }

            var installer = await AcquireInstallerOrNullAsync(ct).ConfigureAwait(false);
            if (installer is null)
            {
                return;
            }

            await using var releaseInstaller = installer.ConfigureAwait(false);
            var exclusive = await AcquireExclusiveOrNullAsync(ct).ConfigureAwait(false);
            if (exclusive is null)
            {
                return;
            }

            await using var releaseUse = exclusive.ConfigureAwait(false);
            var active = _store.Read();
            var policy = PolicyFor(active);
            if (policy.Broken || !TrustedStaging())
            {
                return;
            }

            // Only settle a legacy swap with an identifiable committed side. Leave ambiguous trees for repair.
            if (!Directory.Exists(_layout.BackupDirectory) || active is { VersionId: null } &&
                LinuxFileStatus.IsOwnerOnlyDirectory(_layout.BackupDirectory, uid) &&
                (Matches(_layout.BackupDirectory) || Matches(_layout.VenvDirectory)))
            {
                Recover();
            }

            await PreserveLegacyReceiptAsync(active, ct).ConfigureAwait(false);
            if (Directory.Exists(_layout.VersionsDirectory))
            {
                foreach (var id in new DirectoryInfo(_layout.VersionsDirectory).EnumerateDirectories().Select(static directory => directory.Name))
                {
                    ct.ThrowIfCancellationRequested();
                    if (VllmProfile.IsDigest(id))
                    {
                        await DiscardIncompleteAsync(id, policy.Profiles.GetValueOrDefault(id), ct).ConfigureAwait(false);
                    }
                }
            }

            bool Matches(string path) =>
                InstalledVllmRuntimeStore.SameInstallation(new InstalledVllmRuntimeStore(VllmRuntimeLayout.TreeStatePathIn(path)).Read(), active);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ManagedPythonException)
        {
            _logger.LogWarning(exception, "Could not reconcile an interrupted vLLM installation. Retry from runtime management.");
        }
    }

    // Pre-swap installations had only an active record. Retain its identity before switching away.
    // The usual project check and live verification still run on rollback.
    private async Task PreserveLegacyReceiptAsync(InstalledVllmRuntime? active, CancellationToken ct)
    {
        if (active is not { VersionId: null } || active.SelectionId != BuiltInId)
        {
            return;
        }

        var receipt = new InstalledVllmRuntimeStore(_layout.TreeStatePath);
        if (!receipt.IsConfirmedAbsent() || !IsCommittedInterpreter(active))
        {
            return;
        }

        try
        {
            await CheckProjectAsync(_layout.VenvDirectory, active, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ManagedPythonException)
        {
            _logger.LogWarning(exception, "Could not retain the legacy vLLM installation for rollback. Its files were left in place.");
            return;
        }

        await receipt.WriteAsync(active).ConfigureAwait(false);
    }

    [SupportedOSPlatform("linux")]
    private async Task DiscardIncompleteAsync(string id, VllmProfile? profile, CancellationToken ct)
    {
        try
        {
            var directory = _layout.Project(id);
            if (!TrustedDirectory(directory) || !LinuxFileStatus.IsOwnerOnlyDirectory(directory, LinuxFileStatus.EffectiveUserId)
                                             || !await OwnsStagingAsync(new FileInfo(Path.Combine(directory, InstallMarker)), id, ct).ConfigureAwait(false))
            {
                return;
            }

            // A rotated catalog may no longer identify wheel names. The marker still identifies the unfinished venv.
            BestEffortFile.TryDeleteDirectory(Path.Combine(directory, ".venv"));
            if (profile is not null)
            {
                VllmWheelhouse.DiscardPartialDownloads(profile, directory);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "Could not remove incomplete vLLM files. The next startup will retry.");
        }
    }

    private const string InstallMarker = ".xe-installing";

    private static async Task<bool> OwnsStagingAsync(FileInfo marker, string id, CancellationToken ct) =>
        marker.Exists && marker.Length == id.Length && marker.LinkTarget is null &&
        (!OperatingSystem.IsLinux() || LinuxFileStatus.TryAppendIdentity(marker.FullName, directory: false, null)) &&
        await File.ReadAllTextAsync(marker.FullName, ct).ConfigureAwait(false) == id;

    /// <summary>
    ///     Drops an interrupted install's leftovers and settles a swap that died with a parked venv: a live tree the record
    ///     names was committed and the parked one goes; otherwise the parked tree is renamed back. The caller holds the lock.
    /// </summary>
    /// <remarks>The commit point is the record write: a live tree renamed in before it is not named by the record, which still describes the parked tree.</remarks>
    /// <returns>Whether the parked tree was renamed back.</returns>
    internal bool Recover()
    {
        BestEffortFile.TryDeleteDirectory(_layout.StagingDirectory);
        BestEffortFile.TryDeleteDirectory(_layout.WorkDirectory);
        if (!Directory.Exists(_layout.BackupDirectory))
        {
            return false;
        }

        if (Directory.Exists(_layout.VenvDirectory))
        {
            if (InstalledVllmRuntimeStore.SameInstallation(new InstalledVllmRuntimeStore(_layout.TreeStatePath).Read(), _store.Read()))
            {
                BestEffortFile.TryDeleteDirectory(_layout.BackupDirectory);
                return false;
            }

            Directory.Move(_layout.VenvDirectory, _layout.StagingDirectory);
        }

        Directory.Move(_layout.BackupDirectory, _layout.VenvDirectory);
        BestEffortFile.TryDeleteDirectory(_layout.StagingDirectory);
        return true;
    }
}
