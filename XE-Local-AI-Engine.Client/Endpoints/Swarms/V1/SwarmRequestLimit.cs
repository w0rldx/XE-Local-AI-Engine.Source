namespace XE_Local_AI_Engine.Client.Endpoints.Swarms.V1;

using Microsoft.AspNetCore.Mvc;
using XE_Local_AI_Engine.Client.ExceptionHandling;

internal static class SwarmRequestLimit
{
    private const int MaxBytes = 128 * 1024;

    public static void Apply(RouteHandlerBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.WithMetadata(new RequestSizeLimitAttribute(MaxBytes))
               .AddEndpointFilter(static async (context, next) => context.HttpContext.Request.ContentLength > MaxBytes
                   ? RequestBodyTooLargeProblem.Result("The swarm request exceeds 128 KiB.")
                   : await next(context));
    }
}
