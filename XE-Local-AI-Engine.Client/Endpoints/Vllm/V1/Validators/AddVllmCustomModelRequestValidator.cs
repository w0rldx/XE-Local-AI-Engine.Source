namespace XE_Local_AI_Engine.Client.Endpoints.Vllm.V1.Validators;

using FastEndpoints;
using XE_Local_AI_Engine.Client.Endpoints.Common;

/// <summary>
///     A required member may still arrive as an explicit JSON null: 400 before the inspector reads it. A null revision would ask
///     it for the default branch's tip, which the operator never confirmed.
/// </summary>
public sealed class AddVllmCustomModelRequestValidator : Validator<AddVllmCustomModelRequest>
{
    public AddVllmCustomModelRequestValidator()
    {
        this.AddFirstViolationRule(static request => request switch
        {
            { RepoId: null } => "repoId is required.",
            { Revision: null } => "revision must be the 40-character lowercase commit the inspect pinned.",
            { ManifestDigest: null } => "manifestDigest is required.",
            _ => null
        });
    }
}
