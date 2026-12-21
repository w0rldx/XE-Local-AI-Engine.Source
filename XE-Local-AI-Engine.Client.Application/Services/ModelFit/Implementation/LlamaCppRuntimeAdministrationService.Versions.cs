namespace XE_Local_AI_Engine.Client.Services.ModelFit.Implementation;

using System.Runtime.InteropServices;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;

internal sealed partial class LlamaCppRuntimeAdministrationService
{
    private const string RefreshVersions = "The llama.cpp selection changed. Refresh the runtime versions and retry.";

    public async Task<RuntimeVersionList> ListVersionsAsync(CancellationToken ct)
    {
        var status = await GetStatusAsync(refresh: false, ct);
        InstalledRuntimeState? inventory;
        try
        {
            inventory = await _installedRuntimeStore.ReadInventoryAsync(ct);
        }
        catch (LlamaRuntimeException exception)
        {
            return new RuntimeVersionList
            {
                Generation = 0,
                RetainedBytes = 0,
                Notice = exception.Message,
                CanImport = false,
                Choices = []
            };
        }

        var active = inventory is { Removed: false } ? inventory : null;
        var activeId = active is null ? null : LlamaCppBuildReceipt.Key(active.Tag, active.Variant);
        var snapshot = _updateState.Current;
        var selected = status.SelectedVariant;
        var choices = new Dictionary<string, RuntimeVersionChoice>(StringComparer.Ordinal);
        var blocked = status switch
        {
            { OverrideVariant: not null } => OverrideActiveMessage,
            _ when active?.SourceBuildPath is not null => SourceBuildInstalledMessage,
            { RunningProcessCount: > 0 } => EjectRunningModelsMessage,
            _ when await _nodeRuntimeSettings.GetKeepModelWarmEnabledAsync(ct) => KeepModelWarmBlockedMessage,
            _ => null
        };

        foreach (var build in inventory?.Builds ?? [])
        {
            Add(build.Tag, build.Variant, build, await _binaryManager.IsBuildUnchangedAsync(build, ct));
        }

        if (active is not null)
        {
            Add(active.Tag, active.Variant, null);
        }

        Add(status.RecommendedTag, selected, null);
        if (status.UpstreamLatestTag is { } latest)
        {
            Add(latest, selected, null);
        }

        return new RuntimeVersionList
        {
            Generation = inventory?.Generation ?? 0,
            ActiveId = status.OverrideVariant is null ? activeId : null,
            PreviousId = inventory?.PreviousId,
            RecommendedId = LlamaCppBuildReceipt.Key(status.RecommendedTag, selected),
            LatestStable = status.UpstreamLatestTag,
            ObservedAtUtc = snapshot.UpstreamObservedAtUtc,
            Notice = blocked ?? snapshot.UpstreamWarning,
            CanImport = false,
            RetainedBytes = choices.Values.Where(row => row.Id != activeId).Sum(static row => row.InstalledBytes ?? 0),
            Choices = [.. choices.Values]
        };

        void Add(string tag, GpuVariant variant, LlamaCppBuildReceipt? receipt, bool verified = false)
        {
            var id = LlamaCppBuildReceipt.Key(tag, variant);
            var os = CurrentOsPlatform();
            var arch = RuntimeInformation.ProcessArchitecture;
            var missing = LlamaCppReleasePins.ResolveForAcquisition(os, arch, variant) is null;
            var download = !verified ? _releaseCatalog.CachedBytes(tag, os, arch, variant) : 0;
            var source = tag == LlamaCppReleasePins.PinnedTag ? "XE" : "GitHub";
            var components = new List<RuntimeComponentVersion>
            {
                new()
                {
                    Name = "llama.cpp",
                    Version = tag
                },
                new()
                {
                    Name = "Backend",
                    Version = variant.ToString()
                }
            };
            if (receipt?.CompanionSha256 is { } sha)
            {
                components.Add(new RuntimeComponentVersion
                {
                    Name = "CUDA SHA-256",
                    Version = sha
                });
            }

            choices.TryAdd(id, new RuntimeVersionChoice
            {
                Id = id,
                Version = $"{tag} ({variant})",
                Source = id == activeId && active?.SourceBuildPath is not null ? "Source" : source,
                Installed = receipt is not null || id == activeId,
                InstallationVerified = verified,
                InstalledBytes = receipt?.Bytes,
                DownloadBytes = download,
                BlockedReason = blocked ?? (missing ? LlamaCppReleasePins.MissingPrebuiltMessage(os, arch, variant) : null),
                Components = components
            });
        }
    }

    public async Task<RuntimeActionResult> SelectAsync(string versionId, long expectedGeneration, bool allowDownload, CancellationToken ct)
    {
        var list = await ListVersionsAsync(ct);
        var choice = list.Choices.FirstOrDefault(row => row.Id == versionId);
        if (expectedGeneration != list.Generation || choice is null)
        {
            return new RuntimeActionResult
            {
                Outcome = RuntimeActionOutcome.Refused,
                Message = RefreshVersions
            };
        }

        if (choice.BlockedReason is { } blocked)
        {
            return new RuntimeActionResult
            {
                Outcome = RuntimeActionOutcome.Busy,
                Message = blocked
            };
        }

        var separator = versionId.LastIndexOf('-');
        var variant = Enum.Parse<GpuVariant>(versionId[(separator + 1)..]);
        var result = await InstallCoreAsync(versionId[..separator], variant, expectedGeneration, allowDownload, ct);
        if (result is not LlamaCppRuntimeMutationResult.Rejected rejection)
        {
            return new RuntimeActionResult
            {
                Outcome = RuntimeActionOutcome.Completed
            };
        }

        return new RuntimeActionResult
        {
            Outcome = rejection.Failure == LlamaCppRuntimeAdministrationFailure.Busy ? RuntimeActionOutcome.Busy : RuntimeActionOutcome.Refused,
            Message = rejection.DisplayMessage
        };
    }
}
