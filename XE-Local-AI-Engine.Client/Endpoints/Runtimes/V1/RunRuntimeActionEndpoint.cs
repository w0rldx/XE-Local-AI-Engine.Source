namespace XE_Local_AI_Engine.Client.Endpoints.Runtimes.V1;

using FastEndpoints;
using XE_Local_AI_Engine.Client.Endpoints.Common;
using XE_Local_AI_Engine.Client.Endpoints.Runtimes.V1.Mappers;
using XE_Local_AI_Engine.Client.Services.Auth;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>Installs, removes, cancels the install of, or stops a runtime the operator manages here, and answers the runtime after it.</summary>
/// <remarks>
///     404 for an unknown runtime. A refusal is a 409 naming its outcome: <c>Busy</c> for a stop while a turn holds the server
///     (confirm with <c>?force=true</c>), <c>Unsupported</c> for a runtime that is not managed here.
/// </remarks>
public sealed class RunRuntimeActionEndpoint : Endpoint<RuntimeActionRequest, RuntimeResponse>
{
    private readonly InferenceRuntimeRegistry _registry;

    public RunRuntimeActionEndpoint(InferenceRuntimeRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        _registry = registry;
    }

    public override void Configure()
    {
        Post(LocalApiRoutes.Runtimes.Action);
        Policies(NodeAuthorizationPolicies.Operator);
        Description(builder => builder
                               .Produces<RuntimeResponse>()
                               .ProducesProblemDetails(StatusCodes.Status400BadRequest)
                               .Produces(StatusCodes.Status404NotFound)
                               .ProducesConflictProblemDetails());
    }

    public override async Task HandleAsync(RuntimeActionRequest req, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        // The enum binds case-insensitively and from a number too; only the four wire names reach a runtime.
        if (Route<string>("action", isRequired: false) is not ("install" or "remove" or "cancel" or "stop"))
        {
            ThrowError(static request => request.Action, "action must be install, remove, cancel or stop.");
        }

        if (_registry.Find(req.RuntimeId) is not { } runtime)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        if (!runtime.TryGet<IRuntimeManagement>(out var management))
        {
            await Send.ResultAsync(RuntimeEndpointSupport.Unsupported(runtime, "install, remove or stop from here"));
            return;
        }

        var result = req.Action switch
        {
            RuntimeManagementAction.Install => await management.InstallAsync(ct),
            RuntimeManagementAction.Remove => await management.RemoveAsync(ct),
            RuntimeManagementAction.Cancel => await management.CancelAsync(ct),
            _ => await management.StopAsync(req.Force ?? false, ct)
        };
        if (RuntimeEndpointSupport.RefusedOrNull(result.Outcome, result.Message) is { } refused)
        {
            await Send.ResultAsync(refused);
            return;
        }

        await Send.OkAsync(runtime.ToResponse(runtime.TryGet<IRuntimeSetup>(out var setup) ? await setup.GetStatusAsync(ct) : null), ct);
    }
}
