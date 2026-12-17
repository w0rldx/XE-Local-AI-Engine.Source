namespace XE_Local_AI_Engine.Client.Services.Swarms;

using System.Globalization;
using XE_Local_AI_Engine.Client.Persistence;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Chat;
using XE_Local_AI_Engine.Client.Services.CloudProviders;
using XE_Local_AI_Engine.Client.Services.ExternalProviders;
using XE_Local_AI_Engine.Client.Services.Models;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Options;

public sealed class SwarmBindings
{
    private readonly InferenceRuntimeRegistry _runtimes;
    private readonly IAgentDefinitionStore _agents;
    private readonly IGgufModelStore _models;
    private readonly IModelTrustResolver _trust;
    private readonly ILocalModelProviderResolver _providers;
    private readonly IModelClassificationStore _classifications;
    private readonly IModelCapabilityResolver _capabilities;
    private readonly LlamaServerExternalEndpointOptions _attached;

    public SwarmBindings(IAgentDefinitionStore agents, IGgufModelStore models, IModelTrustResolver trust,
        ILocalModelProviderResolver providers, IModelClassificationStore classifications, IModelCapabilityResolver capabilities,
        LlamaServerExternalEndpointOptions attached, InferenceRuntimeRegistry runtimes)
    {
        ArgumentNullException.ThrowIfNull(agents);
        ArgumentNullException.ThrowIfNull(models);
        ArgumentNullException.ThrowIfNull(trust);
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(classifications);
        ArgumentNullException.ThrowIfNull(capabilities);
        ArgumentNullException.ThrowIfNull(attached);
        ArgumentNullException.ThrowIfNull(runtimes);
        _runtimes = runtimes;
        _attached = attached;
        _agents = agents;
        _models = models;
        _trust = trust;
        _providers = providers;
        _classifications = classifications;
        _capabilities = capabilities;
    }

    internal static string Model(SwarmState state, SwarmParticipant member) =>
        member.Model ?? state.Model;

    internal readonly record struct ModelBinding(ModelCapabilitySnapshot Capabilities, string? Fingerprint);

    internal async Task<ModelBinding> ModelAsync(string model, CancellationToken cancellationToken)
    {
        var fingerprint = await ValidateModelAsync(model, cancellationToken);
        var capabilities = await _capabilities.ResolveAsync(model, cancellationToken);
        if (capabilities.IsCloud)
        {
            throw new SwarmValidationException("The selected model must run on this node.");
        }

        return new ModelBinding(capabilities, fingerprint);
    }

    private async Task<string?> ValidateModelAsync(string model, CancellationToken cancellationToken)
    {
        if (StaleModelReference.IsStale(model, _trust) || !_runtimes.TryFindForModel(model, out var runtime, out var key))
        {
            throw new SwarmValidationException("Select an available managed model.");
        }

        switch (runtime.RuntimeId)
        {
            case RuntimeIds.LlamaCpp:
                if (_attached.Resolve(key, ModelRole.Chat) is not null
                    || !await NodeLocalModelGate.RoutesToLocalEngineAsync(model, _trust, _providers, cancellationToken)
                    || await _models.ReadInstalledModelAsync(key, cancellationToken) is not { IsAvailable: true } installed
                    || !LocalGgufModelKindClassifier.IsChatModel(key, await _classifications.GetByNameAsync(key, cancellationToken), installed.DecisionType))
                {
                    throw new SwarmValidationException("Select an installed node-managed llama.cpp chat model.");
                }

                return installed.ModelContentFingerprint;
            case RuntimeIds.Vllm:
                if (await _trust.ResolveAsync(model, cancellationToken) != ModelTrustLocality.Local
                    || !runtime.TryGet<IRuntimeVerification>(out var verification)
                    || await verification.GetAsync(key, cancellationToken) is not { Verified: true, Running: false, VerifiedAtUtc: { } verified }
                    || await runtime.Get<IRuntimeServing>().GetBehaviourAsync(key, cancellationToken) is not { Offerable: true, MaxContextTokens: > 0 })
                {
                    throw new SwarmValidationException("Verify this managed vLLM model before selecting it.");
                }

                return verified.UtcTicks.ToString(CultureInfo.InvariantCulture);
            default:
                throw new SwarmValidationException("This runtime cannot serve workspace participants.");
        }
    }

    internal async Task<AgentDefinitionRecord> DefinitionAsync(Guid definitionId, int? version, string? model, CancellationToken cancellationToken)
    {
        var definition = await _agents.GetByIdAsync(definitionId, cancellationToken);
        if (definition is null || definition.Kind != AgentDefinitionKind.Single || (version.HasValue && definition.Version != version.Value))
        {
            throw new SwarmValidationException("A saved participant is missing, changed or is an orchestrator. Select a current single agent.");
        }

        if (model is not null && !string.IsNullOrWhiteSpace(definition.ModelProfile) && !string.Equals(definition.ModelProfile, model, StringComparison.Ordinal))
        {
            throw new SwarmValidationException("A participant is pinned to a different model.");
        }

        return definition;
    }

    // Admission and the write transaction must pin exactly the same participants, including indirect inputs and history.
    internal static IEnumerable<SwarmParticipant> Participants(SwarmState state, SwarmTask? task, SwarmAccess? stepAccess = null)
    {
        if (task is null)
        {
            return state.Participants.Where(member => !member.Retired);
        }

        // Archived inputs retain their authors in Access. Yield clears the task before the step is committed.
        var participants = new HashSet<Guid>(task.Access?.Authors ?? stepAccess?.Authors ?? []);
        if (!SwarmAssignments.Authorized(state, task, participantIds: participants))
        {
            throw new SwarmConflictException("The assignment is no longer authorized for this attempt.");
        }

        return state.Participants.Where(member => participants.Contains(member.Id));
    }

    internal async Task RevalidateAsync(SwarmState state, SwarmTask? task, CancellationToken cancellationToken)
    {
        foreach (var group in Participants(state, task).GroupBy(member => Model(state, member), StringComparer.Ordinal))
        {
            var current = await ValidateModelAsync(group.Key, cancellationToken);
            if (group.Any(member => member.Model is not null && member.ModelFingerprint != current))
            {
                throw new SwarmValidationException("The selected model has changed. Check its current verification.");
            }

            foreach (var member in group.DistinctBy(item => KeyValuePair.Create(item.DefinitionId, item.DefinitionVersion)))
            {
                _ = await DefinitionAsync(member.DefinitionId, member.DefinitionVersion, group.Key, cancellationToken);
            }
        }
    }
}
