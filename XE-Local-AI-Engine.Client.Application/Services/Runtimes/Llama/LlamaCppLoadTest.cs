namespace XE_Local_AI_Engine.Client.Services.Runtimes.Llama;

using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using XE_Local_AI_Engine.Client.Services.Chat;
using XE_Local_AI_Engine.Client.Services.Inference;
using XE_Local_AI_Engine.Client.Services.Inference.Implementation;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Providers.LlamaServer.Options;

/// <summary>
///     The llama.cpp load test behind the verified badge (operator button only; the model stays usable whatever happens):
///     one exclusive spawn of the launch normal serving would use, a role probe, and a pass stored under that launch's key.
/// </summary>
/// <remarks>
///     The key, the spawn and the readiness check derive from one <see cref="LlamaLaunchSnapshot" />. A pass is stored only
///     when the snapshot's first launch candidate reached readiness on the expected binary with an argv matching it, and neither
///     the key nor the launch stamp changed by the end of the probe. The badge then compares only the stamp
///     (<see cref="IsPassCurrentAsync" />).
/// </remarks>
public sealed class LlamaCppLoadTest : IDisposable
{
    internal const string InUse = "The model is in use. Verify again when it is idle.";

    internal const string LaunchChanged = "The launch changed during verification. Verify again.";

    internal const string LaunchBusy = "Another model launch was in progress. Verify again in a moment.";

    internal const string FallbackLaunch =
        "This model became ready only through a fallback launch; the badge was not granted. Normal use is unaffected.";

    internal const string NotPrepared = "The model's launch could not be prepared. Check that the model and the llama.cpp runtime are installed.";

    internal const string NotEnoughVram = "Not enough free VRAM to verify the tuned launch. Free memory and verify again.";

    internal const string RuntimeNotInstalled = "The llama.cpp runtime is not installed. Install it, then verify again.";

    internal const string Unexpected = "The verification stopped on an unexpected error; the node log has the details. Normal use is unaffected.";

    /// <summary>The probe's named client: no resilience pipeline, so a slow generation is neither cut at seconds nor re-sent.</summary>
    internal const string HttpClientName = "LlamaCppLoadTest";

    private const int ExploreFingerprintContextTokens = 4096;

    private const string ToolName = "get_weather";

    private const string ThinkingPrompt = "What is 37 multiplied by 43? Think it through step by step, then give the number.";

    private readonly ILaunchPolicyFingerprintProvider _fingerprints;
    private readonly LaunchPolicyFileHashCache _fileHashes;
    private readonly IHttpClientFactory _httpClients;
    private readonly IInstalledRuntimeStore _installedRuntime;
    private readonly ConcurrentDictionary<string, bool> _inFlight = new(StringComparer.Ordinal);
    private readonly ILlamaServerLaunchPolicy _launchPolicy;
    private readonly IActiveSourceBuildSignal _activeVariantSignal;
    private readonly ILlamaCppBinaryManager _binaryManager;
    private readonly IGpuVariantSelector _variantSelector;
    private readonly LlamaCppLaunchOptions _launchOptions;
    private readonly ILogger<LlamaCppLoadTest> _logger;
    private readonly IGgufModelStore _modelStore;
    private readonly IGgufModelRegistry _registry;
    private readonly ILlamaServerNativeClient _nativeClient;
    private readonly LlamaServerRuntimeOverrideOptions _overrideOptions;
    private readonly LlamaServerLaunchPolicyOptions _policyOptions;
    private readonly IInferenceProfileResolver _profileResolver;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly LlamaVerificationStore _store;
    private readonly ILlamaServerProcessSupervisor _supervisor;
    private readonly LlamaServerSupervisorOptions _supervisorOptions;
    private readonly TimeProvider _time;

    public LlamaCppLoadTest(ILlamaServerProcessSupervisor supervisor,
        IGpuVariantSelector variantSelector,
        ILlamaCppBinaryManager binaryManager,
        IInferenceProfileResolver profileResolver,
        ILlamaServerLaunchPolicy launchPolicy,
        LlamaServerLaunchPolicyOptions policyOptions,
        LlamaServerSupervisorOptions supervisorOptions,
        LlamaServerRuntimeOverrideOptions overrideOptions,
        IActiveSourceBuildSignal activeVariantSignal,
        IInstalledRuntimeStore installedRuntime,
        ILaunchPolicyFingerprintProvider fingerprints,
        LaunchPolicyFileHashCache fileHashes,
        IGgufModelStore modelStore,
        IGgufModelRegistry registry,
        ILlamaServerNativeClient nativeClient,
        IHttpClientFactory httpClients,
        LlamaVerificationStore store,
        LlamaCppLaunchOptions launchOptions,
        TimeProvider time,
        ILogger<LlamaCppLoadTest> logger)
    {
        ArgumentNullException.ThrowIfNull(supervisor);
        ArgumentNullException.ThrowIfNull(variantSelector);
        ArgumentNullException.ThrowIfNull(binaryManager);
        ArgumentNullException.ThrowIfNull(profileResolver);
        ArgumentNullException.ThrowIfNull(launchPolicy);
        ArgumentNullException.ThrowIfNull(policyOptions);
        ArgumentNullException.ThrowIfNull(supervisorOptions);
        ArgumentNullException.ThrowIfNull(overrideOptions);
        ArgumentNullException.ThrowIfNull(activeVariantSignal);
        ArgumentNullException.ThrowIfNull(installedRuntime);
        ArgumentNullException.ThrowIfNull(fingerprints);
        ArgumentNullException.ThrowIfNull(fileHashes);
        ArgumentNullException.ThrowIfNull(modelStore);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(nativeClient);
        ArgumentNullException.ThrowIfNull(httpClients);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(launchOptions);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        _supervisor = supervisor;
        _variantSelector = variantSelector;
        _binaryManager = binaryManager;
        _profileResolver = profileResolver;
        _launchPolicy = launchPolicy;
        _policyOptions = policyOptions;
        _supervisorOptions = supervisorOptions;
        _overrideOptions = overrideOptions;
        _activeVariantSignal = activeVariantSignal;
        _installedRuntime = installedRuntime;
        _fingerprints = fingerprints;
        _fileHashes = fileHashes;
        _modelStore = modelStore;
        _registry = registry;
        _nativeClient = nativeClient;
        _httpClients = httpClients;
        _store = store;
        _launchOptions = launchOptions;
        _time = time;
        _logger = logger;
    }

    /// <summary>How long one probe request may take; a test seam.</summary>
    internal TimeSpan RequestTimeout { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>The artifact keys whose load test is running.</summary>
    public IReadOnlyCollection<string> Verifying => [.. _inFlight.Keys];

    public void Dispose()
    {
        _shutdown.Cancel();
        _shutdown.Dispose();
    }

    /// <summary>The badge read: <paramref name="entry" />'s pass holds while a fresh launch stamp equals the one Verify stored with it.</summary>
    /// <remarks>
    ///     Never resolves, probes or hashes, so a list of badges never waits on Verify-time work; a stamp that cannot be read is no
    ///     pass, and neither is a row short of anything a production pass stores.
    /// </remarks>
    public async Task<bool> IsPassCurrentAsync(LlamaVerificationStore.Entry entry, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry is not { Key: { } key, VerifiedAtUtc: not null, Variant: { } variant, ExecutablePath: { } executablePath, LaunchStamp: { } stored }
            || string.IsNullOrWhiteSpace(key)
            || string.IsNullOrWhiteSpace(executablePath)
            || string.IsNullOrWhiteSpace(stored)
            || !IsSha256Hex(entry.LaunchProjectionIdentity)
            || !IsSha256Hex(entry.ExecutableSha256))
        {
            return false;
        }

        try
        {
            return string.Equals(await LaunchStampAsync(entry.ArtifactKey, entry.Role, variant, executablePath, key, ct), stored, StringComparison.Ordinal);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return false;
        }
    }

    private static bool IsSha256Hex(string? digest) =>
        digest is { Length: 64 } && digest.All(char.IsAsciiHexDigit);

    /// <summary>Names a listing's one executable selection per variant.</summary>
    private readonly record struct SelectedExecutableRead(GpuVariant Variant);

    /// <summary>
    ///     The launch stamp: one hash over every mutable input of the launch Verify certified, and the key it certified, so a changed
    ///     input clears the badge without recomputing the key.
    /// </summary>
    /// <remarks>
    ///     Side-effect free: per listing one non-repairing manifest read, one runtime record read and one executable selection per
    ///     variant (afresh outside a listing, as Verify reads them), file stats, stored rows; no probe, runtime lookup, hash,
    ///     repair or demotion. Free-VRAM pressure is no input. shortcut: no vendor probe, so a GPU vendor change across a restart
    ///     keeps the badge, as does a frozen profile's hardware drift until serving demotes it; upgrade when the selector exposes
    ///     its cached choice.
    /// </remarks>
    private async Task<string> LaunchStampAsync(string artifactKey, ModelRole role, GpuVariant variant, string executablePath, string key, CancellationToken ct)
    {
        // Throws (Verify fails, a read is no pass) without the model's row, a file the launch loads, or a selection the filesystem tells.
        var registry = await GgufInstalledListingScope.ShareAsync(_registry, _registry.ReadManifestAsync, ct)
                       ?? throw new InvalidOperationException("The model registry has no readable manifest.");
        var entry = Find(registry, artifactKey) ?? throw new InvalidOperationException("The model registry has no row for the model.");
        var stored = await _launchOptions.ReadStoredInputsAsync(artifactKey, role, variant, ct);
        var runtimeBundle = await RuntimeBundleIdentityCalculator.ComputeAsync(executablePath,
            static (path, _) => Task.FromResult(Convert.ToHexString(BitConverter.GetBytes(File.GetLastWriteTimeUtc(path).Ticks))),
            ct);
        // The external draft GGUF a chat launch loads, resolved as the fingerprint resolves it.
        string? draftModel = null;
        if (role == ModelRole.Chat && _supervisorOptions.Speculative.RequiresExternalDraftModel)
        {
            draftModel = LiveFileIdentity(string.IsNullOrWhiteSpace(_supervisorOptions.SpeculativeDraftModelPath)
                ? Find(registry, _supervisorOptions.SpeculativeDraftModelName)?.LocalPath
                : _supervisorOptions.SpeculativeDraftModelPath);
        }

        // The executable serving would select now (a preferred path that reappeared, a raised runtime floor), from the filesystem only;
        // like the record below, read once per listing and variant.
        var selectedExecutable = await GgufInstalledListingScope.ShareAsync(_binaryManager,
                                     new SelectedExecutableRead(variant),
                                     token => _binaryManager.FindSelectedServerPathAsync(variant, token),
                                     ct)
                                 ?? throw new InvalidOperationException("The executable serving selects cannot be read without the release catalog.");
        // A selection of another file than the one Verify probed (a concurrent ensure served another tag) is not the certified launch.
        if (!string.Equals(selectedExecutable, executablePath, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Serving selects another executable than the one the load test probed.");
        }

        string?[] members =
        [
            "llama-launch-stamp-v3",
            key,
            variant.ToString(),
            // The variant an operator pin or a source build set in memory, which the selector serves over the vendor rule; an override wins over both.
            _overrideOptions.IsActive ? null : _activeVariantSignal.ActiveVariant?.ToString(),
            JsonSerializer.Serialize(await GgufInstalledListingScope.ShareAsync(_installedRuntime, _installedRuntime.ReadAsync, ct)),
            _overrideOptions.IsActive ? $"{_overrideOptions.Variant}:{_overrideOptions.ServerPath}" : null,
            runtimeBundle.Identity,
            selectedExecutable,
            LiveFileIdentity(entry.LocalPath),
            entry.AdapterFileName is null ? null : LiveFileIdentity(Find(registry, entry.BaseModelName)?.LocalPath),
            role == ModelRole.Chat ? FileIdentity(entry.ProjectorLocalPath) : null,
            draftModel,
            // The thread counts the launch emits, so a node count a per-model value shadows, or a GPU launch never carries, changes nothing.
            JsonSerializer.Serialize(LlamaServerThreadResolution.Resolve(variant, _policyOptions, stored.Threads.Threads, stored.Threads.ThreadsBatch)),
            stored.Profile is { } profile ? $"{profile.Id:N}:{profile.UpdatedAtUtc.ToString(CultureInfo.InvariantCulture)}" : null,
            variant == GpuVariant.Cpu ? null : await _launchPolicy.ResolveExploreKvCacheTypeAsync(variant, ct),
            NodeConfigurationIdentity(_policyOptions, _supervisorOptions)
        ];
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(members))));
    }

    /// <summary>
    ///     The node configuration a launch reads, read at start, so a restart with other settings is another launch: both option
    ///     objects whole, the fingerprint version and the fingerprint's versioned context-allocation constants.
    /// </summary>
    /// <remarks>
    ///     Whole objects, so a new option clears the badge instead of being missed (over-clearing is the safe side). The CPU thread
    ///     policy is left out: it enters the stamp as the counts the launch emits.
    /// </remarks>
    internal static string NodeConfigurationIdentity(LlamaServerLaunchPolicyOptions policy, LlamaServerSupervisorOptions supervisor)
    {
        var policyNode = JsonSerializer.SerializeToNode(policy)!.AsObject();
        foreach (var threadPolicy in (string[])
                 [
                     nameof(policy.EnableCpuThreadPolicy), nameof(policy.AssumeSimultaneousMultithreading), nameof(policy.CpuThreadReserve),
                     nameof(policy.CpuThreadCount), nameof(policy.CpuThreadsBatchCount)
                 ])
        {
            _ = policyNode.Remove(threadPolicy);
        }

        return JsonSerializer.Serialize(new
        {
            LaunchPolicyFingerprintProvider.CurrentVersion,
            ContextAllocation = LaunchPolicyFingerprintProvider.ContextAllocationIdentity(policy),
            Policy = policyNode,
            Supervisor = supervisor
        });
    }

    private static GgufModelRegistryEntry? Find(IReadOnlyList<GgufModelRegistryEntry> registry, string? modelName) =>
        modelName is null ? null : registry.FirstOrDefault(entry => string.Equals(entry.ModelName, modelName, StringComparison.Ordinal));

    /// <summary>The identity of a file the launch cannot do without; throws when it is not on disk.</summary>
    private static string LiveFileIdentity(string? path) =>
        FileIdentity(path) is { } identity && !identity.EndsWith("|missing", StringComparison.Ordinal)
            ? identity
            : throw new InvalidOperationException("A file the launch loads is not on disk.");

    private static string? FileIdentity(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var file = new FileInfo(path);
        return file.Exists
            ? string.Create(CultureInfo.InvariantCulture, $"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}")
            : $"{file.FullName}|missing";
    }

    /// <summary>Reads every launch input once: the served variant and executable, one resolve, the KV fallback verdict and the fingerprint.</summary>
    /// <remarks>
    ///     Never spawns. By default it reads only the runtime already installed and never acquires or repairs one; the Verify
    ///     action's own capture fetches it the way serving does.
    /// </remarks>
    public Task<LlamaLaunchSnapshot> CaptureAsync(string artifactKey, ModelRole role, CancellationToken ct) =>
        CaptureCoreAsync(artifactKey, role, acquireRuntime: false, ct);

    private async Task<LlamaLaunchSnapshot> CaptureCoreAsync(string artifactKey, ModelRole role, bool acquireRuntime, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(artifactKey);
        var selected = await _variantSelector.SelectVariantAsync(ct);
        var binary = acquireRuntime
            ? await _binaryManager.EnsureBinaryAsync(selected, ct)
            : await _binaryManager.FindInstalledBinaryAsync(selected, ct) ?? throw new LlamaRuntimeNotInstalledException(RuntimeNotInstalled);
        using var runtimeUse = await _binaryManager.AcquireUseAsync(binary, ct);
        var executableSha256 = await _fileHashes.GetSha256Async(binary.ServerExecutablePath, ct);
        var resolved = await _profileResolver.ResolveForVerificationAsync(artifactKey, role, binary.Variant, ct);
        var exploreKvCacheType = binary.Variant != GpuVariant.Cpu && resolved.ExploreMode
            ? await _launchPolicy.ResolveExploreKvCacheTypeAsync(binary.Variant, ct)
            : null;
        var modelFilePath = await _modelStore.ResolveModelFilePathAsync(artifactKey, ct)
                            ?? throw new LlamaModelNotInstalledException("The requested model is not installed.");
        var fingerprint = await _fingerprints.CaptureAsync(new InferenceProfileFingerprintInput
            {
                ModelName = artifactKey,
                Role = (int)role,
                Backend = InferenceBackends.FromVariant(binary.Variant),
                ModelFilePath = modelFilePath,
                InstalledBinaryOnly = true,
                // Explore pins no -c; the key carries the explore mode and override itself, so a fixed positive size keeps the capture valid.
                CtxSize = resolved.ExploreMode ? ExploreFingerprintContextTokens : resolved.CtxSize,
                NGpuLayers = resolved.NGpuLayers,
                TensorSplit = resolved.TensorSplit,
                OverrideTensor = resolved.OverrideTensor,
                KvTypeK = resolved.KvTypeK,
                KvTypeV = resolved.KvTypeV,
                FlashAttn = resolved.FlashAttn,
                ModelThreads = new ModelThreadValues
                {
                    Threads = resolved.CpuThreadsOverride,
                    ThreadsBatch = resolved.CpuThreadsBatchOverride
                }
            },
            ct);
        return new LlamaLaunchSnapshot
        {
            ArtifactKey = artifactKey,
            Role = role,
            Variant = binary.Variant,
            ExecutablePath = binary.ServerExecutablePath,
            ExecutableSha256 = executableSha256,
            ProjectorFilePath = role == ModelRole.Chat ? await _modelStore.ResolveProjectorFilePathAsync(artifactKey, ct) : null,
            Resolved = resolved,
            ExploreKvCacheType = exploreKvCacheType,
            Fingerprint = fingerprint
        };
    }

    /// <summary>The role <paramref name="installation" /> is verified in: reranker by its name, embedding for an embedding GGUF, chat otherwise; null when absent or a draft.</summary>
    internal static ModelRole? RoleOf(string artifactKey, GgufModelRegistryEntry? installation)
    {
        return installation switch
        {
            null or { Role: GgufRole.Draft } => null,
            // shortcut: the name heuristic only, not an operator kind override; upgrade when the classification store is read here.
            _ when ModelKindDetector.IsRerankerName(artifactKey) => ModelRole.Reranker,
            { Role: GgufRole.Embedding } => ModelRole.Embedding,
            _ => ModelRole.Chat
        };
    }

    /// <summary>Starts the load test detached on host shutdown; the badge follows it through the verification facet.</summary>
    public async Task<RuntimeActionResult> StartAsync(string artifactKey, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(artifactKey);
        // The installation and its role are captured here, before detaching: a model replaced before the worker runs is not adopted by it.
        var installation = await _registry.FindAsync(artifactKey, ct);
        if (RoleOf(artifactKey, installation) is not { } role)
        {
            return Refused(RuntimeActionOutcome.NotFound, "This llama.cpp model is not on this node, or it is a draft model that loads only inside a chat model.");
        }

        // Refused without a drain: a leased model is serving someone.
        if (_supervisor.ListRunningProcesses().Any(process => process.ActiveLeases > 0
                                                              && string.Equals(process.ModelName, artifactKey, StringComparison.OrdinalIgnoreCase)))
        {
            return Refused(RuntimeActionOutcome.Busy, InUse);
        }

        // The live weight too: a file replaced in place keeps its registry row. Read before the in-flight mark, which a throw here would leak.
        var weight = FileIdentity(installation!.LocalPath);
        if (!_inFlight.TryAdd(artifactKey, value: true))
        {
            return Refused(RuntimeActionOutcome.Busy, "A verification of this model is already running.");
        }

        _ = Task.Run(async () =>
        {
            try
            {
                _ = await RunAsync(installation, weight, role, _shutdown.Token);
            }
            catch (OperationCanceledException)
            {
                // The host stopped; nothing is recorded for a test that did not finish.
            }
            catch (Exception exception)
            {
                // RunAsync records every failure itself; only the record write can land here.
                _logger.LogError(exception, "The llama.cpp load test of {ArtifactKey} could not record its outcome.", artifactKey);
            }
            finally
            {
                _ = _inFlight.TryRemove(artifactKey, out _);
            }
        }, CancellationToken.None);
        return new RuntimeActionResult
        {
            Outcome = RuntimeActionOutcome.Started
        };
    }

    /// <summary>Runs the load test to its end and records the outcome; cancellation records nothing.</summary>
    /// <remarks>
    ///     The outcome is written only while the registry still holds the installation the run started on: a model deleted or
    ///     replaced meanwhile keeps no row from it.
    /// </remarks>
    internal async Task<RuntimeActionResult> RunAsync(string artifactKey, ModelRole role, CancellationToken ct) =>
        await _registry.FindAsync(artifactKey, ct) is { } installation
            ? await RunAsync(installation, FileIdentity(installation.LocalPath), role, ct)
            : Refused(RuntimeActionOutcome.NotFound, "This llama.cpp model is not on this node.");

    /// <summary>Runs the load test of the installation <see cref="StartAsync" /> accepted, with its live <paramref name="weight" />, in the role it derived from it.</summary>
    private async Task<RuntimeActionResult> RunAsync(GgufModelRegistryEntry installation, string? weight, ModelRole role, CancellationToken ct)
    {
        var artifactKey = installation.ModelName;
        var run = new Run
        {
            ArtifactKey = artifactKey,
            Role = role,
            HoldsInstallationAsync = async token => await _registry.FindAsync(artifactKey, token) is { } current
                                                    && string.Equals(current.LocalPath, installation.LocalPath, StringComparison.Ordinal)
                                                    && current.SizeBytes == installation.SizeBytes
                                                    && current.DownloadedAtUtc == installation.DownloadedAtUtc
                                                    && string.Equals(FileIdentity(current.LocalPath), weight, StringComparison.Ordinal)
        };
        try
        {
            return await RunCoreAsync(run, ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Own wording, recorded like every other failure: the exception's text can carry a path or a port.
            _logger.LogError(exception, "The llama.cpp load test of {ArtifactKey} failed unexpectedly.", artifactKey);
            return await FailAsync(run, Unexpected, keepPass: false, ct);
        }
    }

    private async Task<RuntimeActionResult> RunCoreAsync(Run run, CancellationToken ct)
    {
        var artifactKey = run.ArtifactKey;
        var role = run.Role;
        // A model replaced after Start accepted it is neither launched nor probed in the old installation's role.
        if (!await run.HoldsInstallationAsync(ct))
        {
            _logger.LogWarning("The llama.cpp load test of {ArtifactKey} did not start: the model was deleted or replaced after Verify accepted it.", artifactKey);
            return Refused(RuntimeActionOutcome.Failed, LaunchChanged);
        }

        LlamaLaunchSnapshot start;
        string stamp;
        try
        {
            start = await CaptureCoreAsync(artifactKey, role, acquireRuntime: true, ct);
            stamp = await LaunchStampAsync(artifactKey, role, start.Variant, start.ExecutablePath, start.Key, ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return await FailAsync(run, exception is LlamaRuntimeException ? exception.Message : NotPrepared, keepPass: false, ct);
        }

        // Serving would bypass the tuned launch for this one under the free-VRAM pressure now; verifying it would only meet that pressure.
        if (await PressureBypassesTunedLaunchAsync(start, ct))
        {
            return await FailAsync(run, NotEnoughVram, keepPass: true, ct);
        }

        LlamaServerProfilingContext? served = null;
        string? failure;
        try
        {
            failure = await _supervisor.RunExclusiveServingLaunchAsync(artifactKey,
                role,
                start.Variant,
                start.Resolved,
                (context, token) =>
                {
                    served = context;
                    return ProbeAsync(context.Endpoint, role, artifactKey, token);
                },
                ct);
        }
        catch (LlamaServerProfilingRefusedException)
        {
            // A lease raced the eviction: no launch ran, so a stored pass stands.
            return await FailAsync(run, InUse, keepPass: true, ct);
        }
        catch (LlamaLaunchAdmissionRefusedException)
        {
            // Another launch held admission (a companion starting): no launch ran, so a stored pass stands.
            return await FailAsync(run, LaunchBusy, keepPass: true, ct);
        }
        catch (LlamaRuntimeException exception)
        {
            // The launch never became ready: only free-VRAM pressure keeps a pass of this same launch; any other cause revokes it.
            return await FailAsync(run, exception.Message, await KeepsPassAfterFailureAsync(start, outOfMemoryDownTier: false, ct), ct, RuntimeActionOutcome.Failed);
        }

        // How the launch came up decides first: a probe through a fallback launch is not a probe of the snapshot's launch.
        failure = (served is null ? LaunchChanged : CheckServedLaunch(start, served)) ?? failure;
        if (failure is null && !await LaunchUnchangedAsync(start, stamp, ct))
        {
            failure = LaunchChanged;
        }

        if (failure is not null)
        {
            _logger.LogWarning("The llama.cpp load test of {ArtifactKey} did not pass: {Failure}", artifactKey, failure);
            // An out-of-memory down-tier or a fallback under free-VRAM pressure is no evidence against a stored pass of the same launch.
            var keepPass = string.Equals(failure, FallbackLaunch, StringComparison.Ordinal)
                           && await KeepsPassAfterFailureAsync(start, IsOutOfMemoryDownTier(start, served), ct);
            return await FailAsync(run, failure, keepPass, ct, RuntimeActionOutcome.Failed);
        }

        var recorded = await _store.RecordPassAsync(new LlamaVerificationStore.Entry
            {
                ArtifactKey = artifactKey,
                Role = role,
                Key = start.Key,
                VerifiedAtUtc = _time.GetUtcNow(),
                Variant = start.Variant,
                ExecutablePath = start.ExecutablePath,
                ExecutableSha256 = start.ExecutableSha256,
                LaunchStamp = stamp,
                LaunchProjectionIdentity = LlamaServerLaunchProjection.FromArgumentsOrNull(served!.SuccessfulLaunchArguments)?.ComputeIdentity()
            },
            run.HoldsInstallationAsync,
            ct);
        if (!recorded)
        {
            _logger.LogWarning("The llama.cpp load test of {ArtifactKey} passed on an installation that was deleted or replaced meanwhile; nothing was recorded.", artifactKey);
            return Refused(RuntimeActionOutcome.Failed, LaunchChanged);
        }

        _logger.LogInformation("The llama.cpp load test of {ArtifactKey} passed.", artifactKey);
        return new RuntimeActionResult
        {
            Outcome = RuntimeActionOutcome.Completed
        };
    }

    /// <summary>Null when the launch that reached readiness is the snapshot's own first candidate; otherwise why it is not.</summary>
    private string? CheckServedLaunch(LlamaLaunchSnapshot start, LlamaServerProfilingContext served)
    {
        if (served.LoadObservation is not { ServedFirstCandidate: true } observation
            || observation.Variant != start.Variant
            || !string.Equals(observation.RuntimeSha256, start.ExecutableSha256, StringComparison.OrdinalIgnoreCase))
        {
            return FallbackLaunch;
        }

        return LlamaServerLaunchProjection.FromArgumentsOrNull(served.SuccessfulLaunchArguments) is { } projection && Matches(projection, start)
                                                                                                                   && SameText(LaunchedProjector(served.SuccessfulLaunchArguments),
                                                                                                                       start.ProjectorFilePath)
            ? null
            : LaunchChanged;
    }

    /// <summary>The <c>--mmproj</c> companion the launch loaded; null when it loaded none.</summary>
    private static string? LaunchedProjector(IReadOnlyList<string> arguments)
    {
        for (var index = 0; index < arguments.Count - 1; index++)
        {
            if (string.Equals(arguments[index], "--mmproj", StringComparison.Ordinal))
            {
                return arguments[index + 1];
            }
        }

        return null;
    }

    /// <summary>Whether the argv fixes what the snapshot fixes: KV types and flash attention, the threads, and a replay's placement.</summary>
    /// <remarks>A blank text member is compared as absent: the launch omits its flag, and the projection reads an absent flag as null.</remarks>
    private bool Matches(LlamaServerLaunchProjection projection, LlamaLaunchSnapshot start)
    {
        var resolved = start.Resolved;
        var kvCacheType = resolved.ExploreMode ? start.ExploreKvCacheType : resolved.KvTypeK;
        var flashAttention = resolved.ExploreMode ? start.ExploreKvCacheType is not null : resolved.FlashAttn;
        var threads = LlamaServerThreadResolution.Resolve(start.Variant, _policyOptions, resolved.CpuThreadsOverride, resolved.CpuThreadsBatchOverride);
        return SameText(projection.KvCacheTypeK, kvCacheType)
               && SameText(projection.KvCacheTypeV, resolved.ExploreMode ? kvCacheType : resolved.KvTypeV)
               && string.Equals(projection.FlashAttentionMode, LlamaServerLaunchProjection.FlashAttentionOn, StringComparison.Ordinal) == flashAttention
               && projection.Threads == threads.Threads
               && projection.ThreadsBatch == threads.ThreadsBatch
               && (resolved.ExploreMode
                   || (projection.ContextTokens == resolved.CtxSize
                       && projection.GpuLayers == resolved.NGpuLayers
                       && SameText(projection.TensorSplit, resolved.TensorSplit)
                       && SameText(projection.OverrideTensor, resolved.OverrideTensor)));
    }

    private static bool SameText(string? launched, string? expected) =>
        string.Equals(string.IsNullOrWhiteSpace(launched) ? null : launched, string.IsNullOrWhiteSpace(expected) ? null : expected, StringComparison.Ordinal);

    private async Task<bool> LaunchUnchangedAsync(LlamaLaunchSnapshot start, string stamp, CancellationToken ct)
    {
        try
        {
            return string.Equals((await CaptureAsync(start.ArtifactKey, start.Role, ct)).Key, start.Key, StringComparison.Ordinal)
                   && string.Equals(await LaunchStampAsync(start.ArtifactKey, start.Role, start.Variant, start.ExecutablePath, start.Key, ct), stamp, StringComparison.Ordinal);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Whether a GPU replay is what the badge certifies while serving would bypass it now for free-VRAM pressure.</summary>
    /// <remarks>The second, pressure-free resolve tells pressure from a profile that serving just found stale: that one is a changed launch.</remarks>
    private async Task<bool> PressureBypassesTunedLaunchAsync(LlamaLaunchSnapshot start, CancellationToken ct)
    {
        return !start.Resolved.ExploreMode
               && (await _profileResolver.ResolveAsync(start.ArtifactKey, start.Role, start.Variant, ct)).ExploreMode
               && await _profileResolver.ResolveForVerificationAsync(start.ArtifactKey, start.Role, start.Variant, ct) == start.Resolved;
    }

    /// <summary>Whether a failed or fallback launch keeps the stored pass: it must be this launch's, and memory pressure must explain the failure.</summary>
    /// <remarks>Pressure is read after the failure, as <see cref="PressureBypassesTunedLaunchAsync" /> reads it before the spawn.</remarks>
    private async Task<bool> KeepsPassAfterFailureAsync(LlamaLaunchSnapshot start, bool outOfMemoryDownTier, CancellationToken ct) =>
        string.Equals((await _store.GetAsync(start.ArtifactKey, ct))?.Key, start.Key, StringComparison.Ordinal)
        && (outOfMemoryDownTier || await PressureBypassesTunedLaunchAsync(start, ct));

    /// <summary>Whether the snapshot's own binary reached readiness through a context down-tier after an out-of-memory start, not a safe retry.</summary>
    private static bool IsOutOfMemoryDownTier(LlamaLaunchSnapshot start, LlamaServerProfilingContext? served) =>
        served?.LoadObservation is { ServedFirstCandidate: false, AttemptKind: LlamaServerLoadAttemptKind.Primary } observation
        && observation.Variant == start.Variant
        && string.Equals(observation.RuntimeSha256, start.ExecutableSha256, StringComparison.OrdinalIgnoreCase);

    /// <summary>Records <paramref name="failure" />; the outcome is Busy for a test that kept a pass by not running, unless given.</summary>
    private async Task<RuntimeActionResult> FailAsync(Run run,
        string failure,
        bool keepPass,
        CancellationToken ct,
        RuntimeActionOutcome? outcome = null)
    {
        await _store.RecordFailureAsync(run.ArtifactKey, run.Role, failure, keepPass, run.HoldsInstallationAsync, ct);
        return Refused(outcome ?? (keepPass ? RuntimeActionOutcome.Busy : RuntimeActionOutcome.Failed), failure);
    }

    private static RuntimeActionResult Refused(RuntimeActionOutcome outcome, string message) =>
        new()
        {
            Outcome = outcome,
            Message = message
        };

    /// <summary>The role probe through the verification process; the failed step's user-safe text, or null when every step passed.</summary>
    private async Task<string?> ProbeAsync(LlamaServerEndpoint endpoint, ModelRole role, string artifactKey, CancellationToken ct)
    {
        var step = role switch
        {
            ModelRole.Embedding => "Embedding",
            ModelRole.Reranker => "Reranking",
            _ => "Chat"
        };
        try
        {
            return role switch
            {
                ModelRole.Embedding => await ProbeEmbeddingAsync(endpoint, artifactKey, ct),
                ModelRole.Reranker => await ProbeRerankerAsync(endpoint, ct),
                _ => await ProbeChatAsync(endpoint, artifactKey, current => step = current, ct)
            };
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or InvalidDataException
                                          || (exception is TaskCanceledException && !ct.IsCancellationRequested))
        {
            // Own wording: a transport error's text can carry a path or a port.
            return exception is HttpRequestException { StatusCode: { } status }
                ? $"{step}: the server answered {(int)status}."
                : $"{step}: the server did not answer.";
        }
    }

    private async Task<string?> ProbeEmbeddingAsync(LlamaServerEndpoint endpoint, string artifactKey, CancellationToken ct)
    {
        var vectors = await _nativeClient.PostEmbeddingsAsync(endpoint.BaseAddress, endpoint.ModelName, ["Verification sentence for the embedding probe."], ct);
        var expected = (await _modelStore.ResolveModelFootprintFactsAsync(artifactKey, ct))?.EmbeddingLength;
        return vectors is [{ Count: > 0 } vector] && vector.All(double.IsFinite) && (expected is null || vector.Count == expected)
            ? null
            : "Embedding: the model did not return one finite vector of its embedding dimension.";
    }

    private async Task<string?> ProbeRerankerAsync(LlamaServerEndpoint endpoint, CancellationToken ct)
    {
        var scores = await _nativeClient.PostRerankAsync(endpoint.BaseAddress,
            "Which document is about the sea?",
            ["The ocean covers most of the planet.", "Bread needs flour, water and salt."],
            ct);
        return scores is [var first, var second] && double.IsFinite(first) && double.IsFinite(second)
            ? null
            : "Reranking: the model did not return one finite score per document.";
    }

    private async Task<string?> ProbeChatAsync(LlamaServerEndpoint endpoint, string artifactKey, Action<string> enter, CancellationToken ct)
    {
        var installed = await _modelStore.ListInstalledModelsAsync(ct);
        var model = installed.FirstOrDefault(model => string.Equals(model.ModelName, artifactKey, StringComparison.Ordinal));
        // A read header lists completion at least; none means it could not be read now, so tool support is unknown and no pass is granted.
        if (model?.Capabilities.Contains("completion", StringComparer.Ordinal) != true)
        {
            return "Chat: the model's capabilities could not be read. Verify again.";
        }

        var thinkingSwitch = model.IsReasoningCapable;
        using var http = _httpClients.CreateClient(HttpClientName);
        http.Timeout = RequestTimeout;
        var completions = new Uri(endpoint.BaseAddress.ToString().TrimEnd('/') + "/chat/completions");

        enter("Chat");
        var chat = await SendAsync(http, completions, Request(endpoint, "Reply with the single word: ready.", 256, thinkingSwitch ? false : null), ct);
        if (string.IsNullOrWhiteSpace(Text(chat, "content")) && (!model.IsNativeReasoningCapable || string.IsNullOrWhiteSpace(Text(chat, "reasoning_content"))))
        {
            return "Chat: the model answered with no text.";
        }

        if (model.IsToolCapable)
        {
            enter("Tool call");
            var tool = Request(endpoint, "What is the weather in Paris? Use the tool.", 256, thinkingSwitch ? false : null);
            tool["tools"] = new JsonArray(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = ToolName,
                    ["description"] = "Returns the current weather for a city.",
                    ["parameters"] = JsonNode.Parse("""{"type":"object","properties":{"city":{"type":"string"}},"required":["city"]}""")
                }
            });
            tool["tool_choice"] = "required";
            if (!IsToolCall(await SendAsync(http, completions, tool, ct)))
            {
                return "Tool call: the model returned no parsed call to the offered tool.";
            }
        }

        if (thinkingSwitch)
        {
            enter("Thinking switch");
            if (!string.IsNullOrEmpty(Text(await SendAsync(http, completions, Request(endpoint, ThinkingPrompt, 64, thinking: false), ct), "reasoning_content")))
            {
                return "Thinking switch: the model reasoned although thinking was switched off.";
            }

            if (string.IsNullOrEmpty(Text(await SendAsync(http, completions, Request(endpoint, ThinkingPrompt, 512, thinking: true), ct), "reasoning_content")))
            {
                return "Thinking switch: the model did not reason although thinking was switched on.";
            }
        }

        return null;
    }

    private static JsonObject Request(LlamaServerEndpoint endpoint, string prompt, int maxTokens, bool? thinking)
    {
        var request = new JsonObject
        {
            ["model"] = endpoint.ModelName,
            ["temperature"] = 0,
            ["max_tokens"] = maxTokens,
            ["stream"] = false,
            ["messages"] = new JsonArray(new JsonObject
                {
                    ["role"] = "system",
                    ["content"] = "You are a helpful assistant."
                },
                new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = prompt
                })
        };
        if (thinking is { } enabled)
        {
            request["chat_template_kwargs"] = new JsonObject
            {
                ["enable_thinking"] = enabled
            };
            if (!enabled)
            {
                // Match chat for templates such as LFM2.5 that honor only the zero reasoning budget.
                request["reasoning_budget_tokens"] = 0;
            }
        }

        return request;
    }

    private static async Task<JsonNode?> SendAsync(HttpClient http, Uri completions, JsonObject request, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync(completions, request, ct);
        if (response.StatusCode != HttpStatusCode.OK)
        {
            throw new HttpRequestException($"The server answered {(int)response.StatusCode}.", inner: null, response.StatusCode);
        }

        return JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
    }

    private static string? Text(JsonNode? body, string field) =>
        body?["choices"]?[0]?["message"]?[field] is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

    private static bool IsToolCall(JsonNode? body)
    {
        var function = body?["choices"]?[0]?["message"]?["tool_calls"]?[0]?["function"];
        if (function?["name"] is not JsonValue name || name.GetValueKind() != JsonValueKind.String
                                                    || !string.Equals(name.GetValue<string>(), ToolName, StringComparison.Ordinal)
                                                    || function["arguments"] is not JsonValue arguments || arguments.GetValueKind() != JsonValueKind.String)
        {
            return false;
        }

        try
        {
            return JsonNode.Parse(arguments.GetValue<string>()) is JsonObject;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>One load test: the model, its role, and whether the registry still holds the installation it started on.</summary>
    private sealed class Run
    {
        public required string ArtifactKey { get; init; }

        public required ModelRole Role { get; init; }

        public required Func<CancellationToken, Task<bool>> HoldsInstallationAsync { get; init; }
    }
}
