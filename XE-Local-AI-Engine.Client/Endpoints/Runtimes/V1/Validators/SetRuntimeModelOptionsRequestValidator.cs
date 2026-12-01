namespace XE_Local_AI_Engine.Client.Endpoints.Runtimes.V1.Validators;

using FastEndpoints;
using FluentValidation;
using XE_Local_AI_Engine.Client.Endpoints.LocalModels.V1.Validators;

/// <summary>A routing id and a bounded set of typed values, each carrying at most one value; keys and ranges are the runtime schema's to judge.</summary>
public sealed class SetRuntimeModelOptionsRequestValidator : Validator<SetRuntimeModelOptionsRequest>
{
    private const int MaxOptions = 32;
    private const int MaxKeyLength = 64;
    private const int MaxChoices = 32;

    public SetRuntimeModelOptionsRequestValidator()
    {
        RuleFor(static request => request.ModelId).NotEmpty();
        this.AddBodyBoundModelNameRule(static request => request.ModelId);
        RuleFor(static request => request.Values)
            .Cascade(CascadeMode.Stop)
            .NotNull()
            .WithMessage("values is required; send {} for all automatic.")
            .Must(static values => values!.Count <= MaxOptions)
            .WithMessage($"values can hold at most {MaxOptions} options.")
            .Must(static values => values!.All(static pair => pair.Key.Length is > 0 and <= MaxKeyLength && pair.Value is not null && SetCount(pair.Value) <= 1
                                                              && (pair.Value.Choices?.Count ?? 0) <= MaxChoices))
            .WithMessage($"Each option needs a key of at most {MaxKeyLength} characters and at most one value.");
    }

    private static int SetCount(LaunchOptionValueDto value) =>
        (value.WholeNumber is null ? 0 : 1) + (value.DecimalNumber is null ? 0 : 1) + (value.Choice is null ? 0 : 1) + (value.Choices is null ? 0 : 1) + (value.Boolean is null ? 0 : 1);
}
