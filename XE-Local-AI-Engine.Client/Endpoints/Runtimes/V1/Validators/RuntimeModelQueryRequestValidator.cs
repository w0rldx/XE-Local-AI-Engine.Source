namespace XE_Local_AI_Engine.Client.Endpoints.Runtimes.V1.Validators;

using FastEndpoints;
using FluentValidation;
using XE_Local_AI_Engine.Client.Endpoints.LocalModels.V1.Validators;

/// <summary>The model-name grammar on the query's routing id (already decoded by the host), its key bounded as a bare name is.</summary>
public sealed class RuntimeModelQueryRequestValidator : Validator<RuntimeModelQueryRequest>
{
    public RuntimeModelQueryRequestValidator()
    {
        RuleFor(static request => request.ModelId).NotEmpty();
        this.AddBodyBoundModelNameRule(static request => request.ModelId);
    }
}
