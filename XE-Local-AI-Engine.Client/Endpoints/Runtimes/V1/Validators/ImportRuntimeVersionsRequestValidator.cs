namespace XE_Local_AI_Engine.Client.Endpoints.Runtimes.V1.Validators;

using System.Text;
using FastEndpoints;
using FluentValidation;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

public sealed class ImportRuntimeVersionsRequestValidator : Validator<ImportRuntimeVersionsRequest>
{
    public ImportRuntimeVersionsRequestValidator()
    {
        RuleFor(static request => request.RuntimeId)
            .Must(RuntimeModelId.IsValidRuntimeId)
            .WithMessage($"runtimeId must match {RuntimeModelId.RuntimeIdPattern}.");
        RuleFor(static request => request.Document)
            .Cascade(CascadeMode.Stop)
            .NotEmpty()
            .Must(static document => document is not null && Encoding.UTF8.GetByteCount(document) <= RuntimeProfileTrust.MaxBytes)
            .WithMessage("The signed catalog exceeds 2 MiB.");
    }
}
