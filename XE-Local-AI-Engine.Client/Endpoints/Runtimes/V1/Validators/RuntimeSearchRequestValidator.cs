namespace XE_Local_AI_Engine.Client.Endpoints.Runtimes.V1.Validators;

using FastEndpoints;
using FluentValidation;

/// <summary>Bounds the search text before it is sent to Hugging Face.</summary>
public sealed class RuntimeSearchRequestValidator : Validator<RuntimeSearchRequest>
{
    private const int MaxQueryLength = 200;

    public RuntimeSearchRequestValidator()
    {
        RuleFor(static request => request.Q).MaximumLength(MaxQueryLength);
    }
}
