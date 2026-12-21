namespace XE_Local_AI_Engine.Client.Services.Capacity.Implementation;

using System.Globalization;
using XE_Local_AI_Engine.Client.Services.CloudProviders;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions.Capabilities;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Providers.LlamaServer.Options;

/// <summary>
///     Default <see cref="ICapacityService" />: cloud bypass, local-same-as-running queue, and the byte-budget plus
///     process-count decision, committed TOCTOU-safe under the pending-footprint ledger's decision gate.
/// </summary>
/// <remarks>See <c>docs/wiki/04-agent-mode.md</c> ("Capacity gate &amp; sub-agent spawn") for the four admission passes.</remarks>
public sealed class CapacityService : ICapacityService
{
    // Caller-facing reasons. A rejection names the requested and the loaded models (model names
    // are safe to show and are what makes "pick a loaded model" actionable), never a path or a budget figure.
    private const long Mib = 1024 * 1024;
    private const string ReasonAllow = "Capacity available.";
    private const string ReasonAllowCloud = "Cloud provider selected; no local capacity required.";
    private const string ReasonAllowExternal = "External endpoint configured; no local capacity required.";
    private const string ReasonAllowFixedFootprint = "The runtime reserves its own footprint; no per-model capacity required.";
    private const string ReasonQueueSameModel = "Model already running; the spawn will share that process.";
    private const string ReasonQueueSameModelLoading = "Model is loading; the request will share that load.";
    private const string ReasonRejectFootprintUnknown = "the model's memory footprint could not be determined.";
    private const string ReasonRejectContextTooLarge = "the requested context is larger than the model's process can allocate.";
    private const string ReasonRejectByteBudget = "not enough free memory for another model.";
    private const string ByteBudgetStem = "not enough free memory for another model";
    private const string VllmHoldsGpuSentence = "The managed vLLM server holds GPU memory; stop it in Node Settings to free it.";
    private const string ReasonRejectProcessCap = "the maximum number of concurrent models is already loaded.";
    private const string ReasonRejectLaunchBlocker = "another model is still loading; try again when it finishes.";

    private readonly IActiveCloudChatClientFactory _cloudFactory;
    private readonly IModelFootprintProvider _footprintProvider;
    private readonly IRuntimeDeviceAudit _runtimeAudit;
    private readonly IPendingFootprintLedger _ledger;
    private readonly IProcessLaunchAdmissionRegistry _launchAdmissions;
    private readonly LlamaServerExternalEndpointOptions _externalEndpoints;
    private readonly LlamaServerSupervisorOptions _supervisorOptions;
    private readonly InferenceRuntimeRegistry _runtimes;
    private readonly ILlamaServerProcessSupervisor _supervisor;
    private readonly ILogger<CapacityService> _logger;
    private readonly IHardwareProfiler? _hardwareProfiler;
    private readonly IGpuWorkGate? _gpuWorkGate;
    private readonly LlamaServerLaunchPolicyOptions _launchOptions;

    /// <param name="hardwareProfiler">The raw profile <see cref="TryReserveFixedFootprintAsync" /> measures; null refuses every fixed footprint.</param>
    /// <param name="gpuWorkGate">Read only to name the vLLM server in a memory refusal; null names nothing.</param>
    /// <param name="launchOptions">The reserves used by process allocation.</param>
    public CapacityService(IActiveCloudChatClientFactory cloudFactory,
        InferenceRuntimeRegistry runtimes,
        IRuntimeDeviceAudit runtimeAudit,
        ILlamaServerProcessSupervisor supervisor,
        IModelFootprintProvider footprintProvider,
        IPendingFootprintLedger ledger,
        IProcessLaunchAdmissionRegistry launchAdmissions,
        LlamaServerExternalEndpointOptions externalEndpoints,
        LlamaServerSupervisorOptions supervisorOptions,
        ILogger<CapacityService> logger,
        IHardwareProfiler? hardwareProfiler = null,
        IGpuWorkGate? gpuWorkGate = null,
        LlamaServerLaunchPolicyOptions? launchOptions = null)
    {
        ArgumentNullException.ThrowIfNull(cloudFactory);
        _cloudFactory = cloudFactory;
        ArgumentNullException.ThrowIfNull(runtimes);
        _runtimes = runtimes;
        ArgumentNullException.ThrowIfNull(runtimeAudit);
        _runtimeAudit = runtimeAudit;
        ArgumentNullException.ThrowIfNull(supervisor);
        _supervisor = supervisor;
        ArgumentNullException.ThrowIfNull(footprintProvider);
        _footprintProvider = footprintProvider;
        ArgumentNullException.ThrowIfNull(ledger);
        _ledger = ledger;
        ArgumentNullException.ThrowIfNull(launchAdmissions);
        _launchAdmissions = launchAdmissions;
        ArgumentNullException.ThrowIfNull(externalEndpoints);
        _externalEndpoints = externalEndpoints;
        ArgumentNullException.ThrowIfNull(supervisorOptions);
        _supervisorOptions = supervisorOptions;
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        _hardwareProfiler = hardwareProfiler;
        _gpuWorkGate = gpuWorkGate;
        _launchOptions = launchOptions ?? new LlamaServerLaunchPolicyOptions();
    }

    /// <inheritdoc />
    public async Task<FixedFootprintReservation> TryReserveFixedFootprintAsync(ResourceFootprint footprint, CancellationToken ct)
    {
        if (footprint.GpuBytes < 0 || footprint.RamBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(footprint), "Resource axes must be non-negative.");
        }

        if (_hardwareProfiler is null)
        {
            return FixedFootprintReservation.Refused("The free GPU memory cannot be measured on this node.");
        }

        // The forced refresh runs under the gate, as DecideAsync's does: a decision taken on a snapshot read before it could over-admit.
        using var gate = await _ledger.EnterDecisionAsync(ct);
        var profile = await _hardwareProfiler.GetProfileAsync(forceRefresh: true, ct);
        if (profile.GpuProbeIndeterminate)
        {
            return FixedFootprintReservation.Refused("The GPU memory probe did not answer in time. Try again.");
        }

        if (profile.GpuVendor != GpuVendor.Nvidia)
        {
            return FixedFootprintReservation.Refused("No NVIDIA GPU is visible to the node.");
        }

        if (profile.AvailableVramBytes is not { } availableVram)
        {
            return FixedFootprintReservation.Refused("The free GPU memory could not be read. Try again.");
        }

        var reserved = _ledger.Reserved;
        var freeVram = availableVram - reserved.GpuBytes;
        if (footprint.GpuBytes > freeVram)
        {
            return FixedFootprintReservation.Refused(
                $"Not enough free GPU memory: {FormatGib(footprint.GpuBytes)} is needed and {FormatGib(freeVram)} is free. Eject a model or stop other GPU work, then try again.");
        }

        var freeRam = profile.AvailableRamBytes - reserved.RamBytes;
        if (footprint.RamBytes > freeRam)
        {
            return FixedFootprintReservation.Refused($"Not enough free memory: {FormatGib(footprint.RamBytes)} is needed and {FormatGib(freeRam)} is free.");
        }

        return new FixedFootprintReservation
        {
            Reservation = _ledger.Reserve(footprint)
        };
    }

    /// <inheritdoc />
    public Task<CapacityDecision> DecideAsync(string modelName, ModelRole role, CancellationToken ct)
    {
        return DecideAsync(new CapacityRequest
        {
            ModelName = modelName,
            Role = role
        }, ct);
    }

    /// <inheritdoc />
    /// <remarks>
    ///     A routing id is classified before any cloud or external match, so a cloud deployment that shares a local model's artifact key never
    ///     exempts that model: a runtime that reserves its own footprint (vLLM) is admitted unbudgeted, as its coordinator reserves; a pooled
    ///     runtime's model is budgeted under its artifact key, the name the supervisor and the footprint provider know it by.
    /// </remarks>
    public async Task<CapacityDecision> DecideAsync(CapacityRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.ModelName))
        {
            throw new ArgumentException("Capacity model name must be provided.", nameof(request));
        }

        if (request.RequiredContextTokens is <= 0)
        {
            throw new ArgumentException("Required context tokens must be positive when supplied.", nameof(request));
        }

        if (_runtimes.TryFindForModel(request.ModelName, out var runtime, out var artifactKey))
        {
            return runtime.Descriptor.Residency is RuntimeResidencyClass.FixedFootprintTenant or RuntimeResidencyClass.ExclusiveDevice
                ? Unbudgeted(CapacityVerdict.Allow, ReasonAllowFixedFootprint)
                : await DecideLocalAsync(request with
                {
                    ModelName = artifactKey
                }, ct);
        }

        // Cloud short-circuit: a cloud-routed model costs this node no bytes and no process, so it is admitted unprobed. Keyed on modelName, not the
        // node-default selection, because RuntimeChatClient re-selects per send: an active Codex session must not exempt a spawn naming a local model.
        if (_cloudFactory.IsCloudProviderSelected(request.ModelName))
        {
            return Unbudgeted(CapacityVerdict.Allow, ReasonAllowCloud);
        }

        // An operator-registered external model runs on someone else's hardware: no process, no weights, no RAM or VRAM here, and the byte-budget path
        // below would reject it as not installed. It grants no trust: see docs/wiki/04-agent-mode.md ("Capacity gate & sub-agent spawn").
        if (ExternalModelId.HasExternalScheme(request.ModelName))
        {
            return Unbudgeted(CapacityVerdict.Allow, ReasonAllowExternal);
        }

        return await DecideLocalAsync(request, ct);
    }

    /// <summary>The local decision for <paramref name="request" />, whose model name is the key the supervisor knows; no cloud or external-id match runs here.</summary>
    private async Task<CapacityDecision> DecideLocalAsync(CapacityRequest request, CancellationToken ct)
    {
        var modelName = request.ModelName;
        var role = request.Role;
        if (_externalEndpoints.Resolve(modelName, role) is not null)
        {
            return Unbudgeted(CapacityVerdict.Allow, ReasonAllowExternal);
        }

        // Warm the device audit OUTSIDE the ledger gate: its bounded, cached --list-devices probe would otherwise serialize every capacity decision behind a
        // one-time probe. The gated read below reuses that cache, and the GPU-load admission gate is taken later, inside the spawn, never under this gate.
        await _runtimeAudit.GetAuditAsync(forceRefresh: false, ct);

        // The decide-commit gate serializes the read-decide-reserve so two concurrent different-model spawns cannot both
        // pass on the same snapshot. Held only for this short sequence — no inference runs under it.
        using var gate = await _ledger.EnterDecisionAsync(ct);

        var runningSnapshot = await SnapshotRunningKeysAsync(ct);
        var running = runningSnapshot.Keys;

        // Already running for this (model, role): serialize on that process; no fit math, no second load.
        if (running.Contains(new RunningKey(modelName, role)))
        {
            return Unbudgeted(CapacityVerdict.QueueSameModel, ReasonQueueSameModel);
        }

        var launchSnapshot = _launchAdmissions.Snapshot(modelName, role);

        // Admitted and still loading for this (model, role): the launch joins that admission, so it books nothing and is never refused. Pooled roles too, and a
        // leaked lease whose process exited also lands here: the next ensure relaunches on that admission with no fresh budget check, under "Model is loading".
        if (launchSnapshot.HasRequestedKey)
        {
            return Unbudgeted(CapacityVerdict.QueueSameModel, ReasonQueueSameModelLoading);
        }

        // Pooled roles (embedder, reranker, decision) are spawned below every caller; the embedder is booked but never refused on budget.
        var isPooledRole = role is ModelRole.Embedding or ModelRole.Reranker or ModelRole.Decision;
        var neverReject = request.NeverRejectOnBudget;
        var canPublish = !launchSnapshot.HasGlobalBlocker;
        if (!canPublish && !neverReject)
        {
            return Reject(ReasonRejectLaunchBlocker, modelName, role, runningSnapshot, launchSnapshot);
        }

        // INVARIANT: the forced refresh runs UNDER the gate, never before it. The free-VRAM baseline nets out every resident model, so two racing decisions
        // sharing a pre-load snapshot would over-admit; the probe is wall-clock bounded, so holding the gate across it can never wedge the admission path.
        var profile = await _runtimeAudit.GetEffectiveProfileAsync(forceRefreshProfile: true, ct);
        var footprint = await _footprintProvider
            .ResolveFootprintAsync(modelName, role, profile, request.RequiredContextTokens, request.KvCacheType, ct);
        if (!footprint.IsKnown)
        {
            if (neverReject)
            {
                return AllowOverBudget(modelName, role, reservation: null);
            }

            if (footprint.IsNotInstalled)
            {
                return RejectNotInstalled(modelName, role);
            }

            return Reject(footprint.ExceedsProcessContext ? ReasonRejectContextTooLarge : ReasonRejectFootprintUnknown,
                modelName, role, runningSnapshot, launchSnapshot);
        }

        // Process-count headroom mirrors the supervisor's chat-model cap: companions (embedder, reranker) hold their own slots, so only chat-class keys count.
        // A pooled role and the supervisor's own chat admission skip it: at the cap the supervisor evicts within the class or refuses the launch itself.
        if (!isPooledRole && !request.SupervisorEnforcesProcessCap && CountChatClassProcesses(running, launchSnapshot) + 1 > _supervisorOptions.MaxLoadedProcesses)
        {
            return Reject(ReasonRejectProcessCap, modelName, role, runningSnapshot, launchSnapshot);
        }

        var hasUnmeasuredGpuLoad = !runningSnapshot.IsKnown
                                   || running.Count > 0
                                   || role == ModelRole.Chat
                                   && _supervisorOptions.Speculative.RequiresExternalDraftModel;
        var fits = TryFitByDownTier(request, profile, hasUnmeasuredGpuLoad, ref footprint, out var requiredWindowRefused);
        if (requiredWindowRefused)
        {
            return Reject(ByteBudgetDetail(profile, footprint.Resources), modelName, role, runningSnapshot, launchSnapshot);
        }

        if (!fits && !neverReject)
        {
            return Reject(ByteBudgetDetail(profile, footprint.Resources), modelName, role, runningSnapshot, launchSnapshot, isMemoryShortfall: true, footprint.Admission);
        }

        var committed = _footprintProvider.TryCommitAdmissionFootprint(footprint, out footprint);
        fits = fits && committed && FitsResourceBudget(profile, footprint.Resources, hasUnmeasuredGpuLoad);
        if (!fits && !neverReject)
        {
            return Reject(ByteBudgetDetail(profile, footprint.Resources), modelName, role, runningSnapshot, launchSnapshot, isMemoryShortfall: committed,
                committed ? footprint.Admission : null);
        }

        // Publish only after the exact footprint is reserved. Registry failure disposes the tentative reservation before
        // returning, preserving the ledger -> registry lock order and leaving neither half of the admission live.
        using var reservation = new AdmissionReservation(_ledger.Reserve(footprint.Resources), footprint.Admission);
        if (!request.PublishLaunchAdmission)
        {
            return fits ? AllowWithinBudget(request, footprint, profile, reservation, published: false) : AllowOverBudget(modelName, role, reservation);
        }

        if (canPublish && committed && footprint.Admission is not null && reservation.TryAttach(_launchAdmissions, footprint.Admission))
        {
            return fits ? AllowWithinBudget(request, footprint, profile, reservation, published: true) : AllowOverBudget(modelName, role, reservation);
        }

        // Only the embedder reaches here with a refused publication: it keeps the ledger bytes and launches unbound, as before it was gated.
        return neverReject
            ? AllowOverBudget(modelName, role, reservation)
            : Reject(ByteBudgetDetail(profile, footprint.Resources), modelName, role, runningSnapshot, launchSnapshot);
    }

    /// <summary>A decision that books no budget: a cloud or external model, or a launch that joins one already running or loading.</summary>
    private static CapacityDecision Unbudgeted(CapacityVerdict verdict, string reason) =>
        new()
        {
            Verdict = verdict,
            Reason = reason
        };

    /// <summary>
    ///     The chat-class processes running or admitted: companions (embedder, reranker, decision) hold their own slots, so only these count against
    ///     the supervisor's chat-model cap.
    /// </summary>
    private static int CountChatClassProcesses(IReadOnlySet<RunningKey> running, ProcessLaunchAdmissionSnapshot launchSnapshot) =>
        running.Select(static key => new ProcessLaunchAdmissionKey(key.ModelName, key.Role))
               .Concat(launchSnapshot.AdmittedKeys)
               .Where(static key => key.Role is not (ModelRole.Embedding or ModelRole.Reranker or ModelRole.Decision))
               .ToHashSet()
               .Count;

    /// <summary>Steps <paramref name="footprint" /> down admission tiers until it fits the budget, when the request allows it.</summary>
    /// <remarks>
    ///     A caller that NAMED a required window launches AT it (a benchmark replays its frozen -c), so a lower tier must never be admitted: the
    ///     reservation would under-book the window that process actually allocates. That case sets <paramref name="requiredWindowRefused" />. An
    ///     explore chat launch is also re-placed against live memory: expert offload before the ladder, a live-share Hybrid after it.
    /// </remarks>
    /// <returns>Whether the final footprint fits.</returns>
    private bool TryFitByDownTier(CapacityRequest request,
        HardwareProfile profile,
        bool hasUnmeasuredGpuLoad,
        ref ModelFootprint footprint,
        out bool requiredWindowRefused)
    {
        requiredWindowRefused = false;
        // Optional widening may never force a smaller window, different placement or a launch over the live reserve.
        while (footprint.Admission?.Allocation.ChatSlots > LlamaServerChatSlots.Count
               && (_supervisorOptions.Speculative.RequiresExternalDraftModel
                   || !HasSwarmHeadroom(profile, _ledger.Reserved, footprint.Resources, _launchOptions)))
        {
            if (!_footprintProvider.TryDownTierForAdmission(footprint, out var smaller)
                || smaller.Admission is null || smaller.Admission.Allocation.ChatSlots >= footprint.Admission.Allocation.ChatSlots)
            {
                return false;
            }

            footprint = smaller;
        }

        if (FitsResourceBudget(profile, footprint.Resources, hasUnmeasuredGpuLoad))
        {
            if (footprint.Admission?.Allocation.Placement == ProcessPlacementMode.ExpertOffload
                && ResolveLiveBudget(request, profile, footprint) is { } budget
                && TryPlaceWithinLiveBudget(request, profile, footprint, budget, PlacementStage.BeforeLadder, out var cached)
                && cached.Admission?.Allocation.MoeCacheMiB is > 0
                && cached.Admission.Allocation.ProcessContextTokens == footprint.Admission.Allocation.ProcessContextTokens)
            {
                footprint = cached;
            }

            return true;
        }

        if (!request.AllowAdmissionDownTier)
        {
            return false;
        }

        var live = ResolveLiveBudget(request, profile, footprint);
        if (live is not null && TryPlaceWithinLiveBudget(request, profile, footprint, live, PlacementStage.BeforeLadder, out var offload))
        {
            footprint = offload;
            return true;
        }

        var stable = footprint;
        while (!FitsResourceBudget(profile, footprint.Resources, hasUnmeasuredGpuLoad))
        {
            if (!_footprintProvider.TryDownTierForAdmission(footprint, out var downTiered))
            {
                if (live is null || !TryPlaceWithinLiveBudget(request, profile, stable, live, PlacementStage.AfterLadder, out var share))
                {
                    return false;
                }

                footprint = share;
                return true;
            }

            if (request.RequiredContextTokens is { } required
                && downTiered.Admission?.Allocation.ProcessContextTokens < required)
            {
                requiredWindowRefused = true;
                return false;
            }

            footprint = downTiered;
        }

        return true;
    }

    /// <summary>
    ///     The live memory an admission may re-place into, or <see langword="null" /> when re-placement does not apply: a chat explore launch that
    ///     publishes its admission, with no external draft model (its VRAM is not in the booking) and a global free-VRAM reading.
    /// </summary>
    private LiveBudget? ResolveLiveBudget(CapacityRequest request, HardwareProfile profile, ModelFootprint footprint)
    {
        if (request.Role != ModelRole.Chat
            || !request.PublishLaunchAdmission
            || _supervisorOptions.Speculative.RequiresExternalDraftModel
            || footprint.Admission?.ResolvedArguments.ExploreMode != true
            || profile.AvailableVramBytes is not { } globalFree)
        {
            return null;
        }

        var reserved = _ledger.Reserved;
        return new LiveBudget
        {
            GlobalFreeGpuBytes = globalFree,
            ReservedGpuBytes = reserved.GpuBytes,
            AvailableRamBytes = profile.AvailableRamBytes,
            ReservedRamBytes = reserved.RamBytes,
            ChatCacheRamBytes = _supervisorOptions.ChatCacheRamMiB * Mib
        };
    }

    /// <summary>A live re-placement that meets the caller's required window and fits both axes of the live budget.</summary>
    private bool TryPlaceWithinLiveBudget(CapacityRequest request,
        HardwareProfile profile,
        ModelFootprint current,
        LiveBudget live,
        PlacementStage stage,
        out ModelFootprint placed)
    {
        placed = current;
        if (!_footprintProvider.TryPlaceWithinLiveBudget(current, live, stage, out var candidate)
            || candidate.Admission is not { } admission
            || admission.Allocation.ProcessContextTokens < (request.RequiredContextTokens ?? 0)
            || !FitsResourceBudget(profile, candidate.Resources, hasUnmeasuredGpuLoad: false))
        {
            return false;
        }

        placed = candidate;
        return true;
    }

    /// <summary>The in-budget Allow; a pooled role's admission is logged at Debug, since its spawn happens below every caller and is otherwise silent.</summary>
    /// <remarks>
    ///     A chat Allow a caller decided itself (graph node, scheduler, integration, sub-agent) is logged at Information in the supervisor's
    ///     "Chat admission" vocabulary: the launch it feeds skips the supervisor's own decision, which would otherwise be the only trace.
    /// </remarks>
    private CapacityDecision AllowWithinBudget(CapacityRequest request,
        ModelFootprint footprint,
        HardwareProfile profile,
        AdmissionReservation reservation,
        bool published)
    {
        if (request.Role is ModelRole.Embedding or ModelRole.Reranker or ModelRole.Decision)
        {
            _logger.LogDebug("Capacity admitted pooled {Model} ({Role}); launch admission published: {Published}.", request.ModelName, request.Role, published);
        }
        else if (request.Role == ModelRole.Chat && !request.SupervisorEnforcesProcessCap)
        {
            _logger.LogInformation(
                "Chat admission for model {ModelName} (caller decision): Allow; free {FreeVramMiB} MiB VRAM, footprint {FootprintGpuMiB} MiB GPU, window {ContextTokens}, launch admission published: {Published}.",
                request.ModelName, profile.AvailableVramBytes / Mib, footprint.Resources.GpuBytes / Mib, footprint.Admission?.Allocation.ProcessContextTokens, published);
        }

        return reservation.TransferToDecision();
    }

    /// <summary>An Allow for a <see cref="CapacityRequest.NeverRejectOnBudget" /> caller that would otherwise have been refused, logged so the overcommit is visible.</summary>
    private CapacityDecision AllowOverBudget(string modelName, ModelRole role, AdmissionReservation? reservation)
    {
        _logger.LogInformation("Capacity admitted {Model} ({Role}) without a full admission: its budget or launch admission could not be confirmed.",
            modelName, role);
        return reservation?.TransferToDecision() ?? new CapacityDecision
        {
            Verdict = CapacityVerdict.Allow,
            Reason = ReasonAllow
        };
    }

    /// <summary>A rejection that is not about capacity at all: the reason says only that the model is missing, since nothing loaded has any bearing on it.</summary>
    private CapacityDecision RejectNotInstalled(string modelName, ModelRole role)
    {
        _logger.LogWarning("Capacity rejected {Model} ({Role}): the model is not installed.", modelName, role);
        return new CapacityDecision
        {
            Verdict = CapacityVerdict.RejectInsufficient,
            Reason = $"Model '{modelName}' is not installed on this node.",
            IsNotInstalled = true
        };
    }

    /// <summary>A rejection whose reason names the requested model and what is loaded, logged at Warning so the refusal is visible in the node log.</summary>
    private CapacityDecision Reject(string detail,
        string modelName,
        ModelRole role,
        RunningSnapshot runningSnapshot,
        ProcessLaunchAdmissionSnapshot launchSnapshot,
        bool isMemoryShortfall = false,
        ProcessLaunchAdmission? shortfallAdmission = null)
    {
        // A refusal never names the requested (model, role) itself: asking to eject the model being loaded is no advice.
        var requested = new RunningKey(modelName, role);
        var resident = runningSnapshot.Keys.Where(key => !key.Equals(requested)).ToArray();
        // A direct launch (a benchmark's exclusive spawn) carries no admission, but it is what a launch-blocker refusal waits on.
        var loading = launchSnapshot.AdmittedKeys
                                    .Concat(launchSnapshot.BlockingKeys)
                                    .Select(static key => new RunningKey(key.ModelName, key.Role))
                                    .Where(key => !key.Equals(requested) && !runningSnapshot.Keys.Contains(key))
                                    .Distinct()
                                    .ToArray();
        // The vLLM server is not a llama process, so "no model is loaded" would be false beside it: a memory refusal names it instead.
        var vllmHoldsGpu = detail.StartsWith(ByteBudgetStem, StringComparison.Ordinal) && _gpuWorkGate?.Holders.Contains(GpuWorkKind.VllmServer) == true;
        var loaded = loading.Length == 0 ? "The loaded models could not be listed." : $"The loaded models could not be listed. Loading now: {Describe(loading)}.";
        if (runningSnapshot.IsKnown)
        {
            loaded = (resident.Length, loading.Length) switch
            {
                (0, 0) when vllmHoldsGpu => VllmHoldsGpuSentence,
                (0, 0) => "No model is loaded.",
                (_, 0) => $"Loaded now: {Describe(resident)}.",
                (0, _) => $"Loading now: {Describe(loading)}.",
                _ => $"Loaded now: {Describe(resident)}. Loading now: {Describe(loading)}."
            };
        }

        // Only a loaded model can be ejected; ejecting cannot make an unknown footprint known or grow a process's window, and a launch blocker clears on its own.
        var hint = runningSnapshot.IsKnown && resident.Length > 0
                                           && !string.Equals(detail, ReasonRejectFootprintUnknown, StringComparison.Ordinal)
                                           && !string.Equals(detail, ReasonRejectContextTooLarge, StringComparison.Ordinal)
                                           && !string.Equals(detail, ReasonRejectLaunchBlocker, StringComparison.Ordinal)
            ? " Eject one of them or pick a loaded model."
            : string.Empty;
        if (vllmHoldsGpu && !string.Equals(loaded, VllmHoldsGpuSentence, StringComparison.Ordinal))
        {
            hint += " " + VllmHoldsGpuSentence;
        }

        var reason = $"Insufficient capacity for '{modelName}' ({role}): {detail} {loaded}{hint}";
        _logger.LogWarning("Capacity rejected {Model} ({Role}): {Detail} {Loaded}",
            modelName, role, detail, loaded);
        return new CapacityDecision
        {
            Verdict = CapacityVerdict.RejectInsufficient,
            Reason = reason,
            IsMemoryShortfall = isMemoryShortfall,
            Admission = shortfallAdmission
        };
    }

    /// <summary>The byte-budget refusal with the short axis's need and free figure (net of the ledger), when the free figure is measured.</summary>
    private string ByteBudgetDetail(HardwareProfile profile, ResourceFootprint needed)
    {
        var reserved = _ledger.Reserved;
        if (profile.AvailableVramBytes is { } availableVram && needed.GpuBytes > availableVram - reserved.GpuBytes)
        {
            return $"{ByteBudgetStem}: {FormatGib(needed.GpuBytes)} of GPU memory is needed and {FormatGib(availableVram - reserved.GpuBytes)} is free.";
        }

        var freeRam = profile.AvailableRamBytes - reserved.RamBytes;
        return needed.RamBytes > 0 && profile.AvailableRamBytes > 0 && needed.RamBytes > freeRam
            ? $"{ByteBudgetStem}: {FormatGib(needed.RamBytes)} of memory is needed and {FormatGib(freeRam)} is free."
            : ReasonRejectByteBudget;
    }

    private static string FormatGib(long bytes) =>
        string.Create(CultureInfo.InvariantCulture, $"{Math.Max(0, bytes) / (double)(1024 * Mib):0.0} GiB");

    private static string Describe(IEnumerable<RunningKey> keys) =>
        string.Join(", ", keys.Select(static key => $"'{key.ModelName}' ({key.Role})"));

    /// <summary>Extra slots require both readings and leave the launch reserves available for other users.</summary>
    internal static bool HasSwarmHeadroom(HardwareProfile profile, ResourceFootprint reserved, ResourceFootprint request, LlamaServerLaunchPolicyOptions options) =>
        profile is { GpuProbeIndeterminate: false, GpuAccelAvailable: true, VramKnown: true, VramBytes: { } total, AvailableVramBytes: { } free }
        && HasSwarmHeadroom(new ResourceFootprint(total, profile.TotalRamBytes), new ResourceFootprint(free, profile.AvailableRamBytes), reserved, request, options);

    internal static bool HasSwarmHeadroom(ResourceFootprint total, ResourceFootprint available, ResourceFootprint reserved,
        ResourceFootprint request, LlamaServerLaunchPolicyOptions options) =>
        total is { GpuBytes: > 0, RamBytes: > 0 } && available is { GpuBytes: > 0, RamBytes: > 0 }
                                                  && FitsWithReserve(available.GpuBytes, reserved.GpuBytes, options.GpuReserveBytes(total.GpuBytes), request.GpuBytes)
                                                  && FitsWithReserve(available.RamBytes, reserved.RamBytes, options.RamReserveBytes(total.RamBytes), request.RamBytes);

    private static bool FitsWithReserve(long available, long pending, long reserve, long demand) =>
        pending >= 0 && demand >= 0 && available >= reserve && available - reserve - pending >= demand;

    /// <summary>Whether the footprint fits every non-zero resource axis of the live free baseline, less the in-flight ledger reservations.</summary>
    /// <remarks>
    ///     The free baseline already nets out resident loaded models, so only the ledger's reservations are subtracted. A zero axis needs no
    ///     measurement: a fully GPU-resident llama.cpp allocation memory-maps the GGUF and therefore carries no committed-RAM reservation.
    /// </remarks>
    private bool FitsResourceBudget(HardwareProfile profile, ResourceFootprint footprint, bool hasUnmeasuredGpuLoad)
    {
        var reserved = _ledger.Reserved;
        if (footprint.RamBytes > 0)
        {
            var freeRam = profile.AvailableRamBytes - reserved.RamBytes;
            if (profile.AvailableRamBytes <= 0 || footprint.RamBytes > freeRam)
            {
                return false;
            }
        }

        var useGpu = profile is { GpuAccelAvailable: true, VramKnown: true } && profile.VramBytes is > 0;
        if (useGpu)
        {
            // Preferred: the measured free-VRAM baseline nets out VRAM already held by the main chat model and any warm
            // sub-agent servers — none of which pass through the ledger — so subtract only the ledger reservations.
            if (profile.AvailableVramBytes is { } freeVram)
            {
                return footprint.GpuBytes <= freeVram - reserved.GpuBytes;
            }

            // NVIDIA has an authoritative global-free reader, so a missing measurement fails closed: total VRAM cannot reveal residents outside the ledger and would over-admit.
            // Other vendors expose only total VRAM, which hides a resident process or a second draft GGUF: safe only for a first, non-external-draft launch, and the process cap is not accounting.
            if (profile.GpuVendor == GpuVendor.Nvidia)
            {
                return false;
            }

            if (hasUnmeasuredGpuLoad)
            {
                return false;
            }

            return footprint.GpuBytes <= profile.VramBytes!.Value - reserved.GpuBytes;
        }

        return footprint.GpuBytes == 0;
    }

    /// <summary>The supervisor's running <c>(model, role)</c> keys, or an explicit unknown state when the probe fails.</summary>
    /// <remarks>
    ///     A probe failure preserves the uncertainty: CPU and free-VRAM decisions still have authoritative byte baselines, while the non-NVIDIA
    ///     total-VRAM fallback must reject, because it cannot establish whether unledgered residents already consume that total.
    /// </remarks>
    private async Task<RunningSnapshot> SnapshotRunningKeysAsync(CancellationToken ct)
    {
        try
        {
            var health = await _supervisor.CheckHealthAsync(ct);

            // EXITED entries are not running: the supervisor keeps a corpse until the idle reaper collects it (up to a quarter of the idle TTL), and counting one burns
            // a slot and serializes the caller on a process that can never grant a lease. An unresponsive process still holds VRAM and a slot, so only HasExited is filtered.
            return new RunningSnapshot(health
                                       .Where(static process => !process.HasExited)
                                       .Select(process => new RunningKey(process.ModelName, process.Role))
                                       .ToHashSet(),
                IsKnown: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A probe failure must not throw out of the gate. Preserve the uncertainty so any decision relying on
            // total VRAM rather than a live free-VRAM/RAM baseline can fail closed instead of treating unknown as empty.
            return new RunningSnapshot(new HashSet<RunningKey>(), IsKnown: false);
        }
    }

    // A running model identity keyed on (model, role), matching the supervisor's case-insensitive process identity.
    private readonly record struct RunningKey(string ModelName, ModelRole Role)
    {
        public bool Equals(RunningKey other) =>
            Role == other.Role && string.Equals(ModelName, other.ModelName, StringComparison.OrdinalIgnoreCase);

        public override int GetHashCode() =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(ModelName), Role);
    }

    private readonly record struct RunningSnapshot(IReadOnlySet<RunningKey> Keys, bool IsKnown);

    private sealed class AdmissionReservation : IDisposable
    {
        private readonly ProcessLaunchAdmission? _admission;
        private IDisposable? _reservation;

        public AdmissionReservation(IDisposable footprintReservation, ProcessLaunchAdmission? admission)
        {
            ArgumentNullException.ThrowIfNull(footprintReservation);
            _reservation = footprintReservation;
            _admission = admission;
        }

        public bool TryAttach(IProcessLaunchAdmissionRegistry registry, ProcessLaunchAdmission admission)
        {
            var launchLease = registry.Acquire(admission);
            if (launchLease is null)
            {
                return false;
            }

            try
            {
                _reservation = new CompositeReservation(launchLease, _reservation!);
                return true;
            }
            catch
            {
                launchLease.Dispose();
                throw;
            }
        }

        public CapacityDecision TransferToDecision()
        {
            var decision = new CapacityDecision
            {
                Verdict = CapacityVerdict.Allow,
                Reason = ReasonAllow,
                Reservation = _reservation,
                Admission = _admission
            };
            _reservation = null;
            return decision;
        }

        public void Dispose()
        {
            _reservation?.Dispose();
            _reservation = null;
        }
    }

    private sealed class CompositeReservation : IDisposable
    {
        private readonly IDisposable _launchLease;
        private readonly IDisposable _footprintReservation;
        private int _disposed;

        public CompositeReservation(IDisposable launchLease, IDisposable footprintReservation)
        {
            _launchLease = launchLease;
            _footprintReservation = footprintReservation;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try
            {
                _launchLease.Dispose();
            }
            finally
            {
                _footprintReservation.Dispose();
            }
        }
    }
}
