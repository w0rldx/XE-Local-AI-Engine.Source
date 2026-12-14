namespace XE_Local_AI_Engine.Client.Endpoints.Development.V1;

using FastEndpoints;
using XE_Local_AI_Engine.Client.Endpoints.Common;
using XE_Local_AI_Engine.Client.Endpoints.Development.V1.Mappers;
using XE_Local_AI_Engine.Client.Services.Auth;
using XE_Local_AI_Engine.Client.Services.Development;

public sealed class CreateDevelopmentRepositoryFromTemplateEndpoint : Endpoint<CreateDevelopmentRepositoryFromTemplateRequest, DevelopmentRepositoryFromTemplateResponse>, IDevelopmentEndpoint
{
    private readonly DevelopmentTemplateService _service;

    public CreateDevelopmentRepositoryFromTemplateEndpoint(DevelopmentTemplateService service)
    {
        ArgumentNullException.ThrowIfNull(service);
        _service = service;
    }

    public override void Configure()
    {
        Post(LocalApiRoutes.Development.RepositoriesFromTemplate);
        Policies(NodeAuthorizationPolicies.Operator);
        Description(builder => builder.ProducesProblemDetails(StatusCodes.Status400BadRequest)
                                      .Produces(StatusCodes.Status404NotFound)
                                      .ProducesProblemDetails(StatusCodes.Status409Conflict));
    }

    public override async Task HandleAsync(CreateDevelopmentRepositoryFromTemplateRequest req, CancellationToken ct)
    {
        try
        {
            var result = await _service.CreateFromTemplateAsync(req.TemplateId, req.DestinationPath, req.Alias, req.BaseBranch, ct);
            await Send.OkAsync(new DevelopmentRepositoryFromTemplateResponse
                {
                    Repository = result.Repository.ToResponse(),
                    TemplateAlias = result.TemplateAlias,
                    TemplateCommit = result.TemplateCommit
                },
                ct);
        }
        catch (Exception exception) when (exception is ArgumentException
                                              or DevelopmentWorkspaceSecurityException
                                              or DirectoryNotFoundException
                                              or IOException
                                              or UnauthorizedAccessException)
        {
            AddError(exception is IOException or UnauthorizedAccessException
                ? "The template or destination directory could not be accessed."
                : exception.Message);
            await Send.ErrorsAsync(cancellation: ct);
        }
    }
}
