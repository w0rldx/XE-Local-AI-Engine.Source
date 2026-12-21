namespace XE_Local_AI_Engine.Providers.LlamaServer.Implementation;

using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Logging;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Capabilities;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Providers.LlamaServer.Options;
using XE_Local_AI_Engine.Providers.ProcessSupervision;
using XE_Local_AI_Engine.Providers.ProcessSupervision.Contracts;

/// <summary>
///     Spawn half of <see cref="LlamaServerProcessSupervisor" />: the restart-with-backoff loop, the launch attempt
///     that resolves the binary, builds the plan and starts the child, the readiness wait, and the load and
///     layer-placement bookkeeping.
/// </summary>
public sealed partial class LlamaServerProcessSupervisor
{
    /// <summary>
    ///     Spawns the process for <paramref name="key" />, retrying on a failed start up to the restart cap with a
    ///     linear backoff; exceeding the cap surfaces a sanitized <see cref="LlamaRuntimeException" />.
    /// </summary>
    private async Task<RunningProcess> SpawnWithRestartAsync(ProcessKey key,
        ProcessLaunchAdmission? admission,
        ModelResidencyIntent intent,
        CancellationToken ct)
    {
        Exception? lastError = null;
        var readinessTimeoutRetries = 0;
        for (var attempt = 0; attempt < _options.MaxRestartAttempts; attempt++)
        {
            if (attempt > 0)
            {
                await Task.Delay(RestartBackoffStep * attempt, _timeProvider, ct).ConfigureAwait(false);
            }

            try
            {
                return await SpawnOnceAsync(key, admission, intent, ct).ConfigureAwait(false);
            }
            catch (LlamaRuntimeException ex) when (ex is LlamaRuntimeNotInstalledException || ex.Data.Contains(NonRetryableMarker))
            {
                // Deterministic failures (cap reached, model or runtime not installed, no free port, crash-on-load) are policy
                // outcomes, not transient crashes — surface them as-is instead of burning retries on a guaranteed re-failure.
                _logger.LogError(ex, "llama-server start failed for model {ModelName} role {Role}: {Reason}",
                    key.ModelName, key.Role, ex.Message);
                throw;
            }
            catch (LlamaRuntimeException ex) when (ex.Data.Contains(ReadinessTimeoutMarker))
            {
                // A readiness TIMEOUT (process alive but slow to load) is not a transient crash: retrying it many times multiplies the kill/reload thrash (a measured
                // ~6 min stall). Retry at most MaxReadinessTimeoutRetries times, independent of MaxRestartAttempts, then surface the classified "not ready" failure.
                lastError = ex;
                readinessTimeoutRetries++;
                _logger.LogWarning(ex, "llama-server readiness timed out for model {ModelName} role {Role} (readiness-timeout attempt {ReadinessAttempt}; {MaxReadinessRetries} retry(ies) allowed).",
                    key.ModelName, key.Role, readinessTimeoutRetries, _options.MaxReadinessTimeoutRetries);

                if (readinessTimeoutRetries > _options.MaxReadinessTimeoutRetries)
                {
                    _logger.LogError(ex, "llama-server did not become ready for model {ModelName} role {Role} after {ReadinessAttempts} readiness attempt(s); not retrying further.",
                        key.ModelName, key.Role, readinessTimeoutRetries);
                    throw;
                }
            }
            catch (GpuModelLoadAdmissionTimeoutException ex)
            {
                // A bounded GPU-load admission wait elapsed (another model load did not become ready in time): not a transient crash, so surface its sanitized
                // message immediately rather than burning restart attempts re-queuing behind a still-contended gate.
                _logger.LogError(ex, "llama-server spawn for model {ModelName} role {Role} could not acquire GPU-load admission in time.",
                    key.ModelName, key.Role);
                throw;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OperatorEjectedException)
            {
                // An operator-eject veto propagates as-is: an expected skip, never restarted, wrapped or logged as a failed start.
                lastError = ex;
            }
        }

        // Retries exhausted: surface (and now log) the LAST underlying cause, which the sanitized wrapper otherwise hides.
        _logger.LogError(lastError, "llama-server failed to start for model {ModelName} role {Role} after {Attempts} attempt(s).",
            key.ModelName, key.Role, _options.MaxRestartAttempts);
        if (lastError is LlamaRuntimeException unread && unread.Data.Contains(HeaderUnreadMarker))
        {
            throw new LlamaRuntimeException(unread.Message, unread);
        }

        throw new LlamaRuntimeException("The local model runtime failed to start after several attempts. Check available memory and try again.",
            lastError ?? new InvalidOperationException("Spawn failed."));
    }

    /// <summary>
    ///     One normal spawn attempt: admit under the cap, allocate a port, launch, health-probe, register. The launch
    ///     args come from the profile resolver (frozen-profile replay or explore-mode auto-fit) for this
    ///     <c>(model, role, backend)</c>.
    /// </summary>
    private Task<RunningProcess> SpawnOnceAsync(ProcessKey key,
        ProcessLaunchAdmission? admission,
        ModelResidencyIntent intent,
        CancellationToken ct)
    {
        // The resolver is awaited inside the core, after variant selection and before admission, so a slow profile read never stalls admission for other keys.
        // No startup capture and no forced diagnostic metrics; the launch policy (deterministic context, GPU KV/FA, CPU threads) applies to this serving path.
        return SpawnCoreAsync(key,
            (variant, c) => _profileResolver.ResolveAsync(key.ModelName, key.Role, variant, c),
            startupCapture: null,
            fitParamsCapture: null,
            ensureMetrics: false,
            applyLaunchPolicy: true,
            admission,
            ct,
            intent: intent);
    }

    /// <summary>
    ///     Shared spawn core for the resolver-driven normal path and the explicit-args operator profiling path: resolve
    ///     the model file, variant and binary, obtain the launch args, then admit, allocate a port, launch, probe and
    ///     register.
    /// </summary>
    /// <remarks>
    ///     <paramref name="resolveArgs" /> is awaited BEFORE the admission gate is taken, so a slow profile read never
    ///     stalls admission for other keys. With <paramref name="startupCapture" /> and
    ///     <paramref name="fitParamsCapture" /> <see langword="null" /> and <paramref name="ensureMetrics" />
    ///     <see langword="false" /> — the normal-path defaults — the built spec carries no profiling additions.
    ///     Candidate sequencing: docs/wiki/03-local-runtime-and-providers.md, "Spawn attempt sequencing, startup capture and one-shot fallbacks".
    /// </remarks>
    private async Task<RunningProcess> SpawnCoreAsync(ProcessKey key,
        Func<GpuVariant, CancellationToken, Task<ResolvedLaunchArguments>> resolveArgs,
        Action<string>? startupCapture,
        Action<string>? fitParamsCapture,
        bool ensureMetrics,
        bool applyLaunchPolicy,
        ProcessLaunchAdmission? admission,
        CancellationToken ct,
        LlamaServerBenchmarkLaunchPolicy? benchmarkPolicy = null,
        bool profilingOwned = false,
        ModelResidencyIntent intent = ModelResidencyIntent.Interactive)
    {
        var inputs = await PrepareLaunchInputsAsync(key, resolveArgs, admission, benchmarkPolicy, ct).ConfigureAwait(false);
        using var starting = await _binaryManager.AcquireUseAsync(inputs.Binary, ct).ConfigureAwait(false);
        var variant = inputs.Variant;
        if (fitParamsCapture is not null && inputs.Admitted?.Allocation.MoeCacheMiB is > 0)
        {
            throw NonRetryable("A live expert cache depends on available memory and cannot be frozen for replay.");
        }

        // Serializes the spawn-through-readiness window of GPU-backed loads process-wide; CPU loads bypass. Acquired HERE, immediately before the cap decision that
        // may evict, and spanning BOTH plan attempts below. On the GPU load-admission gate, see wiki 03, section Spawn attempt sequencing.
        using var admissionTicket = variant == GpuVariant.Cpu
            ? null
            : await _loadAdmission.AcquireAsync(ct).ConfigureAwait(false);

        // The central launch policy fills in the deterministic context, the GPU KV-quant + flash-attention optimization and the CPU thread policy. Replay profiling
        // bypasses it, the frozen args BEING the experiment; explore applies it, or the fit helper reports its automatic non-replayable defaults, as seen on b9692.
        var planSet = await BuildLaunchPlanCandidatesAsync(key,
                variant,
                inputs.Resolved,
                applyLaunchPolicy,
                inputs.Admitted?.Allocation,
                inputs.Booking,
                ct)
            .ConfigureAwait(false);
        var planCandidates = planSet.Candidates;

        Exception? optimizedFailure = null;
        for (var attempt = 0; attempt < planCandidates.Count; attempt++)
        {
            var candidate = planCandidates[attempt];
            var isSafeRetry = candidate.AttemptKind == LlamaServerLoadAttemptKind.SafeRetry;
            var port = await _reaper.AdmitAndAllocatePortAsync(key.Role, intent, ct).ConfigureAwait(false);

            IProcessTreeHandle? handle = null;
            long? readinessStartedTimestamp = null;
            var readinessRecorded = false;
            var reachedReadiness = false;
            var automaticCapture = applyLaunchPolicy ? new LlamaServerBoundedStartupCapture() : null;

            // Latches llama.cpp's layer-placement banner out of the streamed startup output. Deliberately NOT read off automaticCapture: that buffer is bounded and
            // at the verbosity the banner requires it is printed around line 155, outside any small window.
            var placementSniffer = variant == GpuVariant.Cpu ? null : new LlamaServerLayerPlacementSniffer();

            // Flipped once this child is serving, to detach the automatic startup capture below. It stays false for the whole load, and forever on a spawn that
            // never reaches readiness, so the placement banner and every failure message still reach the sniffer and the startup buffer.
            var servingWindow = new LlamaServerDiagnosticVerbosityWindow();
            try
            {
                var capabilityDecision = ApplyCapabilityGate(ComposeAttemptSpec(key,
                        inputs,
                        candidate,
                        port,
                        ensureMetrics,
                        startupCapture,
                        fitParamsCapture,
                        benchmarkPolicy,
                        automaticCapture,
                        placementSniffer,
                        servingWindow),
                    inputs.CapabilityManifest,
                    ensureMetrics);
                var spec = capabilityDecision.Spec;

                var fittedArgsForSuccessfulAttempt = fitParamsCapture is not null && candidate.Resolved.ExploreMode && variant != GpuVariant.Cpu
                    ? await RunFitParamsAsync(spec, ct).ConfigureAwait(false)
                    : null;

                var freeVramBeforeLoad = await SampleAdmittedLoadFreeVramOrNullAsync(inputs, ct).ConfigureAwait(false);
                readinessStartedTimestamp = _timeProvider.GetTimestamp();
                handle = _launcher.Launch(spec);

                // Receipted from here on, so a host killed mid-load leaves a record the next start can reap by; every teardown below disposes the handle,
                // which removes it. A receipt that cannot be written leaves the raw handle, never a failed spawn.
                handle = await _spawnReceipts.TrackAsync(handle, spec.ExecutablePath, $"{key.ModelName}/{key.Role} port {port}", ct).ConfigureAwait(false);
                handle = await RetainRuntimeAsync(handle, inputs.Binary, ct).ConfigureAwait(false);
                _logger.LogInformation("llama-server spawned for model {ModelName} role {Role} (pid {ProcessId}, port {Port}){LaunchPlan}.",
                    key.ModelName, key.Role, handle.ProcessId, port, LlamaServerLaunchArgumentComposer.DescribeLaunchPlan(candidate.Plan));

                await WaitForReadyOrExitAsync(handle, spec.BaseAddress, inputs.ReadinessTimeout, ct).ConfigureAwait(false);
                reachedReadiness = true;
                var readinessDuration = _timeProvider.GetElapsedTime(readinessStartedTimestamp.Value);
                _logger.LogInformation("llama-server ready for model {ModelName} role {Role} (pid {ProcessId}) after {ElapsedMs:F0} ms (readiness budget {BudgetSeconds:F0}s).",
                    key.ModelName, key.Role, handle.ProcessId, readinessDuration.TotalMilliseconds, inputs.ReadinessTimeout.TotalSeconds);
                await WarnIfOverBookedAsync(key, inputs, candidate, freeVramBeforeLoad, placementSniffer, ct).ConfigureAwait(false);

                var running = await RegisterReadyProcessAsync(key,
                        inputs,
                        candidate,
                        spec,
                        port,
                        handle,
                        readinessDuration,
                        placementSniffer,
                        servingWindow,
                        fittedArgsForSuccessfulAttempt,
                        fitParamsCapture,
                        capabilityDecision.OmittedOptions,
                        benchmarkPolicy,
                        profilingOwned,
                        servedFirstCandidate: attempt == 0,
                        ct)
                    .ConfigureAwait(false);

                // RegisterReadyProcessAsync published the Ready observation as its last step; latch it, which is what keeps the catch paths from recording a second one.
                readinessRecorded = true;
                return running;
            }
            catch (OperatorEjectedException)
            {
                // Publication was vetoed by an operator eject: clean up and propagate, with no port-race check, safe fallback or down-tier.
                RecordIncompleteReadinessAttempt(LlamaServerReadinessOutcome.Cancelled);
                await TearDownRefusedAttemptAsync(key, handle, port).ConfigureAwait(false);

                // The safe config still reached readiness where the optimized one failed: that verdict holds whether or not the eject let the process publish.
                if (isSafeRetry && reachedReadiness)
                {
                    await RecordSafeRetryVerdictWithinBudgetAsync(key, variant, candidate, ct).ConfigureAwait(false);
                }

                throw;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                RecordIncompleteReadinessAttempt(LlamaServerReadinessOutcome.Cancelled);
                await TearDownFailedAttemptAsync(handle, port).ConfigureAwait(false);
                throw;
            }
            catch (Exception ex)
            {
                RecordIncompleteReadinessAttempt(LlamaServerReadinessOutcome.Failed);
                // Launch/readiness failed: tree-kill the half-started child and free its reserved port (under the
                // admission gate, since the reserved-port set backs the cap count) before deciding whether to fall back.
                await TearDownFailedAttemptAsync(handle, port).ConfigureAwait(false);

                ThrowIfPortWasTaken(key, port, automaticCapture, ex);

                if (ShouldRetryWithSafeCandidate(ex, key, variant, canFallBack: !isSafeRetry && attempt + 1 < planCandidates.Count))
                {
                    optimizedFailure = ex;
                    continue;
                }

                // A capability rejection is known before process launch, so no further candidate can change the outcome.
                if (ex.Data.Contains(CapabilityIncompatibleMarker))
                {
                    throw;
                }

                if (await DownTierAfterOutOfMemoryOrNullAsync(key, variant, candidate, automaticCapture, planSet, inputs.Booking?.Allocation, ct).ConfigureAwait(false) is { } downTieredSet)
                {
                    planSet = downTieredSet;
                    continue;
                }

                // Any other failure propagates, including the readiness-timeout marker the restart loop keys on.
                throw;
            }

            void RecordIncompleteReadinessAttempt(LlamaServerReadinessOutcome outcome)
            {
                if (readinessRecorded || readinessStartedTimestamp is not { } started)
                {
                    return;
                }

                _ = RecordLoadTelemetry(key,
                    variant,
                    inputs.CapabilityManifest.Version ?? inputs.Binary.Version,
                    inputs.CapabilityManifest.ExecutableSha256,
                    _timeProvider.GetElapsedTime(started),
                    outcome,
                    variant == GpuVariant.Cpu ? LlamaServerPlacementOutcome.Cpu : LlamaServerPlacementOutcome.Unknown,
                    candidate.AttemptKind,
                    inputs.Speculative,
                    inputs.Admitted);
                readinessRecorded = true;
            }
        }

        // Unreachable: the loop returns on success or throws on the final candidate; the fallback keeps the analyzer happy.
        throw optimizedFailure ?? new InvalidOperationException("llama-server spawn produced no launch attempt.");
    }

    /// <summary>
    ///     Everything a spawn resolves before the admission gate: model files, readiness deadline, speculative
    ///     settings, the launched binary and its manifest, and the launch args.
    /// </summary>
    private async Task<SpawnLaunchInputs> PrepareLaunchInputsAsync(ProcessKey key,
        Func<GpuVariant, CancellationToken, Task<ResolvedLaunchArguments>> resolveArgs,
        ProcessLaunchAdmission? admission,
        LlamaServerBenchmarkLaunchPolicy? benchmarkPolicy,
        CancellationToken ct)
    {
        var modelFilePath = await _modelStore.ResolveModelFilePathAsync(key.ModelName, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(modelFilePath))
        {
            var notInstalled = new LlamaModelNotInstalledException("The requested model is not installed.");
            notInstalled.Data[NonRetryableMarker] = true;
            throw notInstalled;
        }

        // A LoRA-adapter model has no weights of its own: llama-server loads the installed BASE model and applies this entry's file as the adapter. Resolving it
        // here, not inside the spec builder, keeps every size-derived decision below — the readiness deadline above all — accounting for the bytes actually loaded.
        string? adapterFilePath = null;
        var adapterSizeBytes = 0L;
        try
        {
            if (await _modelStore.ResolveAdapterLaunchAsync(key.ModelName, ct).ConfigureAwait(false) is { } adapterLaunch)
            {
                modelFilePath = adapterLaunch.BaseModelFilePath;
                adapterFilePath = adapterLaunch.AdapterFilePath;
                adapterSizeBytes = adapterLaunch.AdapterSizeBytes;
            }
        }
        catch (GgufAdapterBaseModelMissingException exception)
        {
            throw NonRetryable(exception.Message);
        }

        // A vision model's mmproj projector companion — passed to llama-server as --mmproj so it accepts image input.
        // Chat role only (embedding/reranker never take images); null for a text-only model, which gets no --mmproj.
        var projectorFilePath = key.Role == ModelRole.Chat
            ? await _modelStore.ResolveProjectorFilePathAsync(key.ModelName, ct).ConfigureAwait(false)
            : null;

        // The cold-start readiness deadline scales with the on-disk model size: a large model loads proportionally slower, and a fixed constant would kill and
        // retry it before it can finish (a measured hang). A missing or unreadable size (0) falls back to the base timeout.
        var readinessTimeout = _options.ResolveReadinessTimeout(TryGetFileSizeBytes(modelFilePath) + adapterSizeBytes);

        var embeddingPooling = key.Role == ModelRole.Embedding ? await ResolveEmbeddingPoolingAsync(key.ModelName, ct).ConfigureAwait(false) : null;
        var launchTuning = LlamaServerLaunchArgumentComposer.ResolveChatLaunchTuning(benchmarkPolicy, _options);
        var speculative = await ResolveSpeculativeAsync(key, launchTuning.Speculative, ct).ConfigureAwait(false);

        var variant = await _variantSelector.SelectVariantAsync(ct).ConfigureAwait(false);
        if (admission is not null)
        {
            await EnsureAdmissionStillMatchesAsync(key, variant, admission, modelFilePath, ct).ConfigureAwait(false);
        }

        var binary = await _binaryManager.EnsureBinaryAsync(variant, ct).ConfigureAwait(false);
        using var runtimeUse = await _binaryManager.AcquireUseAsync(binary, ct).ConfigureAwait(false);

        // Follow the binary actually launched: the manager can serve a DIFFERENT variant than was selected, and everything below keys off this one. The admission
        // identity check above stays on the SELECTED variant. On following the served binary, see wiki 03, section Spawn attempt sequencing, startup capture and one-shot fallbacks.
        variant = binary.Variant;
        var capabilityManifest = await _capabilityManifestProbe.GetManifestAsync(binary, ct).ConfigureAwait(false);
        if (!capabilityManifest.ProbeSucceeded)
        {
            throw NonRetryable("The selected llama.cpp runtime could not report its supported server options. Reinstall or rebuild the runtime and try again.");
        }

        // Resolve the launch args (frozen-profile replay, explore-mode auto-fit or operator-supplied profiling args) BEFORE the admission gate, so a slow profile
        // read never stalls admission for other keys. A ticket whose variant the override moved off carries no args or allocation that apply here. See wiki 03.
        var admitted = admission?.Variant == variant ? admission : null;
        if (admission?.Allocation.MoeCacheMiB is > 0 && (admitted is null || !capabilityManifest.SupportsMappedExpertCache))
        {
            if (admitted is null || admission.Allocation.RequiresMappedExperts)
            {
                throw NonRetryable("Mapped MoE experts require the admitted GPU backend and llama.cpp b13171 or newer with --moe-cache-mib and --load-mode.");
            }

            // A full RAM booking can still use the legacy CPU expert path.
            admitted = admission with
            {
                Allocation = admission.Allocation with
                {
                    MoeCacheMiB = null
                }
            };
        }

        var resolved = await resolveArgs(variant, ct).ConfigureAwait(false);
        // A ticket launches its args only while they are still the model's launch settings (an edit fails the send once; a free-VRAM pressure flip is no
        // edit). An explore names no profile, so even an unchanged one is checked against the profile it stood in for.
        if (admitted is not null && (admitted.ResolvedArguments != resolved || resolved.ExploreMode))
        {
            if (!await IsPressureOnlyDifferenceAsync(key, variant, admitted, ct).ConfigureAwait(false))
            {
                throw NonRetryable("The local model's launch settings changed after admission. Send again.");
            }

            resolved = admitted.ResolvedArguments;
        }

        return new SpawnLaunchInputs(modelFilePath,
            embeddingPooling,
            adapterFilePath,
            projectorFilePath,
            readinessTimeout,
            launchTuning,
            speculative,
            variant,
            binary,
            capabilityManifest,
            admitted,
            admission,
            resolved);
    }

    /// <summary>
    ///     Whether the pressure-free resolve admission recorded is the pressure-free resolve now, and the admitted arguments are
    ///     that resolve or the pressure explore standing in for it: then only the free-VRAM reading moved.
    /// </summary>
    private async Task<bool> IsPressureOnlyDifferenceAsync(ProcessKey key, GpuVariant variant, ProcessLaunchAdmission admitted, CancellationToken ct)
    {
        var pressureFree = await _profileResolver.ResolveForVerificationAsync(key.ModelName, key.Role, variant, ct).ConfigureAwait(false);
        // A frozen profile re-explored since admission resolves explore on both sides now: only the recorded pressure-free identity tells it apart.
        // An admission without one launched its own pressure-free arguments.
        return (admitted.PressureFreeArguments ?? admitted.ResolvedArguments) == pressureFree
               && (admitted.ResolvedArguments == pressureFree
                   || admitted.ResolvedArguments == ResolvedLaunchArguments.Explore().WithCpuThreads(pressureFree.CpuThreadsOverride, pressureFree.CpuThreadsBatchOverride));
    }

    /// <summary>
    ///     Settles the speculative-decoding settings a chat launch uses: an external-draft mode must find its draft
    ///     GGUF, and a main-model-heads mode drops a configured draft path.
    /// </summary>
    private async Task<SpeculativeDecodingSettings> ResolveSpeculativeAsync(ProcessKey key, SpeculativeDecodingSettings speculative, CancellationToken ct)
    {
        // A chat-role EXTERNAL-DRAFT speculative mode must find its draft GGUF before launch, or llama-server dies cryptically: a deterministic misconfiguration,
        // so non-retryable like the model-not-installed guard. The operator names an installed chat model; an explicit SpeculativeDraftModelPath wins.
        if (key.Role == ModelRole.Chat && speculative.RequiresExternalDraftModel)
        {
            var draftModelPath = speculative.DraftModelPath;
            if (string.IsNullOrWhiteSpace(draftModelPath) && !string.IsNullOrWhiteSpace(_options.SpeculativeDraftModelName))
            {
                draftModelPath = await _modelStore.ResolveModelFilePathAsync(_options.SpeculativeDraftModelName, ct).ConfigureAwait(false);
                speculative = speculative with
                {
                    DraftModelPath = draftModelPath
                };
            }

            if (string.IsNullOrWhiteSpace(draftModelPath) || !File.Exists(draftModelPath))
            {
                throw NonRetryable("Speculative decoding is set to a draft model, but the configured draft model file was not found. Check the draft model or disable speculative decoding.");
            }
        }
        else if (key.Role == ModelRole.Chat
                 && speculative.ModeClass is SpeculativeModeClass.MainModelHeads
                 && (!string.IsNullOrWhiteSpace(speculative.DraftModelPath) || !string.IsNullOrWhiteSpace(_options.SpeculativeDraftModelName)))
        {
            // Ignored, not rejected: a stored setting can still name a draft model for draft-mtp (older releases required one), and rejecting it would turn every
            // such install into a non-retryable launch failure. Clearing the path keeps the launch spec honest — nothing downstream can emit a stale draft flag.
            speculative = speculative with
            {
                DraftModelPath = null
            };

            _logger.LogInformation("Speculative mode {Mode} drafts from the main model's own MTP heads; the configured draft model is ignored.",
                speculative.NormalizedMode);
        }

        return speculative;
    }

    /// <summary>
    ///     Refuses, non-retryably, an admission ticket issued for a different runtime variant or a different installed
    ///     model file than the one about to launch.
    /// </summary>
    private async Task EnsureAdmissionStillMatchesAsync(ProcessKey key,
        GpuVariant selectedVariant,
        ProcessLaunchAdmission admission,
        string modelFilePath,
        CancellationToken ct)
    {
        if (selectedVariant != admission.Variant)
        {
            throw NonRetryable("The admitted local model launch no longer matches the selected runtime.");
        }

        var facts = await _modelStore.ResolveModelFootprintFactsAsync(key.ModelName, ct).ConfigureAwait(false);
        var contentIdentity = facts?.ContentIdentity ?? $"{key.ModelName}:{facts?.FileSizeBytes ?? TryGetFileSizeBytes(modelFilePath)}";
        if (!string.Equals(contentIdentity, admission.Allocation.ContentIdentity, StringComparison.Ordinal))
        {
            throw NonRetryable("The admitted local model launch no longer matches the installed model.");
        }
    }

    /// <summary>
    ///     Builds one candidate's launch spec: the composed arguments, the operator's extra flags, the diagnostic
    ///     metrics and verbosity fill-ins, and the startup-output sink.
    /// </summary>
    private static LlamaServerLaunchSpec ComposeAttemptSpec(ProcessKey key,
        SpawnLaunchInputs inputs,
        LlamaServerLaunchCandidate candidate,
        int port,
        bool ensureMetrics,
        Action<string>? startupCapture,
        Action<string>? fitParamsCapture,
        LlamaServerBenchmarkLaunchPolicy? benchmarkPolicy,
        LlamaServerBoundedStartupCapture? automaticCapture,
        LlamaServerLayerPlacementSniffer? placementSniffer,
        LlamaServerDiagnosticVerbosityWindow servingWindow)
    {
        var variant = inputs.Variant;
        var spec = LlamaServerLaunchArgumentComposer.BuildLaunchSpec(key, inputs.Binary.ServerExecutablePath, inputs.ModelFilePath, port, variant, candidate.Resolved,
            inputs.LaunchTuning.ChatCacheReuse,
            inputs.Speculative,
            candidate.Plan,
            inputs.LaunchTuning.ChatCacheRamMiB,
            inputs.ProjectorFilePath,
            inputs.AdapterFilePath,
            // The id clients route by, so a relayed response names the model rather than its absolute host path. Same capability gate as the
            // transient launcher; a runtime without --alias keeps serving under the path.
            inputs.CapabilityManifest.SupportsOption(LlamaServerManagedFlags.Alias) ? key.ModelName : null,
            inputs.EmbeddingPooling);

        // Benchmark spawns need /metrics on ANY variant. Both GPU modes emit it themselves, so this now only
        // fills in the CPU case — and guards against a future spec shape that omits it.
        if (ensureMetrics && !spec.Arguments.Contains("--metrics", StringComparer.Ordinal))
        {
            spec = spec with
            {
                Arguments = [.. spec.Arguments, "--metrics"]
            };
        }

        // Raise log verbosity just enough to make llama.cpp print how many layers actually landed on the GPU. EVERY GPU spawn pays this, deliberately; the
        // explore path is skipped (already at maximum) and a benchmark spawn is the exception among profiling spawns. Why: wiki 03, "Spawn attempt sequencing…".
        if ((fitParamsCapture is null || benchmarkPolicy is not null)
            && placementSniffer is not null
            && variant != GpuVariant.Cpu
            && !LlamaServerLaunchArgumentComposer.HasVerbosityArgument(spec.Arguments))
        {
            spec = spec with
            {
                Arguments = [.. spec.Arguments, "-lv", PlacementProbeLogVerbosity]
            };
        }

        // Operator profiling spawns capture both pipes; the normal path leaves the sink null (spec unchanged).
        if (startupCapture is not null || automaticCapture is not null || placementSniffer is not null)
        {
            // The sink is wired for the process's LIFETIME, but the two automatic buffers behind it are startup-only and detach at readiness; the operator
            // profiling sink is NOT detached, since that output was explicitly requested. On why, see wiki 03, section Spawn attempt sequencing, under startup capture.
            var isServing = servingWindow.IsServing;
            spec = spec with
            {
                StartupCapture = line =>
                {
                    startupCapture?.Invoke(line);
                    if (isServing())
                    {
                        return;
                    }

                    automaticCapture?.Add(line);
                    placementSniffer?.Add(line);
                }
            };
        }

        if (fitParamsCapture is not null
            && candidate.Resolved.ExploreMode
            && variant != GpuVariant.Cpu
            && !spec.Arguments.Contains("-v", StringComparer.Ordinal)
            && !spec.Arguments.Contains("--verbose", StringComparer.Ordinal))
        {
            // The fit helper (observed on b9692) leaves the layer count at its automatic sentinel when the initial placement already fits. Verbose tensor-load
            // output is the authoritative proof that automatic placement offloaded every layer; the fit parser uses it to normalize replay to explicit all-layers.
            spec = spec with
            {
                Arguments = [.. spec.Arguments, "-v"]
            };
        }

        return spec;
    }

    /// <summary>
    ///     Gates a composed spec on the runtime's capability manifest: an incompatible spec fails before launch, and
    ///     omitted optional options are logged.
    /// </summary>
    private LlamaServerCapabilityDecision ApplyCapabilityGate(LlamaServerLaunchSpec spec, LlamaServerCapabilityManifest capabilityManifest, bool ensureMetrics)
    {
        var capabilityDecision = LlamaServerCapabilityGate.Apply(spec, capabilityManifest, ensureMetrics);
        if (!capabilityDecision.IsCompatible)
        {
            throw CapabilityIncompatible(capabilityDecision.SanitizedError!, capabilityDecision.CanTrySafeFallback);
        }

        if (capabilityDecision.OmittedOptions.Count > 0)
        {
            _logger.LogWarning("The selected llama-server runtime lacks optional capabilities {Options}; those launch optimizations were omitted.",
                string.Join(", ", capabilityDecision.OmittedOptions));
        }

        return capabilityDecision;
    }

    /// <summary>Global free VRAM just before an admitted GPU load, or <see langword="null" /> when nothing is admitted or no reading is available.</summary>
    /// <remarks>The GPU-load admission gate is held, so no other load moves the reading between this and the post-readiness one.</remarks>
    private async Task<long?> SampleAdmittedLoadFreeVramOrNullAsync(SpawnLaunchInputs inputs, CancellationToken ct)
    {
        if (_liveMemorySampler is null || inputs.Booking is null || inputs.Variant == GpuVariant.Cpu)
        {
            return null;
        }

        try
        {
            // Fresh: a load finishes inside the sampler's sharing window, so a shared reading would report no take at all.
            var sample = await _liveMemorySampler.SampleFreshAsync(ct).ConfigureAwait(false);
            return sample.Gpus.Count == 0 ? null : sample.Gpus.Sum(static gpu => gpu.AvailableVramBytes);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Detection is report-only: an unreadable sample skips it, never the load.
            _logger.LogDebug(exception, "Sampling global free VRAM around an admitted llama-server load failed; over-booking detection is skipped.");
            return null;
        }
    }

    /// <summary>
    ///     Logs one Warning when an admitted child took more GPU memory across its load than it booked (beyond the minimum reserve), or llama.cpp
    ///     reported a failed fit. Report-only: the child keeps serving.
    /// </summary>
    private async Task WarnIfOverBookedAsync(ProcessKey key,
        SpawnLaunchInputs inputs,
        LlamaServerLaunchCandidate candidate,
        long? freeVramBeforeLoad,
        LlamaServerLayerPlacementSniffer? placementSniffer,
        CancellationToken ct)
    {
        // The booking, not the admitted allocation: a served variant launches under the reservation booked for the selected one.
        if (inputs.Booking is not { } booking)
        {
            return;
        }

        var bookedGpuBytes = booking.Allocation.Footprint.GpuBytes;
        long? observedGpuBytes = null;
        if (freeVramBeforeLoad is { } before && await SampleAdmittedLoadFreeVramOrNullAsync(inputs, ct).ConfigureAwait(false) is { } after)
        {
            observedGpuBytes = before - after;
        }

        var overBooked = observedGpuBytes > bookedGpuBytes + LlamaServerLaunchPolicyOptions.MinimumGpuReserveBytes;
        var fitFailed = placementSniffer?.FitFailed == true;
        if (!overBooked && !fitFailed)
        {
            return;
        }

        const long mib = 1024 * 1024;
        _logger.LogWarning(
            "llama-server for model {ModelName} role {Role} may exceed its admitted GPU booking: booked {BookedMiB} MiB, observed {ObservedMiB} MiB across the load, fit target {FitTargetMiB} MiB, llama.cpp fit failed: {FitFailed}. The model keeps serving.",
            key.ModelName, key.Role, bookedGpuBytes / mib, observedGpuBytes / mib, candidate.Plan?.FitTargetBytes / mib, fitFailed);
    }

    /// <summary>
    ///     Runs the sibling <c>llama-fit-params</c> helper for an explore spawn; <see langword="null" /> when it is
    ///     missing or failed, in which case the live spawn stays auto-fit and no placement profile is drafted.
    /// </summary>
    private async Task<IReadOnlyList<string>?> RunFitParamsAsync(LlamaServerLaunchSpec spec, CancellationToken ct)
    {
        var fitResult = await _fitParamsRunner.RunAsync(spec, ct).ConfigureAwait(false);
        if (fitResult.Status == LlamaFitParamsRunStatus.Succeeded)
        {
            return fitResult.StandardOutput;
        }

        if (fitResult.Status == LlamaFitParamsRunStatus.MissingCapability)
        {
            _logger.LogWarning(
                "The resolved llama.cpp runtime does not expose the sibling llama-fit-params capability; the live explore spawn will remain auto-fit, but no placement profile will be drafted.");
        }
        else
        {
            _logger.LogWarning("llama-fit-params acquisition failed ({Reason}); the live explore spawn will remain auto-fit, but no placement profile will be drafted.",
                fitResult.FailureReason ?? "unknown failure");
        }

        return null;
    }

    /// <summary>
    ///     Post-readiness bookkeeping for a ready child: placement, startup-capture detach, fit output, effective
    ///     context and registration, then, last, the Ready load observation.
    /// </summary>
    /// <remarks>
    ///     Any throw before the final publish leaves the caller's catch paths to tree-kill the child and record the
    ///     failed outcome exactly once.
    /// </remarks>
    private async Task<RunningProcess> RegisterReadyProcessAsync(ProcessKey key,
        SpawnLaunchInputs inputs,
        LlamaServerLaunchCandidate candidate,
        LlamaServerLaunchSpec spec,
        int port,
        IProcessTreeHandle handle,
        TimeSpan readinessDuration,
        LlamaServerLayerPlacementSniffer? placementSniffer,
        LlamaServerDiagnosticVerbosityWindow servingWindow,
        IReadOnlyList<string>? fittedArgsForSuccessfulAttempt,
        Action<string>? fitParamsCapture,
        IReadOnlyList<string> omittedOptions,
        LlamaServerBenchmarkLaunchPolicy? benchmarkPolicy,
        bool profilingOwned,
        bool servedFirstCandidate,
        CancellationToken ct)
    {
        var variant = inputs.Variant;
        var inflight = profilingOwned ? null : _inflightSpawns.GetValueOrDefault(key);
        // Operator args cannot carry --cpu-moe or -ot: both are managed flags.
        var expertsOffloaded = LlamaServerManagedFlags.PinsExpertsToCpu(spec.Arguments);
        var placement = RecordObservedLayerPlacement(key, variant, placementSniffer, expertsOffloaded);

        // Assembled here (the RunningProcess below carries it) but NOT published yet: post-readiness bookkeeping can still throw and tree-kill the child, and
        // the caller latches its readiness flag only after this method returns, so a catch path records the failed outcome exactly once. Why: wiki 03, "Spawn attempt sequencing…".
        var loadObservation = BuildLoadObservation(key,
            variant,
            inputs.CapabilityManifest.Version ?? inputs.Binary.Version,
            inputs.CapabilityManifest.ExecutableSha256,
            readinessDuration,
            LlamaServerReadinessOutcome.Ready,
            placement.Outcome,
            candidate.AttemptKind,
            inputs.Speculative,
            inputs.Admitted,
            servedFirstCandidate);

        // The load window is over and the banner has been read: detach the automatic startup capture
        // (same latch as the StartupCapture wiring in ComposeAttemptSpec). Deliberately after RecordObservedLayerPlacement, and never reached on a spawn that failed to be ready.
        servingWindow.MarkServing();

        // Publish helper output only for the candidate that actually reached readiness. If the optimized
        // production policy failed and the safe plan retried, output from the failed candidate must not be frozen.
        if (fittedArgsForSuccessfulAttempt is not null)
        {
            foreach (var line in fittedArgsForSuccessfulAttempt)
            {
                fitParamsCapture!(line);
            }
        }

        // Read the effective per-slot context the server actually loaded (best-effort) so both app-side
        // budgeters and the UI meter size against the REAL window rather than the requested/advertised one.
        var effectiveContext = await ReadEffectiveContextOrNullAsync(spec.BaseAddress, ct).ConfigureAwait(false);

        // A benchmark spawn — and only a benchmark spawn — records what it actually launched, once the process is genuinely serving. The projection is read
        // back out of the FINAL argv, not recomputed. On why, and why assembly is non-throwing, see wiki 03, section Spawn attempt sequencing, under the benchmark launch receipt.
        var launchReceipt = benchmarkPolicy is null
            ? null
            : await BuildBenchmarkLaunchReceiptAsync(variant,
                inputs.CapabilityManifest.Version ?? inputs.Binary.Version,
                inputs.CapabilityManifest.ExecutableSha256,
                LlamaServerLaunchProjection.FromArgumentsOrNull(spec.Arguments)
                ?? LlamaServerLaunchProjection.From(variant,
                    candidate.Resolved,
                    candidate.Plan,
                    key.Role,
                    inputs.LaunchTuning.ChatCacheReuse,
                    inputs.LaunchTuning.ChatCacheRamMiB,
                    inputs.EmbeddingPooling),
                new LlamaServerLaunchAuxAssets(!string.IsNullOrWhiteSpace(inputs.AdapterFilePath),
                    !string.IsNullOrWhiteSpace(inputs.ProjectorFilePath),
                    !string.IsNullOrWhiteSpace(inputs.Speculative.DraftModelPath)),
                placement,
                effectiveContext,
                benchmarkPolicy,
                handle.ProcessId,
                omittedOptions).ConfigureAwait(false);

        var endpoint = MeasuredEndpoint(key, spec, profilingOwned ? null : inputs.Admitted?.Allocation, placement, placementSniffer, effectiveContext);
        var running = new RunningProcess(handle, endpoint, port, _timeProvider.GetUtcNow())
        {
            EffectiveContextTokens = effectiveContext,
            ExpertsOffloaded = expertsOffloaded,
            SuccessfulLaunchArguments = fitParamsCapture is null ? [] : [.. spec.Arguments],
            LoadObservation = loadObservation,
            LaunchReceipt = launchReceipt,
            EmbeddingPooling = inputs.EmbeddingPooling,
            IsProfilingOwned = profilingOwned,
            AwaitingFirstLease = true,

            // The spawn's in-flight record is still registered here; it carries the mark past a transient caller that cancelled its wait.
            IsTransient = inflight is { IsTransient: true }
        };

        // Profiling neither consults nor clears an operator-eject mark; every other spawn publishes through the veto, before any residency notification.
        if (profilingOwned)
        {
            _processes[key] = running;
        }
        else
        {
            PublishOrVeto(key, running, inflight);
        }

        _residencyNotifier.NotifyChanged();
        _ = ResidencyExitNotification.TickOnExitAsync(handle.WaitForExitAsync(Timeout.InfiniteTimeSpan, _shutdownCts.Token),
            _residencyNotifier,
            _logger,
            "llama-server");

        if (candidate.AttemptKind == LlamaServerLoadAttemptKind.SafeRetry)
        {
            await RecordSafeRetryVerdictWithinBudgetAsync(key, variant, candidate, ct).ConfigureAwait(false);
        }

        // Every post-readiness step survived, so this spawn really did produce a serving process: raise the Ready observation now.
        PublishLoadObservation(loadObservation);
        return running;
    }

    /// <summary>
    ///     The safe config reached readiness where the optimized (KV-quant + flash-attention) one could not, so the
    ///     optimized config is the culprit for THIS backend; records it, keyed on the node's CURRENT KV selection.
    /// </summary>
    /// <remarks>
    ///     Runs after the <c>_processes</c> registration (or a vetoed publication's teardown), safe because the policy absorbs a verdict it
    ///     cannot persist (see <see cref="ILlamaServerLaunchPolicy" />). On why, see wiki 03, section Spawn attempt
    ///     sequencing, under the safe-retry verdict.
    /// </remarks>
    private async Task RecordSafeRetryVerdictAsync(ProcessKey key, GpuVariant variant, LlamaServerLaunchCandidate candidate, CancellationToken ct)
    {
        if (candidate.Plan is { CpuMoe: true })
        {
            // An expert-offload spawn is the most VRAM-marginal launch on the host, so a one-shot success without KV quantization proves nothing about KV
            // (placement or transient pressure could have failed the primary), and recording it would disable the optimized config for EVERY model here.
            _logger.LogInformation("Safe-retry readiness for expert-offload model {ModelName} role {Role} is inconclusive about the optimized KV config; nothing recorded for backend {Variant}.",
                key.ModelName,
                key.Role,
                variant);
        }
        else if (candidate.Plan is { } safeRetryPlan)
        {
            // The endpoint is already reachable, so throwing here would tree-kill a process another caller holds.
            await _launchPolicy.RecordOptimizedConfigFailedAsync(variant, safeRetryPlan.KvCacheType, ct).ConfigureAwait(false);
        }
        else
        {
            // Unreachable today: every SafeRetry candidate is built from a plan. An empty key would be
            // unmatchable by every read, silently discarding the verdict, so say so instead.
            _logger.LogWarning("Safe-retry readiness for model {ModelName} role {Role} carried no launch plan; the optimized-config failure was not recorded.",
                key.ModelName,
                key.Role);
        }
    }

    /// <summary>
    ///     Records a safe retry's verdict within <see cref="VetoedSafeRetryVerdictBudget" />, so a slow or failing store
    ///     never holds the waiters, replaces a veto or fails a published process.
    /// </summary>
    private async Task RecordSafeRetryVerdictWithinBudgetAsync(ProcessKey key, GpuVariant variant, LlamaServerLaunchCandidate candidate, CancellationToken ct)
    {
        // On its own task, so a store that blocks synchronously before its first await is bounded too; an abandoned write finishes or fails on its own.
        var verdict = Task.Run(() => RecordSafeRetryVerdictAsync(key, variant, candidate, ct), CancellationToken.None);
        _ = verdict.ContinueWith(static faulted => _ = faulted.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        try
        {
            await verdict.WaitAsync(VetoedSafeRetryVerdictBudget, _timeProvider, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "The safe-retry verdict for model {ModelName} role {Role} was not recorded: the supervisor is shutting down.",
                key.ModelName, key.Role);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The safe-retry verdict for model {ModelName} role {Role} was not recorded for backend {Variant}.",
                key.ModelName, key.Role, variant);
        }
    }

    /// <summary>Tree-kills and disposes a failed attempt's child, if it started, and frees its reserved port.</summary>
    private async Task TearDownFailedAttemptAsync(IProcessTreeHandle? handle, int port)
    {
        handle?.TreeKill();
        handle?.Dispose();
        await _reaper.ReleaseReservedPortAsync(port).ConfigureAwait(false);
    }

    /// <summary>
    ///     Tears down an attempt whose publication was vetoed, each step on its own, so a failing step never skips the rest
    ///     or replaces the refusal with a retryable start failure.
    /// </summary>
    /// <remarks>
    ///     The kill counts only once the child is seen to exit within <see cref="VetoedKillExitWait" />: a kill can throw,
    ///     or return while the child lives. Until then the reaper holds the handle and its port, so the child still counts
    ///     against the cap, and every reap retries the kill.
    /// </remarks>
    private async Task TearDownRefusedAttemptAsync(ProcessKey key, IProcessTreeHandle? handle, int port)
    {
        if (handle is not null && !await KillAndConfirmExitAsync(key, handle).ConfigureAwait(false))
        {
            _logger.LogWarning("The vetoed llama-server for model {ModelName} role {Role} (pid {ProcessId}) did not exit after its kill; it keeps its slot until it does.",
                key.ModelName, key.Role, handle.ProcessId);
            await _reaper.HoldUntilExitedAsync(key, handle, port).ConfigureAwait(false);
        }
        else
        {
            try
            {
                handle?.Dispose();
            }
            catch (Exception ex)
            {
                LogRefusedTeardownFailure(ex, key, "dispose");
            }

            try
            {
                await _reaper.ReleaseReservedPortAsync(port).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogRefusedTeardownFailure(ex, key, "port release");
            }
        }

        try
        {
            _layerPlacementReport.Remove(key.Role, key.ModelName);
        }
        catch (Exception ex)
        {
            LogRefusedTeardownFailure(ex, key, "layer placement removal");
        }
    }

    /// <summary>Kills <paramref name="handle" /> and reports whether its exit was seen; a throwing kill or exit wait reads as not seen.</summary>
    private async Task<bool> KillAndConfirmExitAsync(ProcessKey key, IProcessTreeHandle handle)
    {
        try
        {
            handle.TreeKill();
        }
        catch (Exception ex)
        {
            LogRefusedTeardownFailure(ex, key, "kill");
        }

        try
        {
            return handle.HasExited || await handle.WaitForExitAsync(VetoedKillExitWait, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogRefusedTeardownFailure(ex, key, "exit wait");
            return false;
        }
    }

    private void LogRefusedTeardownFailure(Exception ex, ProcessKey key, string step)
    {
        _logger.LogWarning(ex, "Tearing down the vetoed llama-server load for model {ModelName} role {Role} failed at the {Step} step; the refusal still stands.",
            key.ModelName, key.Role, step);
    }

    /// <summary>
    ///     Throws a RETRYABLE error when another process took the probed port before the child bound it, so the restart
    ///     loop re-allocates and the probe skips that port.
    /// </summary>
    private void ThrowIfPortWasTaken(ProcessKey key, int port, LlamaServerBoundedStartupCapture? automaticCapture, Exception failure)
    {
        // The probe-then-bind race is neither the model's fault nor the optimized config's.
        if (automaticCapture is not null && automaticCapture.Snapshot().Any(PortBindFailure.IsReportedIn))
        {
            _logger.LogWarning("llama-server for model {ModelName} role {Role} could not bind port {Port}, which another process took; retrying on another port.",
                key.ModelName, key.Role, port);
            throw new LlamaRuntimeException("The local model runtime could not bind its local port because another process took it.", failure);
        }
    }

    /// <summary>
    ///     Whether a failed OPTIMIZED attempt falls back ONCE to the remaining safe (KV/FA off) candidate.
    /// </summary>
    /// <remarks>
    ///     A capability rejection falls back only when the gate said a safe candidate can satisfy it. Other failures,
    ///     including non-retryable ones from the optimized child exiting during load, keep the paid-for one-shot safe
    ///     fallback. The safe attempt itself, or a spawn with no fallback candidate, never falls back.
    /// </remarks>
    private bool ShouldRetryWithSafeCandidate(Exception failure, ProcessKey key, GpuVariant variant, bool canFallBack)
    {
        if (!canFallBack)
        {
            return false;
        }

        if (failure.Data.Contains(CapabilityIncompatibleMarker))
        {
            if (!failure.Data.Contains(CapabilitySafeFallbackMarker))
            {
                return false;
            }

            _logger.LogWarning("The selected llama-server runtime does not support the optimized KV-cache/Flash Attention vector for model {ModelName} role {Role}; using the explicit safe candidate.",
                key.ModelName,
                key.Role);
            return true;
        }

        _logger.LogWarning(failure,
            "llama-server optimized launch (KV-cache quant + flash attention) failed for model {ModelName} role {Role} on backend {Variant}; retrying once with the safe config.",
            key.ModelName, key.Role, variant);
        return true;
    }

    /// <summary>
    ///     After a classified startup OOM, appends a candidate at the next lower context tier and returns the plan set
    ///     carrying it; <see langword="null" /> when the failure was no OOM or no tier is left.
    /// </summary>
    private async Task<LlamaServerLaunchPlanSet?> DownTierAfterOutOfMemoryOrNullAsync(ProcessKey key,
        GpuVariant variant,
        LlamaServerLaunchCandidate candidate,
        LlamaServerBoundedStartupCapture? automaticCapture,
        LlamaServerLaunchPlanSet planSet,
        ProcessContextAllocation? admittedAllocation,
        CancellationToken ct)
    {
        if (automaticCapture is null
            || LlamaStartupFailureClassifier.Classify(automaticCapture.Snapshot()) != LlamaStartupFailureKind.OutOfMemory
            || planSet.Allocation is null
            || !_allocationResolver.TryDownTierAfterOutOfMemory(planSet.Allocation, out var downTiered))
        {
            return null;
        }

        // The retry plan is built here rather than by the candidate builder, so the booking guard runs here too.
        if (admittedAllocation is not null && !LlamaServerAdmittedBooking.Fits(downTiered, admittedAllocation))
        {
            throw NonRetryable("The local model's out-of-memory retry would exceed the memory its admission booked; the launch was refused.");
        }

        var downTieredSet = planSet with
        {
            Allocation = downTiered
        };
        var downTierPlan = await _launchPolicy.ResolveAsync(key.Role, variant, candidate.Resolved, downTiered, ct).ConfigureAwait(false);
        planSet.Candidates.Add(candidate with
        {
            // A smaller window succeeding says nothing about the backend's support for quantized KV.
            AttemptKind = LlamaServerLoadAttemptKind.Primary,
            Plan = candidate.Plan is { UseKvCacheQuantization: false }
                ? downTierPlan.WithoutKvCacheQuantization()
                : downTierPlan
        });
        _logger.LogWarning("llama-server automatic context allocation encountered a classified startup OOM; retrying at context tier {ContextTokens} with {ChatSlots} chat slot(s).",
            downTiered.ProcessContextTokens, downTiered.ChatSlots);
        return downTieredSet;
    }

    private Task<LlamaServerLaunchPlanSet> BuildLaunchPlanCandidatesAsync(ProcessKey key,
        GpuVariant variant,
        ResolvedLaunchArguments resolved,
        bool applyLaunchPolicy,
        ProcessContextAllocation? admittedAllocation,
        ProcessLaunchAdmission? booking,
        CancellationToken ct)
    {
        var builder = new LlamaServerLaunchCandidateBuilder(_allocationResolver, _launchPolicy);
        return builder.BuildAsync(key, variant, resolved, applyLaunchPolicy, admittedAllocation, booking, NonRetryable, ct);
    }

    /// <summary>
    ///     Publishes a sniffed layer-placement observation once the process is genuinely serving.
    /// </summary>
    /// <remarks>
    ///     Recording only after readiness keeps a candidate that printed a banner and then failed to start out of the
    ///     operator-facing report. A partial or zero offload is logged as a warning: the model serves, but a share of
    ///     its layers — or all of them — run from system RAM. The raw counts travel with the returned placement, so a
    ///     reader sees 38/49 rather than only "partial".
    /// </remarks>
    private LlamaServerLaunchPlacement RecordObservedLayerPlacement(ProcessKey key,
        GpuVariant variant,
        LlamaServerLayerPlacementSniffer? sniffer,
        bool expertsOffloaded)
    {
        if (sniffer is null || !sniffer.TryGetObservation(out var offloaded, out var total))
        {
            return new LlamaServerLaunchPlacement(variant == GpuVariant.Cpu ? LlamaServerPlacementOutcome.Cpu : LlamaServerPlacementOutcome.Unknown,
                OffloadedLayers: null,
                TotalLayers: null);
        }

        _layerPlacementReport.Record(key.Role, variant, key.ModelName, offloaded, total, expertsOffloaded);

        // 0/N is its own outcome, not the extreme end of a partial offload: a GPU build serving entirely from system RAM
        // is a different fact about a measurement than one that placed most of its layers.
        if (offloaded <= 0)
        {
            _logger.LogWarning("llama-server placed NONE of model {ModelName} role {Role}'s {Total} layers on the GPU; the whole model runs from system RAM, which is substantially slower.",
                key.ModelName, key.Role, total);
            return new LlamaServerLaunchPlacement(LlamaServerPlacementOutcome.None, offloaded, total);
        }

        if (offloaded < total)
        {
            _logger.LogWarning("llama-server placed {Offloaded}/{Total} of model {ModelName} role {Role} layers on the GPU; the remainder runs from system RAM, which is substantially slower.",
                offloaded, total, key.ModelName, key.Role);
            return new LlamaServerLaunchPlacement(LlamaServerPlacementOutcome.Partial, offloaded, total);
        }

        if (expertsOffloaded)
        {
            // llama.cpp counts a layer as offloaded even when --cpu-moe left its expert tensors in RAM, so "all layers" alone would read as fully on the GPU.
            _logger.LogWarning("llama-server placed all {Total} layers of model {ModelName} role {Role} on the GPU but kept its expert weights in system RAM, which is substantially slower.",
                total, key.ModelName, key.Role);
        }
        else
        {
            _logger.LogInformation("llama-server placed all {Total} layers of model {ModelName} role {Role} on the GPU.",
                total, key.ModelName, key.Role);
        }

        return new LlamaServerLaunchPlacement(LlamaServerPlacementOutcome.Full, offloaded, total);
    }

    /// <summary>
    ///     Assembles the benchmark launch receipt, non-throwing by construction.
    /// </summary>
    /// <remarks>
    ///     The only fact that can fail to be read is the running image digest, and
    ///     <see cref="ComputeRunningImageSha256OrNullAsync" /> reports that failure as <see langword="null" /> rather than
    ///     as an exception, so a receipt never costs a run its measurement.
    /// </remarks>
    internal static async Task<LlamaServerLaunchReceipt> BuildBenchmarkLaunchReceiptAsync(GpuVariant variant,
        string? executableVersion,
        string? manifestSha256,
        LlamaServerLaunchProjection launchProjection,
        LlamaServerLaunchAuxAssets auxAssets,
        LlamaServerLaunchPlacement placement,
        int? effectiveContextTokens,
        LlamaServerBenchmarkLaunchPolicy benchmarkLaunchPolicy,
        int processId,
        IReadOnlyList<string>? omittedOptions = null)
    {
        return new LlamaServerLaunchReceipt
        {
            ReceiptVersion = LlamaServerLaunchReceipt.CurrentVersion,
            Variant = variant,
            Os = DescribeOperatingSystem(),
            ExecutableVersion = executableVersion,
            ExecutableSha256 = await ComputeRunningImageSha256OrNullAsync(processId).ConfigureAwait(false),
            ManifestSha256 = manifestSha256,
            LaunchProjection = launchProjection,
            AuxAssets = auxAssets,
            Placement = placement,
            EffectiveContextTokens = effectiveContextTokens,
            BenchmarkLaunchPolicy = benchmarkLaunchPolicy,
            OmittedOptions = omittedOptions ?? []
        };
    }

    /// <summary>
    ///     Hashes the image the LIVE process is running, not the executable path the launch resolved.
    /// </summary>
    /// <remarks>
    ///     The two disagree exactly when it matters, because a runtime can be replaced on disk between launch and
    ///     readiness. Returns <see langword="null" /> whenever the running image cannot be read: an unreadable digest is
    ///     a fact worth recording as absent, never a reason to fail a benchmark.
    /// </remarks>
    internal static async Task<string?> ComputeRunningImageSha256OrNullAsync(int processId)
    {
        if (processId <= 0)
        {
            return null;
        }

        try
        {
            string? imagePath;
            if (OperatingSystem.IsLinux())
            {
                // /proc/<pid>/exe resolves through the kernel to the mapped image even when the file was replaced or
                // unlinked after launch, which is the whole point of reading it instead of the resolved path.
                imagePath = $"/proc/{processId.ToString(CultureInfo.InvariantCulture)}/exe";
            }
            else
            {
                using var process = Process.GetProcessById(processId);
                imagePath = process.MainModule?.FileName;
            }

            if (string.IsNullOrWhiteSpace(imagePath))
            {
                return null;
            }

            // CancellationToken.None: a bounded local-file hash the caller cannot usefully abandon, and cancelling it would turn recorded evidence into a
            // failure. Matches BenchmarkFidelityExecutor.HashFileOrNullAsync, and means the catch below never absorbs a cancellation it did not ask for.
            return await FileSha256.ComputeAsync(imagePath, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // swallowed: the hash is optional evidence; a gone process, a denied module read or an unreadable image records none.
            return null;
        }
    }

    /// <summary>The host OS as a stable, bounded token — enough to tell a Metal host from a CUDA one, and nothing more.</summary>
    private static string DescribeOperatingSystem()
    {
        if (OperatingSystem.IsWindows())
        {
            return "windows";
        }

        if (OperatingSystem.IsMacOS())
        {
            return "macos";
        }

        return OperatingSystem.IsLinux() ? "linux" : "unknown";
    }

    private LlamaServerLoadObservation RecordLoadTelemetry(ProcessKey key,
        GpuVariant variant,
        string runtimeVersion,
        string? runtimeSha256,
        TimeSpan readinessDuration,
        LlamaServerReadinessOutcome outcome,
        LlamaServerPlacementOutcome placement,
        LlamaServerLoadAttemptKind attemptKind,
        SpeculativeDecodingSettings speculative,
        ProcessLaunchAdmission? admitted)
    {
        var observation = BuildLoadObservation(key, variant, runtimeVersion, runtimeSha256, readinessDuration, outcome, placement, attemptKind, speculative, admitted);
        PublishLoadObservation(observation);
        return observation;
    }

    /// <summary>
    ///     Assembles the observation without raising it, so the Ready path can fill <c>RunningProcess.LoadObservation</c>
    ///     while the PUBLISH waits for the post-readiness bookkeeping — a Ready load must never be announced for a
    ///     process that then gets killed.
    /// </summary>
    private static LlamaServerLoadObservation BuildLoadObservation(ProcessKey key,
        GpuVariant variant,
        string runtimeVersion,
        string? runtimeSha256,
        TimeSpan readinessDuration,
        LlamaServerReadinessOutcome outcome,
        LlamaServerPlacementOutcome placement,
        LlamaServerLoadAttemptKind attemptKind,
        SpeculativeDecodingSettings speculative,
        ProcessLaunchAdmission? admitted,
        bool servedFirstCandidate = false)
    {
        var speculativeModeClass = key.Role == ModelRole.Chat
            ? speculative.ModeClass ?? SpeculativeModeClass.Disabled
            : SpeculativeModeClass.Disabled;

        // Both byte figures are whatever the admission ALREADY knew: the free-VRAM reading the capacity gate took under its decision gate, and the GPU bytes it
        // reserved. Nothing is probed here (no second device query, and a post-load figure answers a different question); an unadmitted spawn reports neither.
        var observation = new LlamaServerLoadObservation
        {
            Role = key.Role,
            Variant = variant,
            RuntimeVersion = runtimeVersion,
            RuntimeSha256 = runtimeSha256,
            ReadinessDurationMs = Math.Max(0d, readinessDuration.TotalMilliseconds),
            Outcome = outcome,
            Placement = placement,
            AttemptKind = attemptKind,
            SpeculativeModeClass = speculativeModeClass,
            ModelName = key.ModelName,
            GlobalFreeVramBytesAtLoad = admitted?.GlobalFreeVramBytesAtAdmission,
            AdmittedVramBytes = admitted?.Allocation.Footprint.GpuBytes,
            ServedFirstCandidate = servedFirstCandidate
        };
        return observation;
    }

    private void PublishLoadObservation(LlamaServerLoadObservation observation)
    {
        try
        {
            _loadTelemetry.RecordLoad(observation);
        }
        catch (Exception exception)
        {
            // Telemetry is report-only. A broken exporter must never change launch/fallback/admission behavior.
            _logger.LogDebug(exception, "llama-server load telemetry observer failed.");
        }
    }

    /// <summary>Best-effort read of the running server's effective context window from /props; null when unavailable.</summary>
    private async Task<int?> ReadEffectiveContextOrNullAsync(Uri baseAddress, CancellationToken ct)
    {
        try
        {
            return await _healthProbe.ReadEffectiveContextTokensOrNullAsync(baseAddress, ct).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // Never let a /props hiccup discard a model that reached readiness; effective context simply stays unknown.
            _logger.LogDebug(exception, "Reading the effective context window from /props failed; effective context is unknown.");
            return null;
        }
    }

    /// <summary>
    ///     Waits for a freshly launched process to pass its readiness probe, racing that wait against the process
    ///     exiting.
    /// </summary>
    /// <remarks>
    ///     A child that dies during load (an incompatible model, or a context that will not fit in the available
    ///     memory) is detected the instant it exits and surfaced as a NON-RETRYABLE failure, instead of polling
    ///     <c>/health</c> against a dead endpoint for the full readiness budget and then retrying: a crash-on-load is
    ///     deterministic, so retrying it only multiplies the stall by <c>MaxRestartAttempts</c>.
    /// </remarks>
    private async Task WaitForReadyOrExitAsync(IProcessTreeHandle handle, Uri baseAddress, TimeSpan readinessTimeout, CancellationToken ct)
    {
        var outcome = await ProcessReadinessRace.RunAsync(handle,
                                                    token => _healthProbe.WaitForReadyAsync(baseAddress, readinessTimeout, token),
                                                    _timeProvider,
                                                    ct)
                                                .ConfigureAwait(false);

        if (outcome == ProcessReadinessOutcome.Exited)
        {
            // The child exited before it ever became ready: a deterministic load failure. Surface a sanitized,
            // non-retryable error (no file paths) so the caller fails fast.
            throw NonRetryable("The local model runtime exited while loading the model. The model may be incompatible with this runtime or too large for the available memory.");
        }

        // A genuine timeout (process still alive but slow) stays a retryable "did not become ready in time".
        if (outcome == ProcessReadinessOutcome.TimedOut)
        {
            _logger.LogWarning("llama-server (pid {ProcessId}) did not become ready within {TimeoutSeconds:F0}s.",
                handle.ProcessId, readinessTimeout.TotalSeconds);
            throw ReadinessTimedOut("The local model runtime did not become ready in time.");
        }
    }

    /// <summary>
    ///     What a spawn resolved before the admission gate and every launch attempt reads.
    /// </summary>
    /// <remarks>
    ///     <c>Admitted</c> is the ticket only when its variant is the one served; <c>Booking</c> is the ticket for any variant, the reservation
    ///     every launched allocation must fit.
    /// </remarks>
    private readonly record struct SpawnLaunchInputs(
        string ModelFilePath,
        string? EmbeddingPooling,
        string? AdapterFilePath,
        string? ProjectorFilePath,
        TimeSpan ReadinessTimeout,
        LlamaServerChatLaunchTuning LaunchTuning,
        SpeculativeDecodingSettings Speculative,
        GpuVariant Variant,
        LlamaBinary Binary,
        LlamaServerCapabilityManifest CapabilityManifest,
        ProcessLaunchAdmission? Admitted,
        ProcessLaunchAdmission? Booking,
        ResolvedLaunchArguments Resolved);
}
