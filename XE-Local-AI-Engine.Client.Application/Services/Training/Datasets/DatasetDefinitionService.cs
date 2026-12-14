namespace XE_Local_AI_Engine.Client.Services.Training.Datasets;

using System.Globalization;
using System.Text.Json;
using XE_Local_AI_Engine.AI.Agent.Tools;
using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Chat;
using XE_Local_AI_Engine.Client.Services.CloudProviders;
using XE_Local_AI_Engine.Client.Services.ExternalProviders;
using XE_Local_AI_Engine.Client.Services.Models;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

public interface IDatasetDefinitionService
{
    Task<TrainingDefinitionRecord> CreateAsync(DatasetDefinitionDraft draft, CancellationToken cancellationToken = default);

    Task<TrainingDefinitionRecord> UpdateAsync(Guid definitionId, long expectedVersion, DatasetDefinitionDraft draft, CancellationToken cancellationToken = default);

    /// <exception cref="TrainingNotFoundException">No definition carries <paramref name="definitionId" />.</exception>
    Task<TrainingDefinitionRecord> GetAsync(Guid definitionId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<TrainingDefinitionRecord>> ListAsync(CancellationToken cancellationToken = default);

    Task DeleteAsync(Guid definitionId, long expectedVersion, CancellationToken cancellationToken = default);
}

/// <summary>
///     Dataset definition CRUD: validates the body, then embeds a tool-schema snapshot taken from the live catalog
///     with the definition's OWN approval compose.
/// </summary>
/// <remarks>
///     The offer provider never consults <see cref="IToolApprovalPolicy" /> — each caller does, the
///     <c>OrchestrationResolver.ProjectAllowedToolsAsync</c> pattern — so this service performs its own. An edit
///     bumps <c>DefinitionVersion</c>, which is what a generated dataset pins.
/// </remarks>
public sealed class DatasetDefinitionService : IDatasetDefinitionService
{
    private const int MaxTargetSampleCount = 2000;

    private readonly IToolApprovalPolicy _approvalPolicy;
    private readonly IModelCapabilityResolver _capabilityResolver;
    private readonly IModelClassificationStore _classifications;
    private readonly IGgufModelStore _ggufModels;
    private readonly ILocalToolOfferProvider _offerProvider;
    private readonly ILocalModelProviderResolver _providers;
    private readonly ITrainingDatasetStore _store;
    private readonly IModelTrustResolver _trust;

    public DatasetDefinitionService(ITrainingDatasetStore store,
        ILocalToolOfferProvider offerProvider,
        IToolApprovalPolicy approvalPolicy,
        IModelCapabilityResolver capabilityResolver,
        IModelClassificationStore classifications,
        IGgufModelStore ggufModels,
        IModelTrustResolver trust,
        ILocalModelProviderResolver providers)
    {
        ArgumentNullException.ThrowIfNull(providers);
        _providers = providers;
        ArgumentNullException.ThrowIfNull(trust);
        _trust = trust;
        ArgumentNullException.ThrowIfNull(approvalPolicy);
        ArgumentNullException.ThrowIfNull(capabilityResolver);
        ArgumentNullException.ThrowIfNull(classifications);
        ArgumentNullException.ThrowIfNull(ggufModels);
        ArgumentNullException.ThrowIfNull(offerProvider);
        ArgumentNullException.ThrowIfNull(store);
        _approvalPolicy = approvalPolicy;
        _capabilityResolver = capabilityResolver;
        _classifications = classifications;
        _ggufModels = ggufModels;
        _offerProvider = offerProvider;
        _store = store;
    }

    public async Task<TrainingDefinitionRecord> CreateAsync(DatasetDefinitionDraft draft, CancellationToken cancellationToken = default)
    {
        var input = await BuildInputAsync(draft, cancellationToken);
        return await _store.CreateDefinitionAsync(input, cancellationToken);
    }

    public async Task<TrainingDefinitionRecord> UpdateAsync(Guid definitionId,
        long expectedVersion,
        DatasetDefinitionDraft draft,
        CancellationToken cancellationToken = default)
    {
        var input = await BuildInputAsync(draft, cancellationToken);
        return await _store.UpdateDefinitionAsync(definitionId, expectedVersion, input, cancellationToken);
    }

    public async Task<TrainingDefinitionRecord> GetAsync(Guid definitionId, CancellationToken cancellationToken = default) =>
        await _store.GetDefinitionAsync(definitionId, cancellationToken) ?? throw new TrainingNotFoundException("The dataset definition was not found.");

    public Task<IReadOnlyList<TrainingDefinitionRecord>> ListAsync(CancellationToken cancellationToken = default) =>
        _store.ListDefinitionsAsync(cancellationToken);

    public Task DeleteAsync(Guid definitionId, long expectedVersion, CancellationToken cancellationToken = default) =>
        _store.DeleteDefinitionAsync(definitionId, expectedVersion, cancellationToken);

    /// <summary>What a consumer of an unpinned dataset is told.</summary>
    /// <remarks>
    ///     Operator-facing: there is no honest way to generate or evaluate against a body that was never recorded,
    ///     and reading the LIVE definition instead is exactly the silent re-shaping the pin exists to prevent.
    /// </remarks>
    public const string UnpinnedDatasetReason =
        "This dataset was created before its definition was pinned, so the definition it was generated from is unknown. Re-create the dataset.";

    /// <summary>
    ///     Reads the definition body a dataset PINNED at creation, or <see langword="null" /> when it predates pinning.
    ///     Every consumer of a dataset's definition goes through here rather than through the live definition row.
    /// </summary>
    public static DatasetDefinitionBodyV1? ReadPinnedBody(TrainingDatasetRecord dataset)
    {
        ArgumentNullException.ThrowIfNull(dataset);
        return dataset.DefinitionJson is { IsEmpty: false } body ? ReadBody(body) : null;
    }

    /// <summary>Reads a persisted definition body. Throws <see cref="TrainingValidationException" /> on an unreadable payload.</summary>
    public static DatasetDefinitionBodyV1 ReadBody(ReadOnlyMemory<byte> definitionJson)
    {
        try
        {
            return JsonSerializer.Deserialize<DatasetDefinitionBodyV1>(definitionJson.Span, TrainingJson.Options)
                   ?? throw new TrainingValidationException("The dataset definition body is empty.");
        }
        catch (JsonException exception)
        {
            throw new TrainingValidationException($"The dataset definition body is not valid JSON: {exception.Message}", exception);
        }
    }

    private async Task<TrainingDefinitionInput> BuildInputAsync(DatasetDefinitionDraft draft, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(draft);
        if (draft.Body is null)
        {
            throw new TrainingValidationException("A dataset definition requires a body.");
        }

        Validate(draft.Body);
        await EnsureTextGenerationModelAsync(draft.Body.TeacherModelName, "teacher", cancellationToken);
        if (draft.Body.CriticEnabled && draft.Body.CriticModelName is { } criticModelName)
        {
            await EnsureTextGenerationModelAsync(criticModelName, "critic", cancellationToken);
        }

        // The generation run refuses this pairing; refusing it here keeps a definition that can never generate from being saved.
        if (draft.Body.TeacherOutputMode == TeacherOutputMode.Constrained
            && (await _capabilityResolver.ResolveAsync(draft.Body.TeacherModelName, cancellationToken)).SupportsThinking)
        {
            throw new TrainingValidationException(StructuredAgentRunner.ReasoningTeacherInConstrainedModeMessage(draft.Body.TeacherModelName));
        }

        var snapshot = await SnapshotToolsAsync(draft.Body, cancellationToken);
        var body = draft.Body with
        {
            SchemaVersion = 1,
            Tools = snapshot
        };
        return new TrainingDefinitionInput
        {
            Name = draft.Name,
            Kind = TrainingDatasetKind.ToolCalling,
            DefinitionJson = JsonSerializer.SerializeToUtf8Bytes(body, TrainingJson.Options)
        };
    }

    /// <summary>A reranker, embedder or decision model can only fail at generation, so it is refused at save, as the benchmark side does.</summary>
    private async Task EnsureTextGenerationModelAsync(string modelName, string role, CancellationToken cancellationToken)
    {
        // First: a bare key would classify as its GGUF here and save an id that can never run.
        await TrainingModelEligibility.EnsureNotStaleAsync(modelName, $"Re-select the {role} model.", _trust, _providers.DefaultProvider, cancellationToken);

        // A llama.cpp routing id is classified by its GGUF's artifact key, the name the classification store and the registry hold.
        var kindName = RuntimeModelId.TryParse(modelName, out var runtimeId, out var artifactKey)
                       && string.Equals(runtimeId, RuntimeIds.LlamaCpp, StringComparison.Ordinal)
            ? artifactKey
            : modelName;
        var classification = await _classifications.GetByNameAsync(kindName, cancellationToken);
        var decisionType = await LocalGgufModelKindClassifier.ReadDecisionTypeAsync(_ggufModels, kindName, cancellationToken);
        if (!LocalGgufModelKindClassifier.IsChatModel(kindName, classification, decisionType))
        {
            throw new TrainingValidationException($"'{modelName}' is not a text-generation model (a reranker, embedder, draft or decision model cannot be the {role}).");
        }
    }

    private static void Validate(DatasetDefinitionBodyV1 body)
    {
        if (string.IsNullOrWhiteSpace(body.TeacherModelName))
        {
            throw new TrainingValidationException("A dataset definition requires a node-local teacher model.");
        }

        if (!Enum.IsDefined(body.TeacherOutputMode))
        {
            throw new TrainingValidationException("The teacher output mode must be Constrained or ValidateAfter.");
        }

        if (body.HoldoutFraction is < DatasetDefinitionBodyV1.MinHoldoutFraction or > DatasetDefinitionBodyV1.MaxHoldoutFraction)
        {
            throw new TrainingValidationException("The hold-out fraction must be between 0.05 and 0.30.");
        }

        if (body.Temperature is < 0f or > 2f)
        {
            throw new TrainingValidationException("The teacher temperature must be between 0 and 2.");
        }

        ValidateSampleKinds(body.SampleKinds);

        if (body.BaseSeed is { } seed && !long.TryParse(seed, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
        {
            throw new TrainingValidationException("The base seed must be a 64-bit integer carried as a string.");
        }

        if (body.CriticEnabled && string.IsNullOrWhiteSpace(body.CriticModelName))
        {
            throw new TrainingValidationException("A critic-enabled definition requires a node-local critic model.");
        }
    }

    internal static void ValidateSampleKinds(IReadOnlyList<DatasetSampleKindTargetV1> kinds)
    {
        if (kinds is null or { Count: 0 })
        {
            throw new TrainingValidationException("A dataset definition requires at least one sample kind.");
        }

        long total = 0;
        foreach (var kind in kinds)
        {
            if (kind is null || string.IsNullOrWhiteSpace(kind.Kind) || kind.Kind.Length > 64)
            {
                throw new TrainingValidationException("A sample kind must be a non-empty name of at most 64 characters.");
            }

            if (kind.Count < 1)
            {
                throw new TrainingValidationException("A sample kind target count must be positive.");
            }

            total += kind.Count;
        }

        if (total > MaxTargetSampleCount)
        {
            throw new TrainingValidationException($"A dataset definition may target at most {MaxTargetSampleCount} samples.");
        }

        if (kinds.Select(kind => new
            {
                kind.Kind,
                kind.Label
            }).Distinct().Count() != kinds.Count)
        {
            throw new TrainingValidationException("Sample kinds must be unique per label.");
        }
    }

    private async Task<IReadOnlyList<DatasetToolSnapshotV1>> SnapshotToolsAsync(DatasetDefinitionBodyV1 body, CancellationToken cancellationToken)
    {
        var requested = body.Tools.Select(tool => tool.Name).Where(name => !string.IsNullOrWhiteSpace(name)).ToHashSet(StringComparer.Ordinal);
        if (requested.Count == 0)
        {
            return [];
        }

        // The teacher is always node-local (invariant #5), so the offer is taken with isCloudModel: false.
        var offered = await _offerProvider.GetOfferedToolsAsync(body.TeacherModelName, isCloudModel: false, cancellationToken: cancellationToken);
        var byName = offered.ToDictionary(tool => tool.Name, StringComparer.Ordinal);
        var missing = requested.Where(name => !byName.ContainsKey(name)).Order(StringComparer.Ordinal).ToArray();
        if (missing.Length > 0)
        {
            throw new TrainingValidationException($"The tool catalog does not offer: {string.Join(", ", missing)}.");
        }

        var snapshot = requested.Order(StringComparer.Ordinal)
                                .Select(name => byName[name])
                                .Select(tool => new DatasetToolSnapshotV1(tool.Name,
                                    tool.Description,
                                    tool.ParameterSchema,
                                    _approvalPolicy.RequiresApproval(tool.Name, tool.Category, tool.RequiresApproval),
                                    tool.Category))
                                .ToArray();

        // A schema evaluation cannot send would fail every evaluation request and train a tool block nothing can offer.
        return ToolSchemaWireCheck.RefusalOrNull(snapshot) is { } refusal ? throw new TrainingValidationException(refusal) : snapshot;
    }
}
