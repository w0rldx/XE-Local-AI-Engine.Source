namespace XE_Local_AI_Engine.Client.Endpoints.Vllm.V1.Validators;

using FastEndpoints;
using XE_Local_AI_Engine.Client.Endpoints.Common;

/// <summary>A required member may still arrive as an explicit JSON null: 400 before the store reads it.</summary>
public sealed class UpdateVllmCustomModelRequestValidator : Validator<UpdateVllmCustomModelRequest>
{
    public UpdateVllmCustomModelRequestValidator()
    {
        this.AddFirstViolationRule(static request => request.Overrides is null ? "overrides is required." : null);
    }
}
