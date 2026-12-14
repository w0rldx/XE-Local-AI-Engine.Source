namespace XE_Local_AI_Engine.Client.Services.Chat.Implementation;

using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using XE_Local_AI_Engine.AI.Agent.Tools;
using XE_Local_AI_Engine.AI.Agent.Tools.Implementation;
using XE_Local_AI_Engine.Client.Services.AgentHome.Tools;
using XE_Local_AI_Engine.Client.Services.Coder.Tools;
using XE_Local_AI_Engine.Client.Services.Knowledge.Tools;
using XE_Local_AI_Engine.Client.Services.WebAccess;
using static NodeChatPersistenceSql;

/// <summary>
///     Stores one rating per message behind <see cref="NodeChatPersistenceService" /> and identifies successful
///     tool calls for conversation feedback.
/// </summary>
internal sealed partial class NodeChatFeedbackStore
{
    private readonly NodeChatPersistenceWriter _writer;

    public NodeChatFeedbackStore(NodeChatPersistenceWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        _writer = writer;
    }

    internal static bool IsSuccessfulToolCall(NodeChatMessagePart part)
    {
        if (part is not { Kind: NodeChatMessagePartKinds.Tool, State: NodeChatToolPartStates.Received }
            || string.IsNullOrWhiteSpace(part.ToolCallId) || string.IsNullOrWhiteSpace(part.Name))
        {
            return false;
        }

        // A refusal is also received so the model can continue. Only trust the node-authored part of a result.
        var text = part.Result ?? string.Empty;
        switch (part.Name)
        {
            case CoderToolDefinition.ReadFileToolName:
                return text.StartsWith(CoderToolDefinition.FileHeader, StringComparison.Ordinal);
            case CoderToolDefinition.ListFilesToolName:
                return text == CoderToolDefinition.EmptyListing || text.StartsWith(CoderToolDefinition.ListingHeader, StringComparison.Ordinal);
            case CoderToolDefinition.SearchTextToolName:
                return text == CoderToolDefinition.NoMatches || text.StartsWith(CoderToolDefinition.MatchesHeader, StringComparison.Ordinal);
            case AgentHomeToolDefinition.ToolName:
                return CompletedRunHeader().IsMatch(text);
        }

        // The budget cuts through JSON. Only the leading fields written by the built-in serializers survive reliably.
        if (text.StartsWith('{') && ToolResultBudget.HasTruncationNotice(text))
        {
            return part.Name switch
            {
                AskUserTool.ToolName => text.StartsWith("{\"answered\":true,\"answers\":[", StringComparison.Ordinal),
                WebSearchToolDefinition.ToolName => text.StartsWith("{\"backend\":\"", StringComparison.Ordinal),
                WebFetchToolDefinition.ToolName => text.StartsWith("{\"url\":\"", StringComparison.Ordinal),
                SearchKnowledgeBaseToolDefinition.ToolName => text.StartsWith("{\"results\":[", StringComparison.Ordinal),
                ReadDocumentToolDefinition.ToolName or ReadSurroundingChunksToolDefinition.ToolName => text.StartsWith("{\"documentId\":\"", StringComparison.Ordinal),
                _ => !ToolArgumentRepairResult.HasRepairPrefix(text)
            };
        }

        return WebAccessToolCatalog.IsWebTool(part.Name)
               || part.Name is AskUserTool.ToolName or SearchKnowledgeBaseToolDefinition.ToolName
                   or ReadDocumentToolDefinition.ToolName or ReadSurroundingChunksToolDefinition.ToolName
            ? HasSuccessfulPayload(part.Name, text)
            : ToolArgumentRepairResult.Read(text) is null;
    }

    [GeneratedRegex(@"^\[agent-home run=[A-Za-z0-9][A-Za-z0-9_-]* outcome=Completed patch=(?:exported|none)\]\n", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex CompletedRunHeader();

    private static bool HasSuccessfulPayload(string name, string text)
    {
        if (!text.StartsWith('{'))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(text);
            var result = document.RootElement;
            if (result.TryGetProperty("error", out _))
            {
                return false;
            }

            return name switch
            {
                AskUserTool.ToolName => result.TryGetProperty("answered", out var answered) && answered.ValueKind == JsonValueKind.True,
                SearchKnowledgeBaseToolDefinition.ToolName => result.TryGetProperty("results", out var hits) && hits.ValueKind == JsonValueKind.Array,
                ReadDocumentToolDefinition.ToolName or ReadSurroundingChunksToolDefinition.ToolName =>
                    result.TryGetProperty("documentId", out var id) && id.ValueKind == JsonValueKind.String,
                _ => result.TryGetProperty("contentTrust", out var trust)
                     && trust.ValueKind == JsonValueKind.String
                     && trust.ValueEquals(UntrustedContentFraming.UntrustedTrustLabel)
            };
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public async Task<NodeChatMessageFeedbackDto> SetMessageFeedbackAsync(NodeChatSetMessageFeedbackRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!NodeChatFeedbackRatingValues.All.Contains(request.Rating))
        {
            throw new ArgumentException($"Rating '{request.Rating}' is not a recognized feedback rating.", nameof(request));
        }

        var comment = string.IsNullOrWhiteSpace(request.Comment) ? null : request.Comment.Trim();

        return await _writer.ExecuteMessageUpdateAsync(request.ConversationId,
            request.MessageId,
            async (dbContext, token) =>
            {
                // Upsert keyed on the message id: re-submitting feedback overwrites rating/comment but preserves the
                // first-seen created_at_utc.
                await using var command = dbContext.Database.GetDbConnection().CreateCommand();
                command.CommandText = """
                                      INSERT INTO message_feedback (message_id, conversation_id, rating, comment, created_at_utc, updated_at_utc)
                                      SELECT m.message_id, m.conversation_id, $rating, $comment, $created_at_utc, $updated_at_utc
                                      FROM messages m
                                      JOIN conversations c ON c.conversation_id = m.conversation_id
                                      WHERE m.message_id = $message_id AND m.conversation_id = $conversation_id AND c.purged = 0
                                      ON CONFLICT(message_id) DO UPDATE SET
                                          conversation_id = excluded.conversation_id,
                                          rating = excluded.rating,
                                          comment = excluded.comment,
                                          updated_at_utc = excluded.updated_at_utc;
                                      """;
                AddParameter(command, "$message_id", request.MessageId);
                AddParameter(command, "$conversation_id", request.ConversationId);
                AddParameter(command, "$rating", request.Rating);
                AddParameter(command, "$comment", comment);
                AddParameter(command, "$created_at_utc", request.UpdatedAtUtc);
                AddParameter(command, "$updated_at_utc", request.UpdatedAtUtc);
                await OpenIfNeededAsync(command.Connection, token);
                if (await command.ExecuteNonQueryAsync(token) == 0)
                {
                    throw new NodeChatMessageNotFoundException(request.MessageId);
                }

                return await ReadFeedbackAsync(dbContext, request.ConversationId, request.MessageId, token)
                       ?? throw new InvalidOperationException("The message feedback row could not be persisted.");
            },
            cancellationToken);
    }

    public async Task<NodeChatMessageFeedbackDto?> GetMessageFeedbackAsync(Guid conversationId, Guid messageId, CancellationToken cancellationToken = default)
    {
        return await _writer.ExecuteConversationSharedAsync(conversationId,
            (dbContext, token) => ReadFeedbackAsync(dbContext, conversationId, messageId, token),
            cancellationToken);
    }
}
