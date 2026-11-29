namespace XE_Local_AI_Engine.Client.Endpoints.Vllm.V1.Validators;

using FastEndpoints;
using XE_Local_AI_Engine.Client.Endpoints.Common;

/// <summary>A required member may still arrive as an explicit JSON null: 400 before the inspector reads it.</summary>
public sealed class InspectVllmCustomModelRequestValidator : Validator<InspectVllmCustomModelRequest>
{
    public InspectVllmCustomModelRequestValidator()
    {
        this.AddFirstViolationRule(static request => request.RepoId is null ? "repoId is required." : null);
    }
}
