namespace XE_Local_AI_Engine.Client.Endpoints.LocalModels.V1;

using FastEndpoints;
using XE_Local_AI_Engine.Client.Endpoints.Common;
using XE_Local_AI_Engine.Client.Services.Auth;
using XE_Local_AI_Engine.Client.Services.ExternalProviders;
using XE_Local_AI_Engine.Client.Services.Models;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

public sealed class SelectLocalModelEndpoint : Endpoint<SelectLocalModelRequest, SelectLocalModelResponse>
{
    private readonly ILocalModelAdministrationService _administrationService;
    private readonly IModelTrustResolver _modelTrustResolver;
    private readonly InferenceRuntimeRegistry _runtimes;

    public SelectLocalModelEndpoint(ILocalModelAdministrationService administrationService,
        IModelTrustResolver modelTrustResolver,
        InferenceRuntimeRegistry runtimes)
    {
        ArgumentNullException.ThrowIfNull(administrationService);
        ArgumentNullException.ThrowIfNull(modelTrustResolver);
        ArgumentNullException.ThrowIfNull(runtimes);
        _administrationService = administrationService;
        _modelTrustResolver = modelTrustResolver;
        _runtimes = runtimes;
    }

    public override void Configure()
    {
        Post(LocalApiRoutes.LocalModels.Select);
        Policies(NodeAuthorizationPolicies.Operator);
    }

    public override async Task HandleAsync(SelectLocalModelRequest req, CancellationToken ct)
    {
        if (!await ValidateExternalRegistrationAsync(req.ModelName, ct) || !await ValidateOfferedAsync(req.ModelName, ct))
        {
            return;
        }

        var result = await _administrationService
            .SelectDefaultAsync(req.ModelName, LocalModelSelectionPolicy.ConfiguredModel, ct);
        if (!result.Succeeded)
        {
            AddError(result.DisplayMessage ?? "The model cannot be selected as the default.");
            await Send.ErrorsAsync(cancellation: ct);
            return;
        }

        await Send.OkAsync(new SelectLocalModelResponse
        {
            SelectedModelName = result.SelectedModelName
        }, ct);
    }

    /// <summary>
    ///     Refuses an <c>ext:</c> id that no configured connection actually serves.
    /// </summary>
    /// <remarks>
    ///     A well-formed id whose registration is gone passes the name validator — the grammar is all that check knows
    ///     — and storing it would make it the node default, from which every chat turn would fail to route with no
    ///     explanation. The reconciliation pass clears such a default at startup; this stops one being written at all.
    ///     Only external ids are checked here: an unknown id under any OTHER provider is a legitimate selection (a
    ///     model still downloading), and this endpoint does not verify installation.
    /// </remarks>
    private async Task<bool> ValidateExternalRegistrationAsync(string? modelName, CancellationToken ct)
    {
        if (!ExternalModelId.HasExternalScheme(modelName))
        {
            return true;
        }

        var registration = await _modelTrustResolver.FindExternalAsync(modelName, ct);
        if (registration is not null)
        {
            return true;
        }

        AddError("No external connection registers that model. Refresh the model list and select it again.");
        await Send.ErrorsAsync(cancellation: ct);
        return false;
    }

    /// <summary>Refuses a model of a runtime that offers a model only once it is verified (vLLM) while that runtime does not offer it.</summary>
    /// <remarks>A llama.cpp id keeps today's rule: a model still downloading is a legitimate selection.</remarks>
    private async Task<bool> ValidateOfferedAsync(string? modelName, CancellationToken ct)
    {
        if (!_runtimes.TryFindForModel(modelName, out var runtime, out var artifactKey)
            || runtime.Descriptor.Verification != RuntimeVerificationPolicy.RequiredBeforeOffer
            || await runtime.Get<IRuntimeServing>().GetBehaviourAsync(artifactKey, ct) is { Offerable: true })
        {
            return true;
        }

        AddError("This model is not offered on this node: verify it on the Models page, then select it again.");
        await Send.ErrorsAsync(cancellation: ct);
        return false;
    }
}
