namespace XE_Local_AI_Engine.Client.Endpoints.Runtimes.V1.Validators;

using FastEndpoints;
using FluentValidation;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

public sealed class SelectRuntimeVersionRequestValidator : Validator<SelectRuntimeVersionRequest>
{
    public SelectRuntimeVersionRequestValidator()
    {
        RuleFor(static request => request.RuntimeId)
            .Must(RuntimeModelId.IsValidRuntimeId)
            .WithMessage($"runtimeId must match {RuntimeModelId.RuntimeIdPattern}.");
        RuleFor(static request => request.VersionId).NotEmpty().MaximumLength(128).Matches(@"\A[a-zA-Z0-9._+-]+\z");
        RuleFor(static request => request.ExpectedGeneration).NotNull().GreaterThanOrEqualTo(0);
    }
}
