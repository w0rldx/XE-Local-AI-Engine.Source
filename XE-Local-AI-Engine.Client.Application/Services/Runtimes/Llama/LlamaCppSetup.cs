namespace XE_Local_AI_Engine.Client.Services.Runtimes.Llama;

using XE_Local_AI_Engine.Client.Services.ModelFit;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;

/// <summary>The llama.cpp setup facet: the installed runtime, its update state and the latest runtime acquisition, read from the runtime administration service.</summary>
/// <remarks>
///     Read-only: it never refreshes the update check and never starts an acquisition. llama.cpp has no install action here (its
///     updater and source-build panels stay), so <see cref="RuntimeSetupStatus.CanInstall" /> is false; a missing runtime is
///     downloaded on first use.
/// </remarks>
public sealed class LlamaCppSetup : IRuntimeSetup, IRuntimeVersions
{
    internal const string NotInstalledReason = "The llama.cpp runtime is downloaded the first time a model starts.";

    private readonly Func<ILlamaCppRuntimeAdministrationService> _administration;

    /// <param name="administration">Resolved per read: the service reaches the runtime registry through the local chat client, so a constructor dependency is a cycle.</param>
    public LlamaCppSetup(Func<ILlamaCppRuntimeAdministrationService> administration)
    {
        ArgumentNullException.ThrowIfNull(administration);
        _administration = administration;
    }

    /// <inheritdoc />
    public string RuntimeId => RuntimeIds.LlamaCpp;

    /// <inheritdoc />
    public Task<RuntimeVersionList> ListVersionsAsync(CancellationToken ct) =>
        _administration().ListVersionsAsync(ct);

    public Task<RuntimeActionResult> ImportAsync(string document, CancellationToken ct) =>
        Task.FromResult(new RuntimeActionResult
        {
            Outcome = RuntimeActionOutcome.Unsupported,
            Message = "Use the llama.cpp release catalog to select an exact build."
        });

    public Task<RuntimeActionResult> SelectAsync(string versionId, long expectedGeneration, bool allowDownload, CancellationToken ct) =>
        _administration().SelectAsync(versionId, expectedGeneration, allowDownload, ct);

    public async Task<RuntimeSetupStatus> GetStatusAsync(CancellationToken ct)
    {
        var administration = _administration();
        var status = await administration.GetStatusAsync(refresh: false, ct);
        var acquisition = administration.GetAcquisitionStatus();
        var acquiring = acquisition.Phase is nameof(RuntimeAcquisitionPhase.DetectingGpu) or nameof(RuntimeAcquisitionPhase.Downloading)
            or nameof(RuntimeAcquisitionPhase.Verifying) or nameof(RuntimeAcquisitionPhase.Extracting);
        var state = ResolveState(status, acquiring, acquisition.Phase);

        return new RuntimeSetupStatus
        {
            State = state,
            Reason = state switch
            {
                RuntimeSetupState.Failed => acquisition.SanitizedError,
                RuntimeSetupState.NotInstalled => NotInstalledReason,
                _ => null
            },
            DiskFootprint = "Depends on the build variant (CPU, Vulkan or CUDA).",
            Supported = true,
            CanInstall = false,
            Prerequisites = [],
            Install = new RuntimeInstallProgress
            {
                Phase = acquisition.Phase,
                IsRunning = acquiring,
                LogLines = [],
                SanitizedError = acquisition.SanitizedError
            },
            InstalledVersion = status.Installed?.Tag,
            InstalledComponents = [],
            Variant = status.SelectedVariant.ToString(),
            Mismatches = [],
            ProbeIndeterminate = false
        };
    }

    private static RuntimeSetupState ResolveState(LlamaCppRuntimeStatus status, bool acquiring, string acquisitionPhase)
    {
        if (acquiring)
        {
            return RuntimeSetupState.Installing;
        }

        // A bring-your-own llama-server serves without an installed runtime record.
        if (status.Installed is not null || status.OverrideVariant is not null)
        {
            return status.UpdateAvailable ? RuntimeSetupState.UpdateAvailable : RuntimeSetupState.Ready;
        }

        return acquisitionPhase is nameof(RuntimeAcquisitionPhase.Failed) ? RuntimeSetupState.Failed : RuntimeSetupState.NotInstalled;
    }
}
