namespace XE_Local_AI_Engine.Client.Services.Inference.Implementation;

using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Providers.Abstractions.Capabilities;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;

/// <summary>
///     Default <see cref="IInferenceInvalidationEvaluator" />: checks build tag, launch policy and GPU vendor/VRAM (Stale),
///     then live global-free VRAM (UnderPressure), and only without pressure today's expert-offload placement (Stale).
/// </summary>
/// <remarks>
///     NVIDIA's refreshed global figure is preferred because llama.cpp's process budget can ignore external WDDM
///     pressure. Cold validation deliberately does not launch a process-budget probe; global-free VRAM is the only
///     live pressure baseline, and pressure never demotes a profile. A timed-out GPU probe counts as pressure for a
///     GPU row, before the hardware axis, so it never demotes one either.
/// </remarks>
public sealed class InferenceInvalidationEvaluator : IInferenceInvalidationEvaluator
{
    private const long MaterialFreeVramRegressionBytes = 512L * 1024 * 1024;
    private const double MaterialFreeVramRegressionRatio = 0.05d;

    private readonly IHardwareProfiler _hardwareProfiler;
    private readonly IGgufModelStore _ggufModelStore;
    private readonly IInstalledRuntimeStore _installedRuntimeStore;
    private readonly ILaunchPolicyFingerprintProvider _launchPolicyFingerprintProvider;
    private readonly IProcessContextAllocationResolver _allocationResolver;
    private readonly ILogger<InferenceInvalidationEvaluator> _logger;

    public InferenceInvalidationEvaluator(IInstalledRuntimeStore installedRuntimeStore,
        IGgufModelStore ggufModelStore,
        ILaunchPolicyFingerprintProvider launchPolicyFingerprintProvider,
        IHardwareProfiler hardwareProfiler,
        IProcessContextAllocationResolver allocationResolver,
        ILogger<InferenceInvalidationEvaluator> logger)
    {
        ArgumentNullException.ThrowIfNull(installedRuntimeStore);
        _installedRuntimeStore = installedRuntimeStore;
        ArgumentNullException.ThrowIfNull(ggufModelStore);
        _ggufModelStore = ggufModelStore;
        ArgumentNullException.ThrowIfNull(launchPolicyFingerprintProvider);
        _launchPolicyFingerprintProvider = launchPolicyFingerprintProvider;
        ArgumentNullException.ThrowIfNull(hardwareProfiler);
        _hardwareProfiler = hardwareProfiler;
        ArgumentNullException.ThrowIfNull(allocationResolver);
        _allocationResolver = allocationResolver;
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
    }

    /// <inheritdoc />
    public Task<InferenceProfileValidity> EvaluateAsync(InferenceProfileRecord profile, ModelThreadValues modelThreads, CancellationToken ct)
    {
        return EvaluateCoreAsync(profile, modelThreads, ignorePressure: false, ct);
    }

    /// <inheritdoc />
    public Task<InferenceProfileValidity> EvaluateIgnoringPressureAsync(InferenceProfileRecord profile, ModelThreadValues modelThreads, CancellationToken ct)
    {
        return EvaluateCoreAsync(profile, modelThreads, ignorePressure: true, ct);
    }

    private async Task<InferenceProfileValidity> EvaluateCoreAsync(InferenceProfileRecord profile,
        ModelThreadValues modelThreads,
        bool ignorePressure,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);

        // (a) Build drift is the cheapest and most decisive axis — check it first and short-circuit.
        if (await HasBuildDriftedAsync(profile, ct))
        {
            return InferenceProfileValidity.Stale;
        }

        // (b) The versioned launch-policy identity is authoritative. Legacy/missing fingerprints are stale rather than
        // being interpreted as equivalent to today's defaults.
        if (await HasLaunchPolicyDriftedAsync(profile, modelThreads, installedBinaryOnly: ignorePressure, ct))
        {
            return InferenceProfileValidity.Stale;
        }

        // (c) Re-probe under HardwareProfiler's bounded timeout so the global-free verdict cannot reuse an earlier
        // cached idle snapshot. The same refreshed profile supplies both hardware drift and live global-free VRAM.
        var hardware = await _hardwareProfiler.GetProfileAsync(forceRefresh: true, ct);

        // A timed-out probe is no reading: a GPU row auto-fits this launch and is neither demoted nor priced on it.
        if (hardware.GpuProbeIndeterminate && InferenceBackends.TryGetGpuVariant(profile.Backend, out _))
        {
            if (ignorePressure)
            {
                // No reading leaves the hardware and placement axes unjudged.
                return InferenceProfileValidity.Valid;
            }

            _logger.LogInformation("GPU probe timed out; profile {ProfileId} auto-fits this launch and stays Frozen", profile.Id);
            return InferenceProfileValidity.UnderPressure;
        }

        if (HasHardwareDrifted(profile, hardware))
        {
            return InferenceProfileValidity.Stale;
        }

        // (d) Live global-free VRAM below the frozen global-free baseline. Process budget is never launched or substituted.
        // It short-circuits (e): the resolver caches a placement verdict for the host's lifetime, so pricing it now would pin one.
        if (IsUnderFreeVramPressure(profile, hardware, log: !ignorePressure))
        {
            // Ignoring pressure still leaves placement unjudged: pricing it now would pin a pressured verdict.
            return ignorePressure ? InferenceProfileValidity.Valid : InferenceProfileValidity.UnderPressure;
        }

        // (e) The frozen placement contradicts today's expert-offload verdict, judged only against unpressured free VRAM.
        return await ContradictsCurrentPlacementAsync(profile, ct) ? InferenceProfileValidity.Stale : InferenceProfileValidity.Valid;
    }

    /// <inheritdoc />
    public async Task<bool> ContradictsCurrentPlacementAsync(InferenceProfileRecord profile, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);

        // Only a row with NO tensor override can be hiding an expert-offload decision, and only a GPU backend can have
        // made one. Both exits are the dense/resident byte-identical path: nothing is priced, nothing is probed.
        if (!string.IsNullOrWhiteSpace(profile.OverrideTensor)
            || !InferenceBackends.TryGetGpuVariant(profile.Backend, out var variant))
        {
            return false;
        }

        try
        {
            // The SAME allocation the serving spawn resolves for these very replay arguments (the resolver caches by
            // content/role/variant/args), so the verdict this reads is the verdict that spawn would launch under.
            var replay = ResolvedLaunchArguments.Replay(profile.CtxSize,
                profile.NGpuLayers,
                profile.TensorSplit,
                profile.OverrideTensor,
                profile.KvTypeK,
                profile.KvTypeV,
                profile.FlashAttn);
            var allocation = await _allocationResolver
                .ResolveAsync(profile.ModelName, (ModelRole)profile.Role, variant, replay, ct);
            if (allocation?.Placement != ProcessPlacementMode.ExpertOffload)
            {
                return false;
            }

            _logger.LogWarning(
                "Inference profile {ProfileId} carries no tensor override while the current memory-fit verdict places its experts in system RAM; flagging for re-explore rather than replaying it as fully resident.",
                profile.Id);
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // This runs on the cold spawn path, which must never throw. An unavailable verdict degrades to "no
            // contradiction" — the same axis-skips-on-unknown-input rule the build and hardware axes already follow.
            _logger.LogWarning(exception, "Could not re-derive the current placement verdict for inference profile {ProfileId}; leaving its placement axis unjudged.", profile.Id);
            return false;
        }
    }

    // The pressure-free judgement is a read (the badge, a footprint read): it compares against the installed runtime and never acquires one.
    private async Task<bool> HasLaunchPolicyDriftedAsync(InferenceProfileRecord profile, ModelThreadValues modelThreads, bool installedBinaryOnly, CancellationToken ct)
    {
        if (profile.LaunchPolicyFingerprintVersion is null || string.IsNullOrWhiteSpace(profile.LaunchPolicyFingerprint))
        {
            return true;
        }

        var path = await _ggufModelStore.ResolveModelFilePathAsync(profile.ModelName, ct);
        if (string.IsNullOrWhiteSpace(path))
        {
            return true;
        }

        try
        {
            return !await _launchPolicyFingerprintProvider.MatchesAsync(profile, path, modelThreads, installedBinaryOnly, ct);
        }
        catch (Exception exception) when (exception is FileNotFoundException or LlamaRuntimeNotInstalledException)
        {
            // No model file or no installed runtime: nothing proves the frozen launch still applies.
            return true;
        }
    }

    // The active installed runtime is the on-disk, smoke-tested tag (IInstalledRuntimeStore). When it is unknown (fresh
    // node, nothing installed yet) the build axis degrades to "no drift" rather than forcing a re-explore on missing data.
    private async Task<bool> HasBuildDriftedAsync(InferenceProfileRecord profile, CancellationToken ct)
    {
        var installed = await _installedRuntimeStore.ReadAsync(ct);
        var activeTag = installed?.Tag;
        return !string.IsNullOrWhiteSpace(activeTag)
               && !string.Equals(activeTag, profile.LlamacppBuild, StringComparison.OrdinalIgnoreCase);
    }

    // Hardware delta: the record carries only a backend token, so the expected vendor is derived from it. cuda REQUIRES NVIDIA
    // while vulkan needs SOME usable GPU, drifting only at no/unknown GPU. Its one VRAM baseline is free-at-freeze, so a lower current TOTAL is a card swap.
    private static bool HasHardwareDrifted(InferenceProfileRecord profile, HardwareProfile hardware)
    {
        if (string.Equals(profile.Backend, InferenceBackends.Cuda, StringComparison.OrdinalIgnoreCase))
        {
            if (hardware.GpuVendor != GpuVendor.Nvidia)
            {
                return true;
            }
        }
        else if (string.Equals(profile.Backend, InferenceBackends.Vulkan, StringComparison.OrdinalIgnoreCase)
                 && hardware.GpuVendor is GpuVendor.None or GpuVendor.Unknown)
        {
            return true;
        }

        return hardware.VramKnown
               && profile.GlobalFreeVramAtFreezeBytes is { } freezeBaseline
               && hardware.VramBytes is { } totalVram
               && totalVram < freezeBaseline;
    }

    private bool IsUnderFreeVramPressure(InferenceProfileRecord profile, HardwareProfile hardware, bool log)
    {
        if (string.Equals(profile.Backend, InferenceBackends.Cpu, StringComparison.OrdinalIgnoreCase)
            || profile.GlobalFreeVramAtFreezeBytes is not { } freezeBaseline)
        {
            return false;
        }

        var freeNow = hardware.AvailableVramBytes;
        if (freeNow is not { } currentFree)
        {
            return false;
        }

        var regression = freezeBaseline - currentFree;
        var materialThreshold = Math.Max(MaterialFreeVramRegressionBytes,
            (long)Math.Ceiling(freezeBaseline * MaterialFreeVramRegressionRatio));
        if (regression < materialThreshold)
        {
            return false;
        }

        if (!log)
        {
            return true;
        }

        _logger.LogInformation(
            "Inference profile {ProfileId} is bypassed for this launch: global free VRAM is {CurrentFreeMib} MiB against a frozen baseline of {BaselineFreeMib} MiB, so it auto-fits and stays frozen.",
            profile.Id,
            currentFree / (1024 * 1024),
            freezeBaseline / (1024 * 1024));
        return true;
    }
}
