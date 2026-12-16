namespace XE_Local_AI_Engine.Client.Endpoints.Swarms.V1.Mappers;

using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.IdentityModel.JsonWebTokens;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Swarms;

internal static class SwarmMapper
{
    public static Guid OwnerId(ClaimsPrincipal? user)
    {
        var subject = user?.FindFirst(JwtRegisteredClaimNames.Sub)?.Value;
        if (string.IsNullOrWhiteSpace(subject))
        {
            throw new SwarmNotFoundException();
        }

        // Identity subjects are opaque strings. Keep the node's account identifier out of the workspace database.
        return new Guid(SHA256.HashData(Encoding.UTF8.GetBytes("swarm-owner-v1|" + subject)).AsSpan(0, 16));
    }

    public static SwarmEventResponse ToResponse(this SwarmJournalEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return new SwarmEventResponse
        {
            WorkspaceId = entry.WorkspaceId,
            Sequence = entry.Sequence,
            OperationId = entry.OperationId,
            OccurredAtUtc = entry.OccurredAtUtc,
            Kind = entry.Kind,
            ParticipantId = entry.ParticipantId,
            TaskId = entry.TaskId,
            AttemptId = entry.AttemptId,
            InvocationId = entry.InvocationId,
            RevisionId = entry.RevisionId
        };
    }
}
