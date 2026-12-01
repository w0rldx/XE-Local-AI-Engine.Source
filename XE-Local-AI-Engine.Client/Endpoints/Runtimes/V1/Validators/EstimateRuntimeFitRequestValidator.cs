namespace XE_Local_AI_Engine.Client.Endpoints.Runtimes.V1.Validators;

using FastEndpoints;
using FluentValidation;
using XE_Local_AI_Engine.Client.Endpoints.LocalModels.V1.Validators;

/// <summary>A routing id and, when given, a positive context size.</summary>
public sealed class EstimateRuntimeFitRequestValidator : Validator<EstimateRuntimeFitRequest>
{
    public EstimateRuntimeFitRequestValidator()
    {
        RuleFor(static request => request.ModelId).NotEmpty();
        this.AddBodyBoundModelNameRule(static request => request.ModelId);
        RuleFor(static request => request.ContextTokens).GreaterThan(0);
    }
}
