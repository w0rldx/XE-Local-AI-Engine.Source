namespace XE_Local_AI_Engine.Client.Services.Benchmarks;

using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Options;
using XE_Local_AI_Engine.AI.Agent.Invocation;
using XE_Local_AI_Engine.Client.Models;
using XE_Local_AI_Engine.Client.Persistence;
using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Agents;
using XE_Local_AI_Engine.Client.Services.Benchmarks.Implementation;
using XE_Local_AI_Engine.Client.Services.Chat;
using XE_Local_AI_Engine.Client.Services.Invocation;
using XE_Local_AI_Engine.Client.Services.Invocation.Context;
using XE_Local_AI_Engine.Client.Services.Invocation.Implementation;
using XE_Local_AI_Engine.Client.Services.Invocation.Policy;
using XE_Local_AI_Engine.Client.Services.Models;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

public interface IBenchmarkRunFreezeService
{
    /// <summary>Freezes a start request into runs and queues the whole group in one transaction.</summary>
    /// <returns>The created runs in queue order — the warm-up first when one was asked for, then repeats 1..N. Never empty.</returns>
    /// <remarks>
    ///     Each repeat claims the exclusive runtime and spawns a fresh <c>llama-server</c>, so repeats measure
    ///     cold-launch variance INCLUDING model load. <see cref="BenchmarkRepeatMode.Throughput" /> holds sampling
    ///     deterministic and quantifies throughput jitter; <see cref="BenchmarkRepeatMode.AnswerVariance" /> advances
    ///     the SEED per repeat so the spread of answers is the measurement. Seed and temperature are sampling, never
    ///     launch arguments, so every run of a group shares one <c>LaunchIdentity</c>.
    /// </remarks>
    /// <param name="scope">
    ///     Work shared across one launch REQUEST — the capability probe and verified model leases. Null makes the call
    ///     self-contained; the caller owns a supplied scope.
    /// </param>
    Task<IReadOnlyList<BenchmarkRunRecord>> StartAsync(BenchmarkRunStartRequest request,
        BenchmarkFreezeScope? scope = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    ///     The decide half of <see cref="StartAsync" />: everything that can refuse the request — the verified model
    ///     lease, the eligibility, the agent resolution, the project version, the run-count ceiling — with nothing
    ///     written.
    /// </summary>
    /// <remarks>
    ///     Paired with <see cref="CommitAsync" /> when SEVERAL models must be validated before ANY of them is queued; a
    ///     single launch wants <see cref="StartAsync" />, which is the two halves back to back.
    /// </remarks>
    Task<BenchmarkFrozenRunPlan> FreezeAsync(BenchmarkRunStartRequest request,
        BenchmarkFreezeScope? scope = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    ///     Writes whole plans in ONE all-or-nothing insert: one transaction, one compare-and-swap on the project
    ///     version they were all frozen against, the runs queued in plan order.
    /// </summary>
    /// <remarks>
    ///     Every plan must name the same project at the same expected version, because nothing is committed between
    ///     them.
    /// </remarks>
    /// <returns>The created runs, one list per plan, in the order the plans were given.</returns>
    Task<IReadOnlyList<IReadOnlyList<BenchmarkRunRecord>>> CommitAsync(IReadOnlyList<BenchmarkFrozenRunPlan> plans,
        CancellationToken cancellationToken = default);
}

public sealed class BenchmarkRunFreezeService : IBenchmarkRunFreezeService
{
    private readonly ILogger<BenchmarkRunFreezeService> _logger;
    private readonly IBenchmarkProjectStore _projectStore;
    private readonly IBenchmarkTaskItemStore _taskItemStore;
    private readonly IBenchmarkRunStore _runStore;
    private readonly IAgentDefinitionStore _agentDefinitions;
    private readonly IAgentDefinitionResolver _agentResolver;
    private readonly IGgufModelCapabilityResolver _modelCapabilities;
    private readonly IGgufModelStore _ggufModels;
    private readonly IBenchmarkInstalledModelLeaseProvider _installedModels;
    private readonly IModelClassificationStore _classifications;
    private readonly IBenchmarkFreezeDependencyService _dependencies;
    private readonly IBenchmarkRuntimeSnapshotFactory _snapshots;
    private readonly IBenchmarkPhaseLaunchResolver _launchResolver;
    private readonly IConversationContextBudgeter _contextBudgeter;
    private readonly ILocalChatRuntimePackageBuilder _packageBuilder;
    private readonly ConversationContextBudgetOptions _contextBudgetOptions;
    private readonly INodeRuntimeSettings _runtimeSettings;
    private readonly TimeProvider _timeProvider;
    private readonly IBenchmarkQueueSignal? _queueSignal;

    /// <inheritdoc cref="BenchmarkPhaseLaunchResolver.AutoReasonCpuVariant" />
    public const string AutoReasonCpuVariant = BenchmarkPhaseLaunchResolver.AutoReasonCpuVariant;

    /// <inheritdoc cref="BenchmarkPhaseLaunchResolver.AutoReasonProbeUnavailable" />
    public const string AutoReasonProbeUnavailable = BenchmarkPhaseLaunchResolver.AutoReasonProbeUnavailable;

    /// <inheritdoc cref="BenchmarkPhaseLaunchResolver.AutoReasonManifestUnsupported" />
    public const string AutoReasonManifestUnsupported = BenchmarkPhaseLaunchResolver.AutoReasonManifestUnsupported;

    /// <inheritdoc cref="BenchmarkPhaseLaunchResolver.AutoReasonFallbackDisabled" />
    public const string AutoReasonFallbackDisabled = BenchmarkPhaseLaunchResolver.AutoReasonFallbackDisabled;

    /// <summary>The most repeats one request may enqueue. Ten cold launches of a large model is already ~an hour.</summary>
    public const int MaxRepeatCount = 10;

    /// <summary>The most runs one freeze may enqueue — LEAF task items x repeats, warm-up included.</summary>
    /// <remarks>
    ///     <see cref="MaxRepeatCount" /> bounds one cell; this bounds the whole request, because a suite multiplies the
    ///     two and a matrix past this point is unschedulable rather than merely slow.
    /// </remarks>
    public const int MaxRunsPerRequest = 100;

    /// <summary>
    ///     The temperature an answer-variance group samples at when the request pins none. 0.7 is the everyday chat
    ///     default: high enough that repeats actually diverge, low enough that the divergence is still the model
    ///     answering rather than wandering.
    /// </summary>
    public const double DefaultAnswerVarianceTemperature = 0.7d;

    /// <summary>The ceiling the chat sampling UI already enforces.</summary>
    public const double MaxAnswerVarianceTemperature = 2d;

    public BenchmarkRunFreezeService(IBenchmarkProjectStore projectStore,
        IBenchmarkTaskItemStore taskItemStore,
        IBenchmarkRunStore runStore,
        IAgentDefinitionStore agentDefinitions,
        IAgentDefinitionResolver agentResolver,
        IGgufModelCapabilityResolver modelCapabilities,
        IGgufModelStore ggufModels,
        IBenchmarkInstalledModelLeaseProvider installedModels,
        IModelClassificationStore classifications,
        IBenchmarkFreezeDependencyService dependencies,
        IBenchmarkRuntimeSnapshotFactory snapshots,
        IBenchmarkPhaseLaunchResolver launchResolver,
        IConversationContextBudgeter contextBudgeter,
        ILocalChatRuntimePackageBuilder packageBuilder,
        IOptions<ConversationContextBudgetOptions> contextBudgetOptions,
        INodeRuntimeSettings runtimeSettings,
        TimeProvider timeProvider,
        ILogger<BenchmarkRunFreezeService> logger,
        IBenchmarkQueueSignal? queueSignal = null)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(projectStore);
        ArgumentNullException.ThrowIfNull(taskItemStore);
        ArgumentNullException.ThrowIfNull(runStore);
        ArgumentNullException.ThrowIfNull(agentDefinitions);
        ArgumentNullException.ThrowIfNull(agentResolver);
        ArgumentNullException.ThrowIfNull(modelCapabilities);
        ArgumentNullException.ThrowIfNull(ggufModels);
        ArgumentNullException.ThrowIfNull(installedModels);
        ArgumentNullException.ThrowIfNull(classifications);
        ArgumentNullException.ThrowIfNull(dependencies);
        ArgumentNullException.ThrowIfNull(snapshots);
        ArgumentNullException.ThrowIfNull(launchResolver);
        ArgumentNullException.ThrowIfNull(contextBudgeter);
        ArgumentNullException.ThrowIfNull(packageBuilder);
        ArgumentNullException.ThrowIfNull(contextBudgetOptions);
        ArgumentNullException.ThrowIfNull(runtimeSettings);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _logger = logger;
        _projectStore = projectStore;
        _taskItemStore = taskItemStore;
        _runStore = runStore;
        _agentDefinitions = agentDefinitions;
        _agentResolver = agentResolver;
        _modelCapabilities = modelCapabilities;
        _ggufModels = ggufModels;
        _installedModels = installedModels;
        _classifications = classifications;
        _dependencies = dependencies;
        _snapshots = snapshots;
        _launchResolver = launchResolver;
        _contextBudgeter = contextBudgeter;
        _packageBuilder = packageBuilder;
        _contextBudgetOptions = contextBudgetOptions.Value;
        _runtimeSettings = runtimeSettings;
        _timeProvider = timeProvider;
        _queueSignal = queueSignal;
    }

    public async Task<IReadOnlyList<BenchmarkRunRecord>> StartAsync(BenchmarkRunStartRequest request,
        BenchmarkFreezeScope? scope = null,
        CancellationToken cancellationToken = default)
    {
        // A scope of our own when the caller passed none, so the freeze and the commit of one launch stay inside one
        // scope exactly as they always did. A caller-supplied scope outlives this call and is NOT disposed here.
        await using var ownedScope = scope is null ? new BenchmarkFreezeScope() : null;
        var plan = await FreezeAsync(request, scope ?? ownedScope!, cancellationToken);
        return (await CommitAsync([plan], cancellationToken))[0];
    }

    public async Task<IReadOnlyList<IReadOnlyList<BenchmarkRunRecord>>> CommitAsync(IReadOnlyList<BenchmarkFrozenRunPlan> plans,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plans);
        if (plans.Count == 0)
        {
            throw new ArgumentException("At least one frozen plan must be committed.", nameof(plans));
        }

        var first = plans[0];
        foreach (var plan in plans)
        {
            // One insert takes ONE compare-and-swap, so a plan frozen against a different project or a different
            // version cannot be part of it — committing it under someone else's version would skip its own check.
            if (plan.ProjectId != first.ProjectId || plan.ExpectedProjectVersion != first.ExpectedProjectVersion)
            {
                throw new ArgumentException("Every plan of one commit must name the same project at the same expected version.", nameof(plans));
            }
        }

        var commands = plans.SelectMany(static plan => plan.Commands).ToArray();

        // The ceiling bounds the INSERT, and several plans are now one insert. Each plan was already checked on its
        // own inside the freeze, so this only bites a multi-plan commit whose sides are individually legal.
        if (commands.Length > MaxRunsPerRequest)
        {
            throw new BenchmarkValidationException($"This request would start {commands.Length} runs across {plans.Count} models. The maximum is {MaxRunsPerRequest}.");
        }

        var runs = await _runStore.StartRunsAsync(commands, first.ExpectedProjectVersion, cancellationToken);
        _queueSignal?.Wake();

        // Split back per plan. StartRunsAsync returns the runs in the order the commands were given, so each plan's
        // slice starts where the previous one ended — which is how a pair's caller learns which ids are which side's.
        var byPlan = new List<IReadOnlyList<BenchmarkRunRecord>>(plans.Count);
        var offset = 0;
        foreach (var count in plans.Select(static plan => plan.Commands.Count))
        {
            byPlan.Add([.. runs.Skip(offset).Take(count)]);
            offset += count;
        }

        return byPlan;
    }

    public async Task<BenchmarkFrozenRunPlan> FreezeAsync(BenchmarkRunStartRequest request,
        BenchmarkFreezeScope? scope = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var primaryModelName = request.PrimaryModelName;

        // A validation failure, not an ArgumentException: a blank name is one operator typo in one cell of a matrix,
        // and the endpoints' own pre-check must not be the only thing standing between it and a 500.
        if (string.IsNullOrWhiteSpace(primaryModelName))
        {
            throw new BenchmarkValidationException("A primary model is required.");
        }

        var repeatCount = request.RepeatCount;
        if (repeatCount is < 1 or > MaxRepeatCount)
        {
            throw new BenchmarkValidationException($"Repeat count must be between 1 and {MaxRepeatCount}.");
        }

        var temperature = ResolveAnswerVarianceTemperature(request);
        if (!BenchmarkKvCacheType.TryNormalize(request.KvCacheType, out var requestedKvCacheType))
        {
            throw new BenchmarkValidationException("The requested KV-cache type is not supported.");
        }

        var project = await _projectStore.GetProjectAsync(request.ProjectId, cancellationToken)
                      ?? throw new BenchmarkNotFoundException("Benchmark project was not found.");
        if (project.Version != request.ExpectedProjectVersion)
        {
            throw new BenchmarkConflictException("VersionConflict");
        }

        if (request.ReasoningBudgetTokens is { } budgetOverride)
        {
            ValidateReasoningBudgetOverride(project, budgetOverride);
        }

        var warmup = request.Warmup;
        var expectedProjectVersion = request.ExpectedProjectVersion;

        // A scope of our own when the caller passed none: acquire, verify, release. A caller-supplied scope outlives
        // this call and is NOT disposed here, which is what lets a pair hold its leases across two freezes and one commit.
        await using var ownedScope = scope is null ? new BenchmarkFreezeScope() : null;
        var freezeScope = scope ?? ownedScope!;
        var trimmedPrimary = primaryModelName.Trim();
        var primary = (await freezeScope.AcquireAsync(trimmedPrimary, AcquireVerifiedAsync, cancellationToken)).Snapshot;
        BenchmarkModelEligibility.Validate(primary,
            await _classifications.GetByNameAsync(primary.ModelName, cancellationToken),
            "primary",
            await LocalGgufModelKindClassifier.ReadDecisionTypeAsync(_ggufModels, primary.ModelName, cancellationToken));
        await EnsureKldBaseMatchesAsync(project, primary.ModelName, cancellationToken);

        // The judge is not part of the freeze: its runtime is resolved per attempt, against the policy
        // revision that attempt is judged under, so a judge change never re-freezes a run.
        var agentDefinitionId = request.AgentDefinitionId ?? project.AgentDefinitionId;
        var definition = await GetSingleAgentDefinitionAsync(agentDefinitionId, request.AgentDefinitionId is not null, cancellationToken);

        var capabilities = await _modelCapabilities.ResolveOrNullAsync(primary.ModelName, cancellationToken)
                           ?? throw new BenchmarkEligibilityException("The selected primary model capabilities are unavailable.");

        var leafItems = await LoadLeafItemsAsync(project, cancellationToken);

        var repeatIndexes = RepeatIndexes(repeatCount, warmup).ToArray();
        var runCount = leafItems.Length * repeatIndexes.Length;
        if (runCount > MaxRunsPerRequest)
        {
            throw new BenchmarkValidationException($"This request would start {runCount} runs ({leafItems.Length} task items x {repeatIndexes.Length} runs each). "
                                                   + $"The maximum is {MaxRunsPerRequest}.");
        }

        var primarySnapshot = BenchmarkInstalledModelSnapshotMapper.ToSnapshot(primary);

        // One capability read per REQUEST: the primary and the judge launch the same binary, and a second inspection
        // could straddle a runtime swap or select a variant disagreeing with the manifest whose digest is recorded.
        var (binaryCapabilities, variant) = await freezeScope.InspectAsync(_launchResolver, cancellationToken);
        var primaryLaunch = await _launchResolver
            .ResolveAsync(primary.ModelName, project.ContextTokens, requestedKvCacheType, binaryCapabilities, variant, cancellationToken);
        // Frozen off the capabilities read ABOVE, never re-resolved at execution: a model swap or re-detection must not change what a frozen run replays. The conjunction with
        // SupportsThinking is load-bearing — GgufModelCapabilities defaults ReasoningBudgetEnforceable to true. See docs/wiki/20-benchmarks.md ("Freeze — what a launch produces").
        var reasoningBudgetEnforceable = capabilities.SupportsThinking && capabilities.ReasoningBudgetEnforceable;
        if (request.ReasoningBudgetTokens is not null && !reasoningBudgetEnforceable)
        {
            throw new BenchmarkValidationException("The reasoning budget override cannot apply: the selected model does not reason, "
                                                   + "or its chat template cannot enforce a thinking budget.");
        }

        // Enforceability is frozen with or without a pin, so an unpinned run on a model that cannot honor a budget replays
        // with no effort-ladder budget either; a legacy snapshot without the member keeps the executor's inert default.
        var primarySampling = BenchmarkFrozenPolicies.DeterministicSampling(project.MaxOutputTokens,
            request.ReasoningBudgetTokens ?? project.ReasoningBudgetTokens,
            reasoningBudgetEnforceable);
        var createdAtUtc = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();

        var frozenItems = await FreezeItemsAsync(project,
            leafItems,
            agentDefinitionId,
            primary.ModelName,
            capabilities.SupportsTools,
            primarySampling,
            cancellationToken);

        // The capability check above cannot see the agent: an effort of "none" sends thinking off, and a budget under it never applies.
        if (request.ReasoningBudgetTokens is not null
            && frozenItems.Exists(static item => ReasoningOptionsResolver.ResolveThinkOption(item.Eligible.ReasoningEffort) is false))
        {
            throw new BenchmarkValidationException("The reasoning budget override cannot apply: the agent's reasoning effort turns thinking off.");
        }

        // One snapshot per DISTINCT (item, sampling), memoized; answer-variance repeats differ ONLY in the seed.
        // The ITEM half of the key is load-bearing: keyed on the seed alone, every run answers item 0's prompt while its task_item_id column claims otherwise, and nothing fails loudly.
        var serializedSnapshots = new Dictionary<SnapshotKey, byte[]>();

        byte[] SnapshotFor(FrozenTaskItem item, BenchmarkSamplingSnapshotV1 sampling)
        {
            var key = new SnapshotKey(item.Item.Id, sampling.SeedValue ?? string.Empty);
            if (serializedSnapshots.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var created = _snapshots.Serialize(_snapshots.Create(new BenchmarkRuntimeSnapshotInput
            {
                ProjectId = project.Id,
                AgentDefinitionId = definition.Id,
                AgentVersion = definition.Version,
                CoreTask = item.CoreTask,
                RequestedContextTokens = project.ContextTokens,
                ResolvedRuntime = item.Eligible,
                PrimaryRuntime = primaryLaunch.Runtime,
                PrimarySampling = sampling,
                PrimaryModel = primarySnapshot,
                Dependencies = item.Dependencies,
                ApplicationVersion = GetApplicationVersion(),
                CreatedAtUtc = createdAtUtc
            }));
            serializedSnapshots[key] = created;
            return created;
        }

        // A repeat group only exists when there is something to group: a plain single run keeps NULL in all three
        // columns, so readers that ignore repeat groups see the same row shape for it as for any run without a group.
        var isGroup = repeatCount > 1 || warmup;
        var repeatGroupId = isGroup ? Guid.NewGuid() : (Guid?)null;

        // A CELL groups the ITEMS of one measurement; a REPEAT GROUP groups the REPEATS of one item. They share one GUID
        // where both exist, and a multi-item freeze needs a cell even with no repeats to group, or every cell is missing items and the project ranks nothing.
        var cellGroupId = repeatGroupId ?? (leafItems.Length > 1 ? Guid.NewGuid() : (Guid?)null);

        // Null lets the store stamp the run's own singleton cell — a one-item one-repeat freeze, and every pre-suite run.
        // A warm-up sits at index 0 and forms its own cell, which the ranking read drops: a stamp is an identity, not a ranking decision.
        string? CellKeyFor(int repeatIndex) =>
            cellGroupId is { } id
                ? "cell:" + id.ToString("D") + ":" + repeatIndex.ToString(CultureInfo.InvariantCulture)
                : null;

        // FIFO by queue sequence, so repeat-major/item-minor runs the repeats back-to-back — warm-up first, then 1..N — and a partly drained queue still yields whole comparable cells. The whole group
        // goes in through ONE store call: per-run inserts chaining their compare-and-swap let a concurrent writer land mid-group, returning a conflict and no ids while the inserted runs still ran.
        var commands = repeatIndexes
                       .Select(repeatIndex => SamplingFor(primarySampling, request.RepeatMode, temperature, repeatIndex))
                       .SelectMany(sampling => frozenItems.Select(item => new BenchmarkStartRunCommand
                       {
                           RunId = Guid.NewGuid(),
                           ProjectId = project.Id,
                           ExpectedProjectVersion = expectedProjectVersion,
                           RuntimeSnapshotJson = SnapshotFor(item, sampling.Sampling),
                           PrimaryModelName = primary.ModelName,
                           PrimaryModelOrigin = primary.Origin,
                           ModelContentFingerprint = primary.ModelContentFingerprint,
                           AgentName = item.Eligible.AgentName,
                           AgentVersion = item.Eligible.AgentDefinitionVersion,
                           AgentDefinitionId = agentDefinitionId,
                           RequestedContextTokens = project.ContextTokens,
                           FreezeCommitGuard = item.Guard,
                           PrimaryLaunchIntent = primaryLaunch.Intent,
                           RepeatGroupId = repeatGroupId,
                           RepeatIndex = isGroup ? sampling.RepeatIndex : null,
                           IsWarmup = warmup && sampling.RepeatIndex == 0,
                           // Copied onto the run, not read from the project at execution: a run replays with the
                           // budget it was started under, exactly like its context and its output budget.
                           InvocationTimeoutSeconds = project.InvocationTimeoutSeconds,
                           RepeatMode = request.RepeatMode,
                           SamplingSeed = sampling.Sampling.SeedValue,
                           SamplingTemperature = sampling.Sampling.Temperature,
                           TaskItemId = item.Item.Id,
                           TaskItemIndex = item.Item.Index,
                           CellKey = CellKeyFor(isGroup ? sampling.RepeatIndex : 1),
                           TaskInputHash = item.Item.InputHash,
                           TaskItemSetHash = project.TaskItemSetHash,
                           // The value the snapshot freezes, so the flat column and the replay cannot disagree.
                           ReasoningBudgetTokens = sampling.Sampling.ReasoningBudgetTokens,
                           ToolOfferDigest = DigestToolOffer(item.Eligible.AllowedTools)
                       }))
                       .ToArray();
        return new BenchmarkFrozenRunPlan
        {
            ProjectId = project.Id,
            ExpectedProjectVersion = expectedProjectVersion,
            Commands = commands
        };
    }

    /// <summary>The identity of a frozen tool offer: each tool's name and parameter schema in ordinal order, with no timestamp.</summary>
    /// <remarks>
    ///     Two freezes offering the same tools agree. The offer is the eligible runtime's <see cref="ResolvedAgentRuntime.AllowedTools" />; an
    ///     empty offer has a digest too, which is what tells "offered nothing" from a legacy run's unknown. Each schema is hashed as canonical
    ///     JSON, so its whitespace and member order do not count; a schema that is not JSON counts as its raw text. The digest records the
    ///     schemas as frozen: execution resolves each tool by name from the live registry, so a later app version may serve a changed schema.
    /// </remarks>
    public static string DigestToolOffer(IReadOnlyList<AllowedToolDto> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        return BenchmarkCanonicalJson.HashOf(tools.Select(static tool => new
                                                   {
                                                       tool.Name,
                                                       ParameterSchema = CanonicalSchema(tool.ParameterSchema)
                                                   })
                                                   .OrderBy(static tool => tool.Name, StringComparer.Ordinal)
                                                   .ThenBy(static tool => tool.ParameterSchema, StringComparer.Ordinal)
                                                   .ToArray());
    }

    private static string? CanonicalSchema(string? schema)
    {
        if (schema is null)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(schema);
            return BenchmarkCanonicalJson.SerializeWithCanonicalNumbers(document.RootElement);
        }
        catch (JsonException)
        {
            return schema;
        }
    }

    /// <summary>The Single agent definition a freeze runs, or the refusal that names whose input it was.</summary>
    /// <param name="requestNamedIt">
    ///     A variant the request named is the caller's input (400, like the project's own agent check); the project's agent vanishing is
    ///     eligibility (422).
    /// </param>
    private async Task<AgentDefinitionRecord> GetSingleAgentDefinitionAsync(Guid agentDefinitionId, bool requestNamedIt, CancellationToken cancellationToken)
    {
        var definition = await _agentDefinitions.GetByIdAsync(agentDefinitionId, cancellationToken);
        if (definition is null || definition.Kind != AgentDefinitionKind.Single)
        {
            throw requestNamedIt
                ? new BenchmarkValidationException($"Agent definition '{agentDefinitionId}' is not an existing Single agent definition.")
                : new BenchmarkEligibilityException("The selected Single agent definition no longer exists.");
        }

        return definition;
    }

    /// <summary>The leaf task items a freeze fans out over, in index order, each long-context probe checked against the project's window.</summary>
    private async Task<BenchmarkTaskItemRecord[]> LoadLeafItemsAsync(BenchmarkProjectRecord project, CancellationToken cancellationToken)
    {
        // A project created before task suites has no item rows until something materializes item 0 from its core task; that lazy
        // backfill is the only remaining reason a freeze writes.
        var items = await _taskItemStore.ListTaskItemsAsync(project.Id, cancellationToken);
        if (items.Count == 0)
        {
            items = await _taskItemStore.GetOrCreateItemsAsync(project.Id, cancellationToken);
        }

        // A generator is never a run target; the cases it expanded into are.
        var leafItems = items.Where(static item => item.IsLeaf).OrderBy(static item => item.Index).ToArray();
        if (leafItems.Length == 0)
        {
            throw new BenchmarkValidationException("The project has no runnable task item.");
        }

        // The second half of the long-context refusal: the project's context window is editable after expansion compared
        // these numbers, and a probe silently truncated to a smaller window measures the window rather than the model.
        foreach (var probe in leafItems)
        {
            if (BenchmarkNiahCase.ReadOrNull(probe) is { } probeCase && probeCase.ContextTokens > project.ContextTokens)
            {
                throw new BenchmarkValidationException($"The long-context probe '{probeCase.Label}' asks for {probeCase.ContextTokens} tokens, which does not fit the project's "
                                                       + $"{project.ContextTokens}-token context window.");
            }
        }

        return leafItems;
    }

    /// <summary>
    ///     ONE resolution per LEAF ITEM: the task text is the resolver's retrieval query, so the system prompt and skills may legitimately differ
    ///     per item, and the dependency set guarding the commit derives from that resolution.
    /// </summary>
    private async Task<List<FrozenTaskItem>> FreezeItemsAsync(BenchmarkProjectRecord project,
        BenchmarkTaskItemRecord[] leafItems,
        Guid agentDefinitionId,
        string primaryModelName,
        bool supportsTools,
        BenchmarkSamplingSnapshotV1 primarySampling,
        CancellationToken cancellationToken)
    {
        var frozenItems = new List<FrozenTaskItem>(leafItems.Length);
        // Nobody waits on a resolve per task item, so its playbook ranking never reloads an embedder the operator ejected.
        using var unattendedRun = UnattendedRunScope.Begin();
        // Read once per request, the value InvocationRunner would read for the same turn, so the refusal cannot drift from the run.
        var defaultContextTokens = await _runtimeSettings.GetDefaultContextTokensAsync(cancellationToken);
        // primaryModelName is the registry's canonical artifact key (never the request's padded text), so the commit guard hashes what the launch used.
        // The tool offer's allow-list and trust gate key off the routing id: a bare key reads as Unresolved and gets the non-capable offer.
        var primaryRoutingId = RuntimeModelId.Format(RuntimeIds.LlamaCpp, primaryModelName);
        foreach (var item in leafItems)
        {
            var itemCoreTask = BenchmarkTaskItemService.DecodePrompt(item.PromptJson.Span);
            var resolved = await _agentResolver.ResolveAsync(agentDefinitionId,
                               primaryRoutingId,
                               itemCoreTask,
                               supportsTools,
                               honorModelProfile: false,
                               activeModelIsCloud: false,
                               cancellationToken)
                           ?? throw new BenchmarkEligibilityException("The selected agent definition no longer exists.");
            var eligible = BenchmarkEligibilityPolicy.Apply(resolved);
            EnsureTaskFitsContext(project, eligible, item.Index, itemCoreTask, primaryModelName, primarySampling, defaultContextTokens);
            var dependencySet = await _dependencies.CaptureAsync(agentDefinitionId,
                eligible,
                primaryModelName,
                judgeModelName: null,
                cancellationToken);
            frozenItems.Add(new FrozenTaskItem
            {
                Item = item,
                CoreTask = itemCoreTask,
                Eligible = eligible,
                Guard = new FreezeCommitGuard(_dependencies, dependencySet, agentDefinitionId, eligible, primaryModelName, judgeModelName: null),
                Dependencies = dependencySet
            });
        }

        return frozenItems;
    }

    /// <summary>
    ///     Refuses an item whose task, resolved system prompt and tools cannot fit the project's window once the run's output
    ///     reservation is held back.
    /// </summary>
    /// <remarks>
    ///     Budgets the very package the primary executor will build (<c>BenchmarkRunExecutor.BuildPrimaryPackage</c>)
    ///     through the runner's own first-round budget (<see cref="InvocationRunner.BudgetFirstRound" />): the same seed, tools, reservation
    ///     and window, so this refusal and the run's hard stop cannot drift. Without it the project validation (a coarse prompt reserve, no
    ///     agent overhead) queued runs that could only fail. The launched window can only be smaller, so a pass here is necessary, not sufficient.
    /// </remarks>
    private void EnsureTaskFitsContext(BenchmarkProjectRecord project,
        ResolvedAgentRuntime runtime,
        int itemIndex,
        string coreTask,
        string modelName,
        BenchmarkSamplingSnapshotV1 sampling,
        int defaultContextTokens)
    {
        var package = BenchmarkRunExecutor.BuildPrimaryPackage(_packageBuilder, runtime, coreTask, modelName, sampling, project.ContextTokens, project.InvocationTimeoutSeconds);
        // The runner budgets with the package's routing id, so the per-model calibration here must key off the same id.
        var budget = InvocationRunner.BudgetFirstRound(_contextBudgeter, package, _contextBudgetOptions, defaultContextTokens, RuntimeModelId.Format(RuntimeIds.LlamaCpp, modelName));
        if (!budget.ExceedsBudget)
        {
            return;
        }

        var (_, capacity, reserved) = TurnPolicy.ResolveContextBudget(package, _contextBudgetOptions, defaultContextTokens);
        _logger.LogInformation(
            "Benchmark freeze refused project {ProjectId} item {ItemIndex}: estimated tokens {Estimated} over an effective budget of {Effective} (capacity {Capacity}, reserving {Reserved}, fixed overhead {FixedOverhead}).",
            project.Id,
            itemIndex,
            budget.EstimatedTokensAfter,
            budget.EffectiveBudgetTokens,
            capacity,
            reserved,
            budget.FixedOverheadTokens);
        var needed = budget.FixedOverheadTokens + budget.EstimatedTokensAfter;
        // Items are numbered from 1 where the project editor shows them; the stored index is 0-based.
        throw new BenchmarkValidationException(string.Create(CultureInfo.InvariantCulture,
                                                   $"Task item {itemIndex + 1}, the agent's system prompt and its {runtime.AllowedTools.Count} tool(s) need about {needed} tokens, ")
                                               + string.Create(CultureInfo.InvariantCulture,
                                                   $"which does not fit the project's {capacity}-token context window after reserving {reserved} output tokens and a safety margin. ")
                                               + "Raise the context window, lower the output budget, or choose an agent with fewer tools.");
    }

    /// <summary>
    ///     The verifying acquire, with the one failure the freeze path owns mapped to its declared 422.
    /// </summary>
    /// <remarks>
    ///     Verification sits on freeze rather than the catalog listing, so a model whose files no longer match its
    ///     registry entry lists happily and fails here. An unmapped <see cref="InstalledGgufSnapshotException" /> is in
    ///     neither <c>BenchmarkExceptionFilter.IsHandled</c> nor the endpoints' <see cref="KeyNotFoundException" />
    ///     clause, so it escapes as a 500 and, in a batch, kills every cell after it instead of rejecting one. The
    ///     store's own reason is logged, never returned.
    /// </remarks>
    private async Task<IBenchmarkInstalledModelLease> AcquireVerifiedAsync(string modelName, CancellationToken cancellationToken)
    {
        try
        {
            return await _installedModels.AcquireAsync(modelName, cancellationToken);
        }
        catch (InstalledGgufSnapshotException exception)
        {
            _logger.LogWarning(exception, "Benchmark freeze: installed model {ModelName} could not be verified.", modelName);
            throw new BenchmarkEligibilityException("The selected model could not be verified against its installed registry entry.", exception);
        }
    }

    /// <summary>Refuses a run whose KL-divergence base is a different model (see <see cref="BenchmarkKldBaseMatch" />).</summary>
    private async Task EnsureKldBaseMatchesAsync(BenchmarkProjectRecord project, string primaryModelName, CancellationToken cancellationToken)
    {
        if (project is not { FidelityEnabled: true, FidelityKldEnabled: true, FidelityKldBaseModelName: { Length: > 0 } baseModelName })
        {
            return;
        }

        if (await BenchmarkKldBaseMatch.DescribeMismatchAsync(_ggufModels, primaryModelName, baseModelName, cancellationToken) is { } mismatch)
        {
            throw new BenchmarkValidationException(mismatch);
        }
    }

    /// <summary>The request-shape rules a launch's budget override must pass; the project's own pin keeps only the project rule.</summary>
    /// <remarks>
    ///     The half-output rule exists because <c>DeferredLlamaServerChatClient.ClampToGenerationRoom</c> caps the wire
    ///     budget at half the room the round can generate into: 4096 under an output pin of 2048 would silently run as 1024,
    ///     and the sweep would compare a budget it never measured. Without an output pin the room is the context window.
    /// </remarks>
    private static void ValidateReasoningBudgetOverride(BenchmarkProjectRecord project, int budget)
    {
        if (budget is < ReasoningBudgets.MinTokens or > ReasoningBudgets.MaxTokens)
        {
            throw new BenchmarkValidationException(string.Create(CultureInfo.InvariantCulture,
                $"The reasoning budget override must be from {ReasoningBudgets.MinTokens} to {ReasoningBudgets.MaxTokens} tokens."));
        }

        BenchmarkProjectService.ValidateReasoningBudget(budget, project.MaxOutputTokens, project.ContextTokens);
        if (project.MaxOutputTokens is { } output && budget > output / 2)
        {
            throw new BenchmarkValidationException(string.Create(CultureInfo.InvariantCulture,
                                                       $"The reasoning budget override must be at most half the project's {output}-token output budget ({output / 2}), ")
                                                   + "or the node narrows it to that. Lower the override or unpin the project's output budget.");
        }

        // Unpinned output: the room is the window (a run's num_ctx is the project's context, and admission refuses a smaller
        // launch), so the ceiling is half of it. Only the static part: narrowing by each round's prompt shows as the applied budget.
        var windowCeiling = Math.Max(project.ContextTokens / 2, 1);
        if (budget > windowCeiling)
        {
            throw new BenchmarkValidationException(string.Create(CultureInfo.InvariantCulture,
                                                       $"The reasoning budget override must be at most half the project's {project.ContextTokens}-token context window ({windowCeiling}), ")
                                                   + "or the node narrows it to that. Each round can narrow it further by the size of its prompt; "
                                                   + "the run records the budget that actually applied.");
        }
    }

    private readonly record struct SnapshotKey(Guid ItemId, string Seed);

    private readonly record struct RepeatSampling(int RepeatIndex, BenchmarkSamplingSnapshotV1 Sampling);

    /// <summary>The sampling one repeat is frozen with.</summary>
    /// <remarks>
    ///     Throughput mode hands back the shared deterministic sampling untouched. Answer-variance mode advances the
    ///     seed by the repeat index off the same base seed and applies the requested temperature, so the runs of a
    ///     group differ in exactly one input — which is what makes the spread of answers attributable.
    /// </remarks>
    private static RepeatSampling SamplingFor(BenchmarkSamplingSnapshotV1 deterministic,
        BenchmarkRepeatMode mode,
        double temperature,
        int repeatIndex)
    {
        if (mode != BenchmarkRepeatMode.AnswerVariance)
        {
            return new RepeatSampling(repeatIndex, deterministic);
        }

        var baseSeed = SeedValue.TryParse(deterministic.SeedValue, out var parsed, out _) ? parsed ?? 0L : 0L;
        return new RepeatSampling(repeatIndex, deterministic with
        {
            Temperature = temperature,
            SeedValue = (baseSeed + repeatIndex).ToString(CultureInfo.InvariantCulture)
        });
    }

    /// <summary>
    ///     The temperature an answer-variance group samples at. Throughput mode never reads it, so a value carried on
    ///     a throughput request is ignored rather than refused — the two knobs are independent on the wire.
    /// </summary>
    private static double ResolveAnswerVarianceTemperature(BenchmarkRunStartRequest request)
    {
        if (request.RepeatMode != BenchmarkRepeatMode.AnswerVariance)
        {
            return 0d;
        }

        var temperature = request.AnswerVarianceTemperature ?? DefaultAnswerVarianceTemperature;
        if (temperature is <= 0d or > MaxAnswerVarianceTemperature)
        {
            throw new BenchmarkValidationException($"The answer-variance temperature must be above 0 and at most {MaxAnswerVarianceTemperature}.");
        }

        return temperature;
    }

    /// <summary>Warm-up is index 0 when requested; the measured repeats are always 1..N.</summary>
    private static IEnumerable<int> RepeatIndexes(int repeatCount, bool warmup) =>
        Enumerable.Range(warmup ? 0 : 1, repeatCount + (warmup ? 1 : 0));

    private static string GetApplicationVersion() =>
        typeof(BenchmarkRunFreezeService).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(BenchmarkRunFreezeService).Assembly.GetName().Version?.ToString()
        ?? "unknown";

    /// <summary>
    ///     One leaf task item, resolved: the prompt a run of it is asked, the agent runtime that prompt resolved to,
    ///     the dependency set captured from that resolution, and the guard that re-checks the set at commit.
    /// </summary>
    /// <remarks>One per item, because the task text is the resolver's retrieval query.</remarks>
    private sealed record FrozenTaskItem
    {
        public required BenchmarkTaskItemRecord Item { get; init; }

        public required string CoreTask { get; init; }

        public required ResolvedAgentRuntime Eligible { get; init; }

        public required FreezeCommitGuard Guard { get; init; }

        public required BenchmarkFreezeDependencySetV1 Dependencies { get; init; }
    }

    private sealed class FreezeCommitGuard : IBenchmarkFreezeCommitGuard
    {
        private readonly IBenchmarkFreezeDependencyService _dependencies;
        private readonly BenchmarkFreezeDependencySetV1 _expected;
        private readonly Guid _agentDefinitionId;
        private readonly ResolvedAgentRuntime _runtime;
        private readonly string _primaryModelName;
        private readonly string? _judgeModelName;

        public FreezeCommitGuard(IBenchmarkFreezeDependencyService dependencies,
            BenchmarkFreezeDependencySetV1 expected,
            Guid agentDefinitionId,
            ResolvedAgentRuntime runtime,
            string primaryModelName,
            string? judgeModelName)
        {
            _dependencies = dependencies;
            _expected = expected;
            _agentDefinitionId = agentDefinitionId;
            _runtime = runtime;
            _primaryModelName = primaryModelName;
            _judgeModelName = judgeModelName;
        }

        public async Task<bool> IsCurrentAsync(CancellationToken cancellationToken)
        {
            try
            {
                var current = await _dependencies.CaptureAsync(_agentDefinitionId, _runtime, _primaryModelName, _judgeModelName, cancellationToken);
                return current == _expected;
            }
            catch (BenchmarkEligibilityException)
            {
                return false;
            }
        }
    }
}
