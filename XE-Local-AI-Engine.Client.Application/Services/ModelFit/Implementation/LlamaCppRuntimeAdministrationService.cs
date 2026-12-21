namespace XE_Local_AI_Engine.Client.Services.ModelFit.Implementation;

using System.Runtime.InteropServices;
using XE_Local_AI_Engine.Client.Services.Capacity;
using XE_Local_AI_Engine.Client.Services.Capacity.Implementation;
using XE_Local_AI_Engine.Client.Services.CloudProviders;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Providers.LlamaServer.Options;

internal sealed partial class LlamaCppRuntimeAdministrationService : ILlamaCppRuntimeAdministrationService
{
    private const string SourceBuildInstalledMessage =
        "Remove the installed source-built llama.cpp runtime before installing a prebuilt runtime.";

    private const string KeepModelWarmBlockedMessage =
        "Disable Keep Model Warm before changing the llama.cpp runtime, then eject any running models and retry.";

    private const string OverrideActiveMessage =
        "Runtime updates are disabled while a bring-your-own llama-server override is active; the operator manages the binary.";

    private const string EjectRunningModelsMessage =
        "Stop or eject all running llama.cpp models before updating the runtime.";

    private static readonly TimeSpan MinRefreshInterval = TimeSpan.FromSeconds(60);
    private readonly Lock _taskGate = new();
    private readonly TimeProvider _timeProvider;
    private readonly ILlamaCppBinaryManager _binaryManager;
    private readonly ILlamaCppReleaseCatalog _releaseCatalog;
    private readonly IGpuVariantSelector _variantSelector;
    private readonly IInstalledRuntimeStore _installedRuntimeStore;
    private readonly ILlamaCppSourceBuildActivity _sourceBuildActivity;
    private readonly ILlamaCppUpdateState _updateState;
    private readonly IRuntimeAcquisitionStatusRegistry _acquisitionStatus;
    private readonly INodeRuntimeSettings _nodeRuntimeSettings;
    private readonly ILlamaServerProcessSupervisor _processSupervisor;
    private readonly ILocalChatClientCacheInvalidator _localChatClientCacheInvalidator;
    private readonly LlamaServerRuntimeOverrideOptions _overrideOptions;
    private readonly IHostApplicationLifetime _applicationLifetime;
    private readonly ILogger<LlamaCppRuntimeAdministrationService> _logger;
    private readonly IRuntimeDeviceAudit _deviceAudit;
    private readonly ICudaManagedBuildSignal _activeVariantSignal;
    private Task? _ownedAcquisitionTask;

    public LlamaCppRuntimeAdministrationService(ILlamaCppBinaryManager binaryManager,
        ILlamaCppReleaseCatalog releaseCatalog,
        IGpuVariantSelector variantSelector,
        IInstalledRuntimeStore installedRuntimeStore,
        ILlamaCppSourceBuildActivity sourceBuildActivity,
        ILlamaCppUpdateState updateState,
        IRuntimeAcquisitionStatusRegistry acquisitionStatus,
        INodeRuntimeSettings nodeRuntimeSettings,
        ILlamaServerProcessSupervisor processSupervisor,
        ILocalChatClientCacheInvalidator localChatClientCacheInvalidator,
        LlamaServerRuntimeOverrideOptions overrideOptions,
        IHostApplicationLifetime applicationLifetime,
        ILogger<LlamaCppRuntimeAdministrationService> logger,
        TimeProvider timeProvider,
        IRuntimeDeviceAudit deviceAudit,
        ICudaManagedBuildSignal activeVariantSignal)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(deviceAudit);
        ArgumentNullException.ThrowIfNull(activeVariantSignal);
        _deviceAudit = deviceAudit;
        _activeVariantSignal = activeVariantSignal;
        _binaryManager = binaryManager;
        _releaseCatalog = releaseCatalog;
        _variantSelector = variantSelector;
        _installedRuntimeStore = installedRuntimeStore;
        _sourceBuildActivity = sourceBuildActivity;
        _updateState = updateState;
        _acquisitionStatus = acquisitionStatus;
        _nodeRuntimeSettings = nodeRuntimeSettings;
        _processSupervisor = processSupervisor;
        _localChatClientCacheInvalidator = localChatClientCacheInvalidator;
        _overrideOptions = overrideOptions;
        _applicationLifetime = applicationLifetime;
        _logger = logger;
        _timeProvider = timeProvider;
    }

    public async Task<LlamaCppRuntimeStatus> GetStatusAsync(bool refresh = false, CancellationToken cancellationToken = default)
    {
        var recommendedTag = await _nodeRuntimeSettings.GetRecommendedLlamaCppTagAsync(cancellationToken);
        var installed = await _installedRuntimeStore.ReadAsync(cancellationToken);
        var current = _updateState.Current;
        LlamaCppUpdateSnapshot snapshot;
        if (refresh && IsStale(current.CheckedAtUtc, _timeProvider.GetUtcNow()))
        {
            snapshot = await ComputeFreshSnapshotAsync(recommendedTag, installed?.Tag, cancellationToken);
        }
        else if (!string.Equals(current.InstalledTag, installed?.Tag, StringComparison.Ordinal))
        {
            // The startup check caches its snapshot before first-run provisioning writes installed-runtime.json, so a
            // snapshot computed against another installed tag is wrong at any age. Reconcile locally; then it matches.
            snapshot = StoreReconciledSnapshot(recommendedTag, installed?.Tag, current.IsOffline);
        }
        else
        {
            snapshot = current;
        }

        return new LlamaCppRuntimeStatus
        {
            Installed = installed is null ? null : ToView(installed, IsPinInEffect(installed)),
            RecommendedTag = recommendedTag,
            UpstreamLatestTag = snapshot.UpstreamLatestTag,
            UpdateAvailable = snapshot.UpdateAvailable,
            IsOffline = snapshot.IsOffline,
            RunningProcessCount = _processSupervisor.CountRunningProcesses(),
            CheckedAtUtc = snapshot.CheckedAtUtc,
            OverrideVariant = _overrideOptions.IsActive ? _overrideOptions.Variant : null,
            SelectedVariant = await _variantSelector.SelectVariantAsync(cancellationToken)
        };
    }

    public async Task<string?> UseAutomaticVariantAsync(CancellationToken cancellationToken = default)
    {
        if (_overrideOptions.IsActive)
        {
            return OverrideActiveMessage;
        }

        await _binaryManager.ClearVariantPinAsync(cancellationToken);
        return null;
    }

    public LlamaCppRuntimeAcquisitionStatus GetAcquisitionStatus()
    {
        var current = _acquisitionStatus.Current;
        return new LlamaCppRuntimeAcquisitionStatus
        {
            Sequence = current.Sequence,
            Phase = current.Phase,
            Variant = current.Variant,
            Tag = current.Tag,
            CompletedBytes = current.CompletedBytes,
            TotalBytes = current.TotalBytes,
            StepIndex = current.StepIndex,
            StepCount = current.StepCount,
            SanitizedError = current.SanitizedError
        };
    }

    // Lease-free but gate-SHARED like a spawn: a running llama-server or Keep Model Warm never blocks it, while an
    // install, update, adopt or remove holding the exclusive lease does, so ensure never records over what it installed.
    public async Task<LlamaCppRuntimeMutationResult> EnsureAsync(GpuVariant variant,
        CancellationToken cancellationToken = default)
    {
        var blockedMessage = await FindPrebuiltMutationBlockAsync(variant, cancellationToken);
        if (blockedMessage is not null)
        {
            return new LlamaCppRuntimeMutationResult.Rejected
            {
                Failure = LlamaCppRuntimeAdministrationFailure.Busy,
                DisplayMessage = blockedMessage,
                RunningProcessCount = _processSupervisor.CountRunningProcesses()
            };
        }

        try
        {
            LlamaBinary binary;
            using (await _processSupervisor.EnterRuntimeMutationSharedAsync(cancellationToken))
            {
                binary = await _binaryManager.AcquireBinaryAsync(variant, cancellationToken);
            }

            var recommendedTag = await _nodeRuntimeSettings.GetRecommendedLlamaCppTagAsync(cancellationToken);
            return new LlamaCppRuntimeMutationResult.Succeeded
            {
                Binary = ToView(binary),
                RecommendedTag = recommendedTag
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (LlamaRuntimeException exception)
        {
            _logger.LogWarning(exception, "Ensuring the llama.cpp binary for variant {Variant} failed.", variant);
            return new LlamaCppRuntimeMutationResult.Rejected
            {
                Failure = LlamaCppRuntimeAdministrationFailure.RuntimeFailure,
                DisplayMessage = exception.Message
            };
        }
    }

    public async Task<LlamaCppRuntimeMutationResult> InstallAsync(string tag,
        GpuVariant? variant = null,
        CancellationToken cancellationToken = default) =>
        await InstallCoreAsync(tag, variant, null, allowDownload: true, cancellationToken);

    private async Task<LlamaCppRuntimeMutationResult> InstallCoreAsync(string tag, GpuVariant? variant, long? expectedGeneration, bool allowDownload,
        CancellationToken cancellationToken)
    {
        if (_overrideOptions.IsActive)
        {
            return new LlamaCppRuntimeMutationResult.Rejected
            {
                Failure = LlamaCppRuntimeAdministrationFailure.Busy,
                DisplayMessage = OverrideActiveMessage
            };
        }

        if (!StoredNodeSettingsValidation.IsValidRecommendedLlamaCppTag(tag))
        {
            return new LlamaCppRuntimeMutationResult.Rejected
            {
                Failure = LlamaCppRuntimeAdministrationFailure.InvalidRequest,
                DisplayMessage = "Tag must be a llama.cpp release tag in the form b<number>."
            };
        }

        InstalledRuntimeState? inventory;
        try
        {
            inventory = await _installedRuntimeStore.ReadInventoryAsync(cancellationToken);
        }
        catch (LlamaRuntimeException exception)
        {
            return new LlamaCppRuntimeMutationResult.Rejected
            {
                Failure = LlamaCppRuntimeAdministrationFailure.RuntimeFailure,
                DisplayMessage = exception.Message
            };
        }

        var generation = inventory?.Generation ?? 0;
        if (expectedGeneration is not null && generation != expectedGeneration)
        {
            return new LlamaCppRuntimeMutationResult.Rejected
            {
                Failure = LlamaCppRuntimeAdministrationFailure.Busy,
                DisplayMessage = RefreshVersions
            };
        }

        var canonicalTag = tag.Trim();
        if (await _nodeRuntimeSettings.GetKeepModelWarmEnabledAsync(cancellationToken))
        {
            return new LlamaCppRuntimeMutationResult.Rejected
            {
                Failure = LlamaCppRuntimeAdministrationFailure.Busy,
                DisplayMessage = KeepModelWarmBlockedMessage,
                RunningProcessCount = _processSupervisor.CountRunningProcesses()
            };
        }

        var currentVariant = variant is null || expectedGeneration is not null
            ? await _variantSelector.SelectVariantAsync(cancellationToken)
            : variant.Value;
        var selectedVariant = variant ?? currentVariant;
        var os = CurrentOsPlatform();
        var arch = RuntimeInformation.ProcessArchitecture;

        // An installed source build refuses every prebuilt install, so its 409 must win over the missing-prebuilt answer below.
        if ((await _installedRuntimeStore.ReadAsync(cancellationToken))?.SourceBuildPath is { Length: > 0 })
        {
            return new LlamaCppRuntimeMutationResult.Rejected
            {
                Failure = LlamaCppRuntimeAdministrationFailure.Busy,
                DisplayMessage = SourceBuildInstalledMessage,
                RunningProcessCount = _processSupervisor.CountRunningProcesses()
            };
        }

        // The binary manager refuses this too; answering before the catalog call gives the caller that message, not "no matching asset".
        if (LlamaCppReleasePins.ResolveForAcquisition(os, arch, selectedVariant) is null)
        {
            return new LlamaCppRuntimeMutationResult.Rejected
            {
                Failure = LlamaCppRuntimeAdministrationFailure.RuntimeFailure,
                DisplayMessage = LlamaCppReleasePins.MissingPrebuiltMessage(os, arch, selectedVariant)
            };
        }

        try
        {
            var cached = inventory?.Builds.FirstOrDefault(b => b.Tag == canonicalTag && b.Variant == selectedVariant);
            var asset = cached is null && allowDownload
                ? (await _releaseCatalog.ResolveAssetAsync(canonicalTag, os, arch, selectedVariant, cancellationToken)).Asset
                : null;
            if (asset is null && cached is null)
            {
                return new LlamaCppRuntimeMutationResult.Rejected
                {
                    Failure = LlamaCppRuntimeAdministrationFailure.InvalidRequest,
                    DisplayMessage = allowDownload
                        ? "The llama.cpp runtime catalog is unavailable or has no matching asset for the requested tag."
                        : "Confirm a download to install the selected llama.cpp version."
                };
            }

            var admission = await TryAcquirePrebuiltMutationAsync(ensureVariant: null, cancellationToken);
            await using var lease = admission.Lease;
            if (lease is null || admission.BlockedMessage is not null)
            {
                return new LlamaCppRuntimeMutationResult.Rejected
                {
                    Failure = LlamaCppRuntimeAdministrationFailure.Busy,
                    DisplayMessage = admission.BlockedMessage ?? "The llama.cpp runtime is busy with another build or runtime change.",
                    RunningProcessCount = admission.RunningProcessCount
                };
            }

            if (_overrideOptions.IsActive || await _nodeRuntimeSettings.GetKeepModelWarmEnabledAsync(cancellationToken))
            {
                return new LlamaCppRuntimeMutationResult.Rejected
                {
                    Failure = LlamaCppRuntimeAdministrationFailure.Busy,
                    DisplayMessage = RefreshVersions
                };
            }

            var binary = await _binaryManager.SelectBuildAsync(new LlamaCppBuildRequest
            {
                Tag = canonicalTag,
                Asset = cached?.Asset ?? asset!.Name,
                Sha256 = cached?.Sha256 ?? asset!.Digest,
                DownloadBytes = asset?.Size ?? 0,
                Variant = selectedVariant,
                // A version chosen for the current automatic backend should leave hardware selection automatic.
                PinVariant = expectedGeneration is null ? variant is not null : selectedVariant != currentVariant,
                ExpectedGeneration = generation,
                AllowDownload = allowDownload
            }, lease, cancellationToken);
            _localChatClientCacheInvalidator.ClearClientCache(EngineRuntimeModelProvider.LlamaCppIdPrefix);
            await RefreshSnapshotAsync(canonicalTag, CancellationToken.None);
            var recommendedTag = await _nodeRuntimeSettings.GetRecommendedLlamaCppTagAsync(CancellationToken.None);
            return new LlamaCppRuntimeMutationResult.Succeeded
            {
                Binary = ToView(binary),
                RecommendedTag = recommendedTag
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (LlamaRuntimeException exception)
        {
            _logger.LogWarning(exception, "Installing the llama.cpp runtime for tag {Tag} failed.", canonicalTag);
            return new LlamaCppRuntimeMutationResult.Rejected
            {
                Failure = LlamaCppRuntimeAdministrationFailure.RuntimeFailure,
                DisplayMessage = exception.Message
            };
        }
    }

    public async Task<LlamaCppRuntimeAcquisitionStartResult> StartAcquisitionAsync(GpuVariant? variant = null,
        CancellationToken cancellationToken = default)
    {
        var selectedVariant = variant ?? await _variantSelector.SelectVariantAsync(cancellationToken);
        var admission = await TryAcquirePrebuiltMutationAsync(ensureVariant: null, cancellationToken);
        if (admission.Lease is null || admission.BlockedMessage is not null)
        {
            if (admission.Lease is not null)
            {
                await admission.Lease.DisposeAsync();
            }

            return new LlamaCppRuntimeAcquisitionStartResult
            {
                Accepted = false,
                Variant = ToWireString(selectedVariant),
                Failure = LlamaCppRuntimeAdministrationFailure.Busy,
                DisplayMessage = admission.BlockedMessage ?? "The llama.cpp runtime is busy with another build or runtime change.",
                RunningProcessCount = admission.RunningProcessCount
            };
        }

        Task ownedTask;
        lock (_taskGate)
        {
            ownedTask = RunOwnedAcquisitionAsync(selectedVariant, pinVariant: variant is not null, admission.Lease, _applicationLifetime.ApplicationStopping);
            _ownedAcquisitionTask = ownedTask;
        }

        _ = ObserveOwnedAcquisitionAsync(ownedTask, selectedVariant);
        return new LlamaCppRuntimeAcquisitionStartResult
        {
            Accepted = true,
            Variant = ToWireString(selectedVariant),
            Failure = LlamaCppRuntimeAdministrationFailure.None,
            DisplayMessage = null
        };
    }

    private async Task<PrebuiltMutationAdmission> TryAcquirePrebuiltMutationAsync(GpuVariant? ensureVariant,
        CancellationToken cancellationToken)
    {
        if (await _nodeRuntimeSettings.GetKeepModelWarmEnabledAsync(cancellationToken))
        {
            return new PrebuiltMutationAdmission
            {
                Lease = null,
                RunningProcessCount = _processSupervisor.CountRunningProcesses(),
                BlockedMessage = KeepModelWarmBlockedMessage
            };
        }

        var lease = await _processSupervisor.AcquireRuntimeMutationLeaseOrNullAsync(cancellationToken);
        if (lease is null)
        {
            // The gate refuses the lease while any llama-server runs, so name that blocker instead of a generic busy text.
            var running = _processSupervisor.CountRunningProcesses();
            return new PrebuiltMutationAdmission
            {
                Lease = null,
                RunningProcessCount = running,
                BlockedMessage = running > 0
                    ? EjectRunningModelsMessage
                    : "The llama.cpp runtime is busy with another build or runtime change. Try again after it completes."
            };
        }

        var transferred = false;
        try
        {
            if (await FindPrebuiltMutationBlockAsync(ensureVariant, cancellationToken) is { } blockedMessage)
            {
                return new PrebuiltMutationAdmission
                {
                    Lease = null,
                    RunningProcessCount = _processSupervisor.CountRunningProcesses(),
                    BlockedMessage = blockedMessage
                };
            }

            var runningProcessCount = _processSupervisor.CountRunningProcesses();
            if (runningProcessCount > 0)
            {
                return new PrebuiltMutationAdmission
                {
                    Lease = null,
                    RunningProcessCount = runningProcessCount,
                    BlockedMessage = EjectRunningModelsMessage
                };
            }

            transferred = true;
            return new PrebuiltMutationAdmission
            {
                Lease = lease,
                RunningProcessCount = runningProcessCount,
                BlockedMessage = null
            };
        }
        finally
        {
            if (!transferred)
            {
                await lease.DisposeAsync();
            }
        }
    }

    // An ensureVariant equal to the installed source build's variant passes the source-build block: EnsureBinaryAsync
    // serves that build.
    private async Task<string?> FindPrebuiltMutationBlockAsync(GpuVariant? ensureVariant, CancellationToken cancellationToken)
    {
        var installed = await _installedRuntimeStore.ReadAsync(cancellationToken);
        if (installed?.SourceBuildPath is { Length: > 0 } && installed.Variant != ensureVariant)
        {
            return SourceBuildInstalledMessage;
        }

        return _sourceBuildActivity.ActiveBuildId is not null
            ? "Wait for the active llama.cpp source build to finish or cancel it before installing a prebuilt runtime."
            : null;
    }

    // A start that let the selector choose does not pin the variant.
    private async Task RunOwnedAcquisitionAsync(GpuVariant variant,
        bool pinVariant,
        ILlamaServerRuntimeMutationLease lease,
        CancellationToken applicationStopping)
    {
        await using (lease)
        {
            await _binaryManager.AcquireBinaryAsync(variant, pinVariant, applicationStopping);
        }

        await RuntimeDeviceAuditWarmup.WarmAsync(_deviceAudit, variant, _logger, applicationStopping);
    }

    private async Task ObserveOwnedAcquisitionAsync(Task task, GpuVariant variant)
    {
        try
        {
            await task;
        }
        catch (OperationCanceledException) when (_applicationLifetime.ApplicationStopping.IsCancellationRequested)
        {
            _logger.LogInformation("llama.cpp runtime acquisition for {Variant} stopped with the host.", variant);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Detached llama.cpp runtime acquisition for {Variant} failed.", variant);
        }
        finally
        {
            lock (_taskGate)
            {
                if (ReferenceEquals(_ownedAcquisitionTask, task))
                {
                    _ownedAcquisitionTask = null;
                }
            }
        }
    }

    private async Task<LlamaCppUpdateSnapshot> ComputeFreshSnapshotAsync(string recommendedTag,
        string? installedTag,
        CancellationToken cancellationToken)
    {
        var recommendedResult = await _releaseCatalog.ResolveRecommendedAsync(recommendedTag, cancellationToken);
        var upstreamResult = await _releaseCatalog.ResolveUpstreamLatestAsync(cancellationToken);
        var snapshot = _updateState.Current.Refresh(installedTag, recommendedTag, recommendedResult, upstreamResult, _timeProvider.GetUtcNow());
        _updateState.Store(snapshot);
        return snapshot;
    }

    private async Task RefreshSnapshotAsync(string installedTag, CancellationToken cancellationToken)
    {
        var recommendedTag = await _nodeRuntimeSettings.GetRecommendedLlamaCppTagAsync(cancellationToken);
        var installed = await _installedRuntimeStore.ReadAsync(cancellationToken);
        StoreReconciledSnapshot(recommendedTag, installed?.Tag ?? installedTag, isOffline: false);
    }

    // Recomputes "is an update available?" from the tags already in hand; never touches the release catalog.
    private LlamaCppUpdateSnapshot StoreReconciledSnapshot(string recommendedTag, string? installedTag, bool isOffline)
    {
        var previous = _updateState.Current;
        var snapshot = new LlamaCppUpdateSnapshot
        {
            InstalledTag = installedTag,
            RecommendedTag = recommendedTag,
            UpstreamLatestTag = previous.UpstreamLatestTag,
            UpstreamObservedAtUtc = previous.UpstreamObservedAtUtc,
            UpstreamWarning = previous.UpstreamWarning,
            UpdateAvailable = LlamaCppRuntimeTag.IsUpdateAvailable(installedTag, recommendedTag),
            IsOffline = isOffline,
            // Reconciliation does not contact GitHub or consume a manual refresh.
            CheckedAtUtc = previous.CheckedAtUtc
        };
        _updateState.Store(snapshot);
        return snapshot;
    }

    private static bool IsStale(DateTimeOffset? checkedAtUtc, DateTimeOffset now) =>
        checkedAtUtc is not { } checkedAt || now - checkedAt >= MinRefreshInterval;

    private static OSPlatform CurrentOsPlatform()
    {
        if (OperatingSystem.IsWindows())
        {
            return OSPlatform.Windows;
        }

        return OperatingSystem.IsMacOS() ? OSPlatform.OSX : OSPlatform.Linux;
    }

    private static LlamaCppRuntimeBinaryView ToView(LlamaBinary binary) =>
        new()
        {
            Version = binary.Version,
            Variant = ToWireString(binary.Variant),
            IsPinnedFallback = binary.IsPinnedFallback
        };

    // A pin this process could not persist lives only in the signal; an active signal on a source-build record is that build, not a pin.
    private bool IsPinInEffect(InstalledRuntimeState installed) =>
        installed.OperatorSelected || (_activeVariantSignal.ActiveVariant is not null && installed.SourceBuildPath is not { Length: > 0 });

    private static LlamaCppInstalledRuntimeView ToView(InstalledRuntimeState installed, bool operatorSelected) =>
        new()
        {
            Tag = installed.Tag,
            Asset = installed.Asset,
            Variant = ToWireString(installed.Variant),
            InstalledAtUnixTimeMilliseconds = installed.InstalledAtUtc.ToUnixTimeMilliseconds(),
            IsSourceBuild = installed.SourceBuildPath is { Length: > 0 },
            SourceRepository = installed.SourceRepository,
            SourceCommit = installed.SourceCommit,
            SourceRevisionMode = installed.SourceRevisionMode is null ? null : (int)installed.SourceRevisionMode.Value,
            SourceRequestedCommit = installed.SourceRequestedCommit,
            SourceSelection = installed.SourceSelection is null ? null : (int)installed.SourceSelection.Value,
            OperatorSelected = operatorSelected
        };

    private static string ToWireString(GpuVariant variant) =>
        variant switch
        {
            GpuVariant.Cpu => "cpu",
            GpuVariant.Cuda => "cuda",
            GpuVariant.Vulkan => "vulkan",
            _ => throw new ArgumentOutOfRangeException(nameof(variant), variant, "Unknown runtime variant.")
        };

    private sealed record PrebuiltMutationAdmission
    {
        public required ILlamaServerRuntimeMutationLease? Lease { get; init; }

        public required int RunningProcessCount { get; init; }

        public required string? BlockedMessage { get; init; }
    }
}
