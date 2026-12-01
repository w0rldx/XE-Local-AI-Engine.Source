namespace XE_Local_AI_Engine.Client.Services.Models.Implementation;

using XE_Local_AI_Engine.Client.Services.CloudProviders;
using XE_Local_AI_Engine.Client.Services.ExternalProviders;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <inheritdoc />
internal sealed class LocalModelDetailsResolver : ILocalModelDetailsResolver
{
    private readonly ICloudModelResolver _cloudModelResolver;
    private readonly IGgufModelStore _ggufModelStore;
    private readonly ILogger<LocalModelDetailsResolver> _logger;
    private readonly IModelTrustResolver _modelTrustResolver;
    private readonly ILocalModelProviderResolver _providerResolver;
    private readonly InferenceRuntimeRegistry _runtimes;

    public LocalModelDetailsResolver(ILocalModelProviderResolver providerResolver,
        IGgufModelStore ggufModelStore,
        ICloudModelResolver cloudModelResolver,
        IModelTrustResolver modelTrustResolver,
        InferenceRuntimeRegistry runtimes,
        ILogger<LocalModelDetailsResolver> logger)
    {
        ArgumentNullException.ThrowIfNull(runtimes);
        _runtimes = runtimes;
        ArgumentNullException.ThrowIfNull(cloudModelResolver);
        ArgumentNullException.ThrowIfNull(ggufModelStore);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(modelTrustResolver);
        ArgumentNullException.ThrowIfNull(providerResolver);
        _cloudModelResolver = cloudModelResolver;
        _ggufModelStore = ggufModelStore;
        _logger = logger;
        _modelTrustResolver = modelTrustResolver;
        _providerResolver = providerResolver;
    }

    public async Task<LocalModelDetailsResolution> ResolveAsync(string modelName, CancellationToken cancellationToken = default)
    {
        // An external OpenAI-compatible model has no local runtime to probe, but it has ONE detail the chat context meter needs: the
        // operator-declared context window. Template, system prompt and license stay null; a gone registration 404s.
        if (ExternalModelId.HasExternalScheme(modelName))
        {
            var registration = await _modelTrustResolver.FindExternalAsync(modelName, cancellationToken);
            return registration is null
                ? new LocalModelDetailsResolution.NoLocalDetails()
                : new LocalModelDetailsResolution.External(registration);
        }

        // A cloud id (Codex, an Azure Foundry deployment) is NOT a local model and probing /api/show for it 500s. Template and license
        // are local-runtime concepts; its one detail is the declared window. An id with no known window 404s.
        if (await _cloudModelResolver.IsCloudModelAsync(modelName, cancellationToken))
        {
            var window = await _cloudModelResolver.ResolveContextWindowAsync(modelName, cancellationToken);
            return window is null
                ? new LocalModelDetailsResolution.NoLocalDetails()
                : new LocalModelDetailsResolution.Cloud(window.ContextTokens);
        }

        // A llama.cpp routing id has GGUF details; another runtime's model has its launched window; a stale id has none.
        if (!_runtimes.TryFindForModel(modelName, out var runtime, out var artifactKey))
        {
            return new LocalModelDetailsResolution.NoLocalDetails();
        }

        if (runtime.RuntimeId == RuntimeIds.LlamaCpp)
        {
            return await ResolveGgufAsync(modelName, artifactKey, cancellationToken);
        }

        return await runtime.Get<IRuntimeServing>().GetBehaviourAsync(artifactKey, cancellationToken) is { } behaviour
            ? new LocalModelDetailsResolution.Runtime
            {
                ContextLength = behaviour.MaxContextTokens
            }
            : new LocalModelDetailsResolution.NoLocalDetails();
    }

    // Details for a llama.cpp-served GGUF come from the installed-model registry, by artifact key. A model that is not in that registry
    // (one removed on disk) has no details.
    private async Task<LocalModelDetailsResolution> ResolveGgufAsync(string modelName, string artifactKey, CancellationToken cancellationToken)
    {
        var installed = await _ggufModelStore.ListInstalledModelsAsync(cancellationToken);
        var descriptor = installed.FirstOrDefault(model => string.Equals(model.ModelName, artifactKey, StringComparison.OrdinalIgnoreCase));
        if (descriptor is null)
        {
            return new LocalModelDetailsResolution.NoLocalDetails();
        }

        var runtimeInfo = await ResolveRuntimeInfoOrNullAsync(modelName, cancellationToken);
        return new LocalModelDetailsResolution.Gguf(descriptor,
            runtimeInfo is { EffectiveContextTokens: > 0 } info ? info.EffectiveContextTokens : null,
            runtimeInfo?.ExpertsOffloaded);
    }

    // Best-effort: what the running llama.cpp chat process loaded (null when none is warm or the runtime does not report it).
    // Never fails the details response — the meter simply falls back to MaxContextTokens.
    private async Task<LocalModelRuntimeInfo?> ResolveRuntimeInfoOrNullAsync(string modelName, CancellationToken cancellationToken)
    {
        try
        {
            var provider = _providerResolver.ResolveProvider(EngineRuntimeModelProvider.Name);
            return await provider.GetRuntimeInfoAsync(modelName, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogDebug(exception, "Effective context window could not be resolved for '{ModelName}'.", modelName);
            return null;
        }
    }
}
