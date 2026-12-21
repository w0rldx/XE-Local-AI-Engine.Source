namespace XE_Local_AI_Engine.Client.Endpoints.Runtimes.V1.Validators;

using FastEndpoints;
using FluentValidation;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

public sealed class ListRuntimeVersionsRequestValidator : Validator<ListRuntimeVersionsRequest>
{
    public ListRuntimeVersionsRequestValidator()
    {
        RuleFor(static request => request.RuntimeId)
            .Must(RuntimeModelId.IsValidRuntimeId)
            .WithMessage($"runtimeId must match {RuntimeModelId.RuntimeIdPattern}.");
    }
}
