namespace XE_Local_AI_Engine.Client.Endpoints.Runtimes.V1;

using FastEndpoints;
using FluentValidation.Results;
using XE_Local_AI_Engine.Client.Endpoints.Common;
using XE_Local_AI_Engine.Client.Endpoints.Runtimes.V1.Mappers;
using XE_Local_AI_Engine.Client.Services.Auth;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>Replaces a model's typed launch options with the whole set sent; a key left out is automatic.</summary>
/// <remarks>
///     A key the runtime's schema does not name is refused here, before the runtime sees the set; the runtime validates types, ranges and
///     choices and stores nothing on any error. Errors are a 400 keyed <c>values.&lt;key&gt;</c>. No value can name a launch flag.
/// </remarks>
public sealed class SetRuntimeModelOptionsEndpoint : Endpoint<SetRuntimeModelOptionsRequest, RuntimeModelOptionsResponse>
{
    private readonly InferenceRuntimeRegistry _registry;

    public SetRuntimeModelOptionsEndpoint(InferenceRuntimeRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        _registry = registry;
    }

    public override void Configure()
    {
        Put(LocalApiRoutes.Runtimes.ModelOptions);
        Policies(NodeAuthorizationPolicies.Operator);
        Description(builder => builder
                               .Produces<RuntimeModelOptionsResponse>()
                               .ProducesProblemDetails(StatusCodes.Status400BadRequest)
                               .Produces(StatusCodes.Status404NotFound)
                               .ProducesConflictProblemDetails());
    }

    public override async Task HandleAsync(SetRuntimeModelOptionsRequest req, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        var target = await RuntimeEndpointSupport.ResolveModelAsync(_registry, req.ModelId!, ct);
        if (!target.Runtime.TryGet<IRuntimeLaunchOptions>(out var options))
        {
            await Send.ResultAsync(RuntimeEndpointSupport.Unsupported(target.Runtime, "take launch options"));
            return;
        }

        var values = req.Values!;
        var schema = options.SchemaFor(target.ArtifactKey);
        foreach (var key in values.Keys.Where(key => schema.Fields.All(field => !string.Equals(field.Key, key, StringComparison.Ordinal))))
        {
            ValidationFailures.Add(new ValidationFailure($"values.{key}", "This option is not known."));
        }

        ThrowIfAnyErrors();
        var launchValues = values.ToValues();
        LaunchOptionValidation validation;
        try
        {
            validation = await options.SetAsync(target.ArtifactKey, launchValues, ct);
        }
        catch (ArgumentException exception) when (RuntimeEndpointSupport.IsUnknownModel(exception))
        {
            // The runtime's own "no such model" answer.
            await Send.NotFoundAsync(ct);
            return;
        }

        foreach (var error in validation.Errors)
        {
            ValidationFailures.Add(new ValidationFailure(error.Key is null ? "values" : $"values.{error.Key}", error.Message));
        }

        ThrowIfAnyErrors();
        await Send.OkAsync((await options.GetAsync(target.ArtifactKey, ct)).ToResponse(req.ModelId!, schema, validation.Warnings), ct);
    }
}
