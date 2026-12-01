namespace XE_Local_AI_Engine.Client.Endpoints.Runtimes.V1.Validators;

using FastEndpoints;
using FluentValidation;
using XE_Local_AI_Engine.Client.Endpoints.Common;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>
///     The add is a closed request: a curated model's catalog id alone, or a searched repository with the commit its inspect pinned.
///     Every member is bounded; what the runtime binds the add to (file, digest, size) it checks again server-side.
/// </summary>
public sealed class AddRuntimeModelRequestValidator : Validator<AddRuntimeModelRequest>
{
    public AddRuntimeModelRequestValidator()
    {
        // NotEmpty first marks the member required in the document; Must alone does not reach the schema.
        RuleFor(static request => request.RuntimeId)
            .Cascade(CascadeMode.Stop)
            .NotEmpty()
            .WithMessage($"runtimeId must match {RuntimeModelId.RuntimeIdPattern}.")
            .Must(RuntimeModelId.IsValidRuntimeId)
            .WithMessage($"runtimeId must match {RuntimeModelId.RuntimeIdPattern}.");
        this.AddFirstViolationRule(static request => string.IsNullOrWhiteSpace(request.CatalogModelId) switch
        {
            false when !string.IsNullOrWhiteSpace(request.Repo) => "Name either catalogModelId or repo, not both.",
            false when request.Revision is not null || request.VariantId is not null || request.ManifestDigest is not null || request.ConfirmedDownloadBytes is not null
                => "A curated model is added by its catalogModelId alone.",
            true when string.IsNullOrWhiteSpace(request.Repo) => "Name a curated model's catalogModelId or a searched repo.",
            true when string.IsNullOrWhiteSpace(request.Revision) => "revision must be the commit the inspect pinned.",
            _ => null
        });
        RuleFor(static request => request.CatalogModelId).MaximumLength(64);
        RuleFor(static request => request.Repo).MaximumLength(200);
        RuleFor(static request => request.Revision).MaximumLength(64);
        RuleFor(static request => request.VariantId).MaximumLength(255);
        RuleFor(static request => request.ManifestDigest).MaximumLength(128);
        RuleFor(static request => request.ConfirmedDownloadBytes).GreaterThan(0);
        RuleFor(static request => request.Role).IsInEnum();
    }
}
