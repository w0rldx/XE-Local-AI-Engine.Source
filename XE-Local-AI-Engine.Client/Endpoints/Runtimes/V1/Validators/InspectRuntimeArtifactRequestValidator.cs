namespace XE_Local_AI_Engine.Client.Endpoints.Runtimes.V1.Validators;

using FastEndpoints;
using FluentValidation;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>A runtime id in its grammar and a bounded repository; a null repository is a 400, never a 500.</summary>
public sealed class InspectRuntimeArtifactRequestValidator : Validator<InspectRuntimeArtifactRequest>
{
    private const int MaxRepoLength = 200;

    public InspectRuntimeArtifactRequestValidator()
    {
        // NotEmpty first marks the member required in the document; Must alone does not reach the schema.
        RuleFor(static request => request.RuntimeId)
            .Cascade(CascadeMode.Stop)
            .NotEmpty()
            .WithMessage($"runtimeId must match {RuntimeModelId.RuntimeIdPattern}.")
            .Must(RuntimeModelId.IsValidRuntimeId)
            .WithMessage($"runtimeId must match {RuntimeModelId.RuntimeIdPattern}.");
        RuleFor(static request => request.Repo)
            .Cascade(CascadeMode.Stop)
            .NotEmpty()
            .WithMessage("repo is required.")
            .Must(static repo => !string.IsNullOrWhiteSpace(repo))
            .WithMessage("repo is required.")
            .MaximumLength(MaxRepoLength);
    }
}
