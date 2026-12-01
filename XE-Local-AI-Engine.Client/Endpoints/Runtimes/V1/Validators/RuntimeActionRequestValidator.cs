namespace XE_Local_AI_Engine.Client.Endpoints.Runtimes.V1.Validators;

using FastEndpoints;
using FluentValidation;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>A runtime id in its grammar and one of the four management actions; anything else never reaches a runtime.</summary>
public sealed class RuntimeActionRequestValidator : Validator<RuntimeActionRequest>
{
    public RuntimeActionRequestValidator()
    {
        RuleFor(static request => request.RuntimeId)
            .Must(RuntimeModelId.IsValidRuntimeId)
            .WithMessage($"runtimeId must match {RuntimeModelId.RuntimeIdPattern}.");
        RuleFor(static request => request.Action)
            .NotNull()
            .IsInEnum()
            .WithMessage("action must be install, remove, cancel or stop.");
    }
}
