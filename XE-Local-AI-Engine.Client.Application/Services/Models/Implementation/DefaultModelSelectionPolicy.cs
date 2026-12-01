namespace XE_Local_AI_Engine.Client.Services.Models.Implementation;

using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.CloudProviders;
using XE_Local_AI_Engine.Client.Services.ExternalProviders;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Client.Services.Validation;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

internal sealed class DefaultModelSelectionPolicy
{
    private readonly IGgufModelStore _ggufModelStore;
    private readonly ICloudModelResolver _cloudModelResolver;
    private readonly IActiveCloudChatClientFactory _activeCloudChatClientFactory;
    private readonly ModelNameValidator _modelNameValidator;
    private readonly IModelTrustResolver _modelTrustResolver;
    private readonly IServiceScopeFactory _scopeFactory;

    public DefaultModelSelectionPolicy(IGgufModelStore ggufModelStore,
        ICloudModelResolver cloudModelResolver,
        IActiveCloudChatClientFactory activeCloudChatClientFactory,
        ModelNameValidator modelNameValidator,
        IModelTrustResolver modelTrustResolver,
        IServiceScopeFactory scopeFactory)
    {
        _ggufModelStore = ggufModelStore;
        _cloudModelResolver = cloudModelResolver;
        _activeCloudChatClientFactory = activeCloudChatClientFactory;
        _modelNameValidator = modelNameValidator;
        _modelTrustResolver = modelTrustResolver;
        _scopeFactory = scopeFactory;
    }

    public async Task<DefaultModelSelectionValidation?> ValidateAsync(string? modelName,
        LocalModelSelectionPolicy policy,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(modelName))
        {
            return new()
            {
                FailureCode = LocalModelAdministrationFailureCodes.InvalidModelName,
                DisplayMessage = "Model name is required."
            };
        }

        var canonicalName = modelName.Trim();
        var validationError = _modelNameValidator.GetValidationError(canonicalName);
        if (validationError is not null)
        {
            return new()
            {
                FailureCode = LocalModelAdministrationFailureCodes.InvalidModelName,
                DisplayMessage = validationError
            };
        }

        // A bare name that is no cloud model is an id from before routing ids: refused in the shared words, before the
        // installed gate, never stored.
        if (StaleModelReference.IsStale(canonicalName, _modelTrustResolver))
        {
            return new()
            {
                FailureCode = LocalModelAdministrationFailureCodes.InvalidModelName,
                DisplayMessage = StaleModelReference.Describe("the node default", canonicalName)
            };
        }

        // A llama.cpp routing id names its GGUF by artifact key; every GGUF-store and classification read below takes that key.
        var llamaKey = RuntimeModelId.TryParse(canonicalName, out var runtimeId, out var artifactKey)
                       && string.Equals(runtimeId, RuntimeIds.LlamaCpp, StringComparison.Ordinal)
            ? artifactKey
            : null;
        if (policy == LocalModelSelectionPolicy.InstalledLocalOnly
            && (llamaKey is null || !await _ggufModelStore.ExistsAsync(llamaKey, cancellationToken)))
        {
            return new()
            {
                FailureCode = LocalModelAdministrationFailureCodes.ModelNotInstalled,
                DisplayMessage = "The requested local model is not installed."
            };
        }

        // The default serves chat, so an embedder, reranker, drafter or decision model is refused by the same rule the
        // dataset, benchmark and workflow gates use. The classification store is scoped; this policy is a singleton.
        var kindName = llamaKey ?? canonicalName;
        await using var scope = _scopeFactory.CreateAsyncScope();
        var classification = await scope.ServiceProvider.GetRequiredService<IModelClassificationStore>()
                                        .GetByNameAsync(kindName, cancellationToken);
        var decisionType = await LocalGgufModelKindClassifier.ReadDecisionTypeAsync(_ggufModelStore, kindName, cancellationToken);
        if (!LocalGgufModelKindClassifier.IsChatModel(kindName, classification, decisionType))
        {
            return new()
            {
                FailureCode = LocalModelAdministrationFailureCodes.ModelKindNotChat,
                DisplayMessage = "The requested model is not a chat model (an embedder, reranker, draft or decision model cannot be the default)."
            };
        }

        return null;
    }

    public async Task InvalidateCacheForTransitionAsync(string? previousModelName,
        string? selectedModelName,
        CancellationToken cancellationToken)
    {
        if (await _cloudModelResolver.IsCloudModelAsync(previousModelName, cancellationToken)
            || await _cloudModelResolver.IsCloudModelAsync(selectedModelName, cancellationToken))
        {
            _activeCloudChatClientFactory.InvalidateSelectionCache();
        }
    }
}
