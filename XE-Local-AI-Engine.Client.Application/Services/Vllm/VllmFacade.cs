namespace XE_Local_AI_Engine.Client.Services.Vllm;

using XE_Local_AI_Engine.Client.Services.ExternalProviders;
using XE_Local_AI_Engine.Client.Services.ExternalProviders.Implementation;
using XE_Local_AI_Engine.Providers.Python;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;
using static VllmActionRefusal;

/// <summary>
///     The vLLM endpoints' one door onto the provider: composes the runtime status with the prerequisite probe into a
///     <see cref="VllmRuntimeState" />, and admits runtime mutations only on a supported node.
/// </summary>
/// <remarks>
///     An endpoint may not take a provider contract itself (the endpoint-dependency rule). Every refusal comes back as a
///     <see cref="VllmActionResult" /> the route turns into a typed 409, never as an exception.
/// </remarks>
public sealed class VllmFacade
{
    /// <summary>Measured with vLLM 0.34.0; the uv cache sits on the same volume by default and is hardlinked into the venv.</summary>
    public const string DiskFootprint = "About 19 GB; up to about 29 GB if the uv cache is on another filesystem.";

    private readonly IManagedExternalRegistrations _managed;
    private readonly IVllmRuntimePrerequisiteProbe _probe;
    private readonly IVllmRuntimeService _runtime;
    private readonly IExternalProviderStore _store;

    public VllmFacade(IVllmRuntimeService runtime, IVllmRuntimePrerequisiteProbe probe, IExternalProviderStore store, IManagedExternalRegistrations managed)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(probe);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(managed);
        _runtime = runtime;
        _probe = probe;
        _store = store;
        _managed = managed;
    }

    public async Task<VllmStatus> GetStatusAsync(CancellationToken ct)
    {
        var report = await _probe.ProbeAsync(ct);
        var runtime = _runtime.GetStatus();
        var state = Classify(report, runtime);
        return new VllmStatus
        {
            State = state,
            Reason = ReasonFor(state, report, runtime),
            DiskFootprint = DiskFootprint,
            Runtime = runtime,
            Prerequisites = report,
            // The reconciler's own predicate; no store read while nothing is verified. An unreadable store claims no collision it cannot see.
            ManagedConnectionSuppressed = _managed.Current.Count > 0
                                          && (await _store.ReadForWriteAsync(ct)).AuthoritativeConfigOrNull() is { } config
                                          && ExternalProviderConfigProjection.HoldsReservedId(config)
        };
    }

    /// <summary>Starts an install, or an update over the adopted runtime.</summary>
    public async Task<VllmActionResult> InstallAsync(CancellationToken ct)
    {
        var result = await _runtime.InstallAsync(ct);
        return result.Outcome switch
        {
            VllmRuntimeInstallOutcome.Started => new VllmActionResult
            {
                Outcome = VllmActionOutcome.Started
            },
            VllmRuntimeInstallOutcome.Repaired => new VllmActionResult
            {
                Outcome = VllmActionOutcome.Completed
            },
            VllmRuntimeInstallOutcome.Unsupported => Refused(VllmActionOutcome.Unsupported, UnsupportedReason(result.Prerequisites)),
            VllmRuntimeInstallOutcome.InsufficientDisk => Refused(VllmActionOutcome.InsufficientDisk, FirstUnsatisfied(result.Prerequisites)),
            VllmRuntimeInstallOutcome.MissingPrerequisites => Refused(VllmActionOutcome.MissingPrerequisites, FirstUnsatisfied(result.Prerequisites)),
            VllmRuntimeInstallOutcome.AlreadyRunning => Refused(VllmActionOutcome.Busy, "A vLLM runtime install is already running."),
            _ => Refused(VllmActionOutcome.Busy, "A vLLM server or another install on this machine is using the runtime.")
        };
    }

    /// <summary>Deletes the runtime directory; the models and the lock file stay.</summary>
    public async Task<VllmActionResult> RemoveAsync(CancellationToken ct)
    {
        if (await RefuseUnsupportedAsync(ct) is { } refused)
        {
            return refused;
        }

        try
        {
            return await _runtime.RemoveAsync(ct) switch
            {
                VllmRuntimeRemoveOutcome.Removed => new VllmActionResult
                {
                    Outcome = VllmActionOutcome.Completed
                },
                VllmRuntimeRemoveOutcome.AlreadyRunning => Refused(VllmActionOutcome.Busy, "A vLLM runtime install is running; cancel it first."),
                _ => Refused(VllmActionOutcome.Busy, "A vLLM server or another install on this machine is using the runtime.")
            };
        }
        catch (ManagedPythonException exception)
        {
            return Refused(VllmActionOutcome.Failed, exception.Message);
        }
    }

    /// <summary>Requests cancellation of an in-flight install; completes whether or not one was running.</summary>
    public async Task<VllmActionResult> CancelAsync(CancellationToken ct)
    {
        if (await RefuseUnsupportedAsync(ct) is { } refused)
        {
            return refused;
        }

        _ = _runtime.Cancel();
        return new VllmActionResult
        {
            Outcome = VllmActionOutcome.Completed
        };
    }

    internal static VllmRuntimeState Classify(VllmRuntimePrerequisiteReport report, VllmRuntimeStatus runtime)
    {
        if (!report.Supported)
        {
            return VllmRuntimeState.Unsupported;
        }

        if (runtime.Phase == VllmRuntimePhase.Removing)
        {
            return VllmRuntimeState.Removing;
        }

        if (runtime.IsRunning)
        {
            return VllmRuntimeState.Installing;
        }

        if (runtime.Installed is null)
        {
            return runtime.Phase == VllmRuntimePhase.Failed ? VllmRuntimeState.Failed : VllmRuntimeState.NotInstalled;
        }

        if (!runtime.InterpreterPresent)
        {
            return VllmRuntimeState.RepairRequired;
        }

        return runtime.Mismatches.Count > 0 ? VllmRuntimeState.UpdateRequired : VllmRuntimeState.Ready;
    }

    private static string? ReasonFor(VllmRuntimeState state, VllmRuntimePrerequisiteReport report, VllmRuntimeStatus runtime)
    {
        return state switch
        {
            VllmRuntimeState.Unsupported => UnsupportedReason(report),
            VllmRuntimeState.Installing => "The vLLM runtime is being installed.",
            VllmRuntimeState.Removing => "The vLLM runtime is being removed.",
            VllmRuntimeState.UpdateRequired => "This build ships a different vLLM runtime. Install the update.",
            VllmRuntimeState.RepairRequired => "The vLLM runtime is incomplete. Install it again.",
            _ => runtime.SanitizedError
        };
    }

    private async Task<VllmActionResult?> RefuseUnsupportedAsync(CancellationToken ct)
    {
        var report = await _probe.ProbeAsync(ct);
        return report.Supported ? null : Refused(VllmActionOutcome.Unsupported, UnsupportedReason(report));
    }

    private static string UnsupportedReason(VllmRuntimePrerequisiteReport? report)
    {
        return FirstUnsatisfied(report, VllmRuntimePrerequisiteKeys.Platform, VllmRuntimePrerequisiteKeys.NvidiaGpu, VllmRuntimePrerequisiteKeys.NvidiaDriver)
               ?? VllmLaunchIdentity.NodeUnsupported;
    }

    private static string FirstUnsatisfied(VllmRuntimePrerequisiteReport? report)
    {
        return report?.Items.FirstOrDefault(static item => !item.Satisfied)?.Detail ?? "A prerequisite of the vLLM runtime is not met.";
    }

    private static string? FirstUnsatisfied(VllmRuntimePrerequisiteReport? report, params string[] keys)
    {
        return report?.Items.FirstOrDefault(item => !item.Satisfied && keys.Contains(item.Key, StringComparer.Ordinal))?.Detail;
    }
}
