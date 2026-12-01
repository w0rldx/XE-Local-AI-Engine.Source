namespace XE_Local_AI_Engine.Client.Endpoints.Runtimes.V1.Validators;

using FastEndpoints;
using FluentValidation;
using XE_Local_AI_Engine.Client.Endpoints.LocalModels.V1.Validators;

/// <summary>The model-name grammar on the body's routing id, its key bounded as a bare name is; a well-formed id no runtime has is the stale 409.</summary>
public sealed class RuntimeModelRequestValidator : Validator<RuntimeModelRequest>
{
    public RuntimeModelRequestValidator()
    {
        RuleFor(static request => request.ModelId).NotEmpty();
        this.AddBodyBoundModelNameRule(static request => request.ModelId);
    }
}
