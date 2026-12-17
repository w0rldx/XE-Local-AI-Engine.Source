namespace XE_Local_AI_Engine.Client.Endpoints.Swarms.V1;

using FastEndpoints;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using XE_Local_AI_Engine.Client.Endpoints.Common;
using XE_Local_AI_Engine.Client.Endpoints.Swarms.V1.Mappers;
using XE_Local_AI_Engine.Client.Services.Auth;
using XE_Local_AI_Engine.Client.Services.Swarms;
using SecurityOptions = XE_Local_AI_Engine.Client.Configuration.SecurityOptions;

public sealed class UploadSwarmSourceEndpoint : Endpoint<SwarmUploadRequest, SwarmEventResponse>
{
    private readonly SwarmService _service;
    private readonly long _limit;

    public UploadSwarmSourceEndpoint(SwarmService service, IOptions<SecurityOptions> securityOptions)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(securityOptions);
        _service = service;
        _limit = Math.Min(16L * 1024 * 1024, MultipartUploadLimits.MaxUploadBytes(securityOptions.Value));
    }

    public override void Configure()
    {
        Post(LocalApiRoutes.Swarms.Upload);
        Policies(NodeAuthorizationPolicies.Operator);
        AllowFileUploads(dontAutoBindFormData: true);
        Options(builder => builder.WithMetadata(new RequestSizeLimitAttribute(_limit + MultipartUploadLimits.EnvelopeBytes))
                                  .RequireRateLimiting(NodeAuthRateLimits.SwarmUploads));
        Description(builder => builder.Accepts<SwarmUploadRequest>("multipart/form-data")
                                      .ProducesProblemDetails(StatusCodes.Status400BadRequest).Produces(StatusCodes.Status404NotFound)
                                      .ProducesConflictProblemDetails()
                                      .ProducesProblem(StatusCodes.Status413PayloadTooLarge).Produces(StatusCodes.Status429TooManyRequests));
    }

    public override async Task HandleAsync(SwarmUploadRequest req, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        var owner = SwarmMapper.OwnerId(User);
        using var lease = await _service.AdmitUploadAsync(owner, req.WorkspaceId, ct);
        if (lease is null)
        {
            // Admission precedes receipt lookup. A busy extractor cannot reject the operation's version.
            await Send.ResultAsync(Results.Problem(statusCode: StatusCodes.Status429TooManyRequests,
                title: "Document extraction is busy", detail: "Try the same upload again shortly."));
            return;
        }

        var request = HttpContext.Request;
        if (request.ContentLength > _limit + MultipartUploadLimits.EnvelopeBytes)
        {
            await Send.ResultAsync(MultipartUploadLimits.TooLarge(_limit));
            return;
        }

        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var type)
            || !string.Equals(type.MediaType.Value, "multipart/form-data", StringComparison.OrdinalIgnoreCase)
            || HeaderUtilities.RemoveQuotes(type.Boundary).Value is not { Length: > 0 and <= 128 } boundary)
        {
            throw new SwarmValidationException("A single document upload is required.");
        }

        string name;
        byte[]? bytes;
        try
        {
            var reader = new MultipartReader(boundary, request.Body);
            var part = await reader.ReadNextSectionAsync(ct);
            if (part?.AsFileSection() is not { } file || !string.Equals(file.Name, "file", StringComparison.OrdinalIgnoreCase))
            {
                throw new SwarmValidationException("Choose one file.");
            }

            name = file.FileName;
            bytes = await MultipartUploadLimits.ReadCappedAsync(part.Body, _limit, ct);
            if (bytes is null)
            {
                await Send.ResultAsync(MultipartUploadLimits.TooLarge(_limit));
                return;
            }

            if (await reader.ReadNextSectionAsync(ct) is not null)
            {
                throw new SwarmValidationException("Only a single file is accepted.");
            }
        }
        catch (Exception exception) when (MultipartUploadLimits.IsMalformedBody(exception) || exception is FormatException or ArgumentException)
        {
            ct.ThrowIfCancellationRequested();
            throw new SwarmValidationException("The file upload is malformed.");
        }

        var receipt = await _service.UploadAsync(owner, req.WorkspaceId, req.OperationId, req.ExpectedVersion, name, bytes, ct);
        await Send.OkAsync(receipt.ToResponse(), ct);
    }
}
