namespace XE_Local_AI_Engine.Client.Services.Swarms;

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

    internal static string Model(SwarmState state, SwarmParticipant member) => member.Model ?? state.Model;

    internal readonly record struct ModelBinding(ModelCapabilitySnapshot Capabilities, string? Fingerprint);

    internal async Task<ModelBinding> ModelAsync(string model, CancellationToken cancellationToken)
    {
        if (StaleModelReference.IsStale(model, _trust) || !_runtimes.TryFindForModel(model, out var runtime, out var key))
        {
            throw new SwarmValidationException("Select an available managed model.");
        }

        string? fingerprint;
        switch (runtime.RuntimeId)
        {
            case RuntimeIds.LlamaCpp:
                if (_attached.Resolve(key, ModelRole.Chat) is not null
                    || !await NodeLocalModelGate.IsInstalledNodeLocalLlamaModelAsync(model, _models, _trust, _providers, cancellationToken)
                    || !LocalGgufModelKindClassifier.IsChatModel(key, await _classifications.GetByNameAsync(key, cancellationToken),
                        await LocalGgufModelKindClassifier.ReadDecisionTypeAsync(_models, key, cancellationToken)))
                {
                    throw new SwarmValidationException("Select an installed node-managed llama.cpp chat model.");
                }

                var installed = await _models.ListInstalledModelsAsync(cancellationToken);
                fingerprint = installed.FirstOrDefault(entry => entry.ModelName == key)?.ModelContentFingerprint;
                break;
            case RuntimeIds.Vllm:
                if (await _trust.ResolveAsync(model, cancellationToken) != ModelTrustLocality.Local
                    || !runtime.TryGet<IRuntimeVerification>(out var verification)
                    || await verification.GetAsync(key, cancellationToken) is not { Verified: true, Running: false, VerifiedAtUtc: { } verified }
                    || await runtime.Get<IRuntimeServing>().GetBehaviourAsync(key, cancellationToken) is not { Offerable: true, MaxContextTokens: > 0 })
                {
                    throw new SwarmValidationException("Verify this managed vLLM model before selecting it.");
                }

                fingerprint = verified.UtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture);
                break;
            default:
                throw new SwarmValidationException("This runtime cannot serve workspace participants.");
        }

        var capabilities = await _capabilities.ResolveAsync(model, cancellationToken);
        if (capabilities.IsCloud)
        {
            throw new SwarmValidationException("The selected model must run on this node.");
        }

        return new ModelBinding(capabilities, fingerprint);
    }

    internal async Task<AgentDefinitionRecord> DefinitionAsync(Guid definitionId, int? version, string model, CancellationToken cancellationToken)
    {
        var definition = await _agents.GetByIdAsync(definitionId, cancellationToken);
        if (definition is null || definition.Kind != AgentDefinitionKind.Single || (version.HasValue && definition.Version != version.Value))
        {
            throw new SwarmValidationException("A saved participant is missing, changed or is an orchestrator. Select a current single agent.");
        }

        if (!string.IsNullOrWhiteSpace(definition.ModelProfile) && !string.Equals(definition.ModelProfile, model, StringComparison.Ordinal))
        {
            throw new SwarmValidationException("A participant is pinned to a different model.");
        }

        return definition;
    }

    internal async Task RevalidateAsync(SwarmState state, CancellationToken cancellationToken)
    {
        foreach (var group in state.Participants.Where(member => !member.Retired).GroupBy(member => Model(state, member), StringComparer.Ordinal))
        {
            var (_, current) = await ModelAsync(group.Key, cancellationToken);
            if (group.Any(member => member.Model is not null && member.ModelFingerprint != current))
            {
                throw new SwarmValidationException("The selected model has changed. Check its current verification.");
            }

            foreach (var member in group.DistinctBy(item => item.DefinitionId))
            {
                _ = await DefinitionAsync(member.DefinitionId, member.DefinitionVersion, group.Key, cancellationToken);
            }
        }
    }
}
