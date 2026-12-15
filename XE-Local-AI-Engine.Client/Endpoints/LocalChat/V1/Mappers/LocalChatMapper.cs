namespace XE_Local_AI_Engine.Client.Endpoints.LocalChat.V1.Mappers;

using XE_Local_AI_Engine.Client.Models;
using XE_Local_AI_Engine.Client.Services.Chat;

internal static class LocalChatMapper
{
    public static NodeChatConversationResponse ToResponse(this NodeChatConversationDto conversation)
    {
        ArgumentNullException.ThrowIfNull(conversation);

        return new NodeChatConversationResponse
        {
            ConversationId = conversation.ConversationId,
            Title = conversation.Title,
            UserId = conversation.UserId,
            CreatedAtUtc = conversation.CreatedAtUtc,
            LastSeenUtc = conversation.LastSeenUtc,
            Purged = conversation.Purged,
            Origin = conversation.Origin,
            IsPinned = conversation.IsPinned,
            Archived = conversation.Archived,
            BranchOfConversationId = conversation.BranchOfConversationId,
            SelectedPath = conversation.SelectedPath,
            AgentDefinitionId = conversation.AgentDefinitionId,
            MemoryExcluded = conversation.MemoryExcluded,
            IsPlain = conversation.IsPlain,
            PlainSystemPrompt = conversation.PlainSystemPrompt,
            SamplingOptions = conversation.SamplingOptions is { } sampling ? sampling.ToDto() : null,
            Messages = conversation.Messages.Select(static message => message.ToResponse()).ToArray()
        };
    }

    public static NodeChatSamplingOptionsDto ToDto(this SamplingOptions sampling)
    {
        ArgumentNullException.ThrowIfNull(sampling);

        return new NodeChatSamplingOptionsDto
        {
            Temperature = sampling.Temperature,
            TopP = sampling.TopP,
            TopK = sampling.TopK,
            MinP = sampling.MinP,
            MaxOutputTokens = sampling.MaxOutputTokens,
            RepeatPenalty = sampling.RepeatPenalty,
            RepeatLastN = sampling.RepeatLastN,
            PresencePenalty = sampling.PresencePenalty,
            FrequencyPenalty = sampling.FrequencyPenalty,
            Seed = sampling.Seed,
            Stop = sampling.Stop,
            NumCtx = sampling.NumCtx,
            CompactionModel = sampling.CompactionModel,
            AllowCompactionSwap = sampling.AllowCompactionSwap,
            ReasoningBudgetTokens = sampling.ReasoningBudgetTokens
        };
    }

    public static SamplingOptions ToSamplingOptions(this NodeChatSamplingOptionsDto sampling)
    {
        ArgumentNullException.ThrowIfNull(sampling);

        return new SamplingOptions
        {
            Temperature = sampling.Temperature,
            TopP = sampling.TopP,
            TopK = sampling.TopK,
            MinP = sampling.MinP,
            MaxOutputTokens = sampling.MaxOutputTokens,
            RepeatPenalty = sampling.RepeatPenalty,
            RepeatLastN = sampling.RepeatLastN,
            PresencePenalty = sampling.PresencePenalty,
            FrequencyPenalty = sampling.FrequencyPenalty,
            Seed = sampling.Seed,
            Stop = sampling.Stop,
            NumCtx = sampling.NumCtx,
            CompactionModel = sampling.CompactionModel,
            AllowCompactionSwap = sampling.AllowCompactionSwap,
            ReasoningBudgetTokens = sampling.ReasoningBudgetTokens
        };
    }

    public static SearchNodeChatConversationsResponse ToResponse(this NodeChatConversationSearchResultDto result)
    {
        ArgumentNullException.ThrowIfNull(result);

        return new SearchNodeChatConversationsResponse
        {
            Items = result.Items.Select(static hit => new NodeChatConversationSearchHitResponse
                          {
                              ConversationId = hit.ConversationId,
                              Title = hit.Title,
                              Snippet = hit.Snippet,
                              MatchedIn = hit.MatchedIn,
                              CreatedAtUtc = hit.CreatedAtUtc,
                              LastSeenUtc = hit.LastSeenUtc,
                              Origin = hit.Origin,
                              IsPinned = hit.IsPinned,
                              Archived = hit.Archived
                          })
                          .ToArray(),
            Indexing = result.Indexing
        };
    }

    public static NodeChatConversationSummaryResponse ToResponse(this NodeChatConversationSummaryDto summary)
    {
        ArgumentNullException.ThrowIfNull(summary);

        return new NodeChatConversationSummaryResponse
        {
            ConversationId = summary.ConversationId,
            Title = summary.Title,
            CreatedAtUtc = summary.CreatedAtUtc,
            LastSeenUtc = summary.LastSeenUtc,
            LastMessagePreview = summary.LastMessagePreview,
            LastMessageStatus = summary.LastMessageStatus,
            Purged = summary.Purged,
            Origin = summary.Origin,
            IsPinned = summary.IsPinned,
            Archived = summary.Archived
        };
    }

    public static NodeChatBranchConversationResponse ToResponse(this NodeChatBranchResultDto branch)
    {
        ArgumentNullException.ThrowIfNull(branch);

        return new NodeChatBranchConversationResponse
        {
            SourceConversationId = branch.SourceConversationId,
            BranchedConversationId = branch.BranchedConversationId,
            CopiedMessageCount = branch.CopiedMessageCount
        };
    }

    public static NodeChatMessageFeedbackResponse ToResponse(this NodeChatMessageFeedbackDto feedback)
    {
        ArgumentNullException.ThrowIfNull(feedback);

        return new NodeChatMessageFeedbackResponse
        {
            MessageId = feedback.MessageId,
            ConversationId = feedback.ConversationId,
            Rating = feedback.Rating,
            Comment = feedback.Comment,
            CreatedAtUtc = feedback.CreatedAtUtc,
            UpdatedAtUtc = feedback.UpdatedAtUtc
        };
    }

    public static NodeChatMessageResponse ToResponse(this NodeChatPersistedMessageDto message)
    {
        ArgumentNullException.ThrowIfNull(message);

        return new NodeChatMessageResponse
        {
            MessageId = message.MessageId,
            ConversationId = message.ConversationId,
            RequestId = message.RequestId,
            Sequence = message.Sequence,
            Role = message.Role,
            Content = message.Content,
            Reasoning = message.Reasoning,
            Status = message.Status,
            CreatedAtUtc = message.CreatedAtUtc,
            UpdatedAtUtc = message.UpdatedAtUtc,
            Origin = message.Origin,
            Model = message.Model,
            Error = message.Error,
            InputTokens = message.InputCount,
            OutputTokens = message.OutputCount,
            TotalTokens = message.TotalCount,
            ReasoningTokens = message.ReasoningCount,
            ParentMessageId = message.ParentMessageId,
            VariantGroupId = message.VariantGroupId,
            FeedbackRating = message.FeedbackRating,
            FeedbackComment = message.FeedbackComment,
            // Surface the persisted ordered interleave verbatim; null for legacy messages (client synthesizes from
            // Reasoning). The DTO part records carry no transport-specific shape, so they pass through unchanged.
            Parts = message.Parts,
            // Per-response agent attribution snapshot (null for legacy turns + user messages; the client renders the
            // localized "Default Assistant" fallback when AgentName is null).
            AgentDefinitionId = message.AgentDefinitionId,
            AgentName = message.AgentName,
            // The reasoning effort used to generate this turn (null for legacy turns + user messages).
            ReasoningEffort = message.ReasoningEffort,
            // Whole-turn generation duration (null for legacy turns + user messages); drives the optional tps display.
            GenerationDurationMs = message.GenerationDurationMs,
            // Surface the persisted knowledge-base sources verbatim; null for legacy turns, non-knowledge turns, and
            // user messages. The DTO source records carry no transport-specific shape, so they pass through unchanged.
            Sources = message.Sources,
            ContextWindow = message.ContextWindow is { } contextWindow ? ToResponse(contextWindow) : null,
            FailureCategory = message.FailureCategory,
            Throughput = message.Throughput
        };
    }

    /// <summary>Maps the content-free context-window DTO to its REST mirror, field for field.</summary>
    public static NodeChatContextWindowResponse ToResponse(NodeChatContextWindowDto contextWindow)
    {
        ArgumentNullException.ThrowIfNull(contextWindow);

        return new NodeChatContextWindowResponse
        {
            Kind = contextWindow.Kind,
            ModelId = contextWindow.ModelId,
            WindowTokens = contextWindow.WindowTokens,
            ReservedOutputTokens = contextWindow.ReservedOutputTokens,
            UsableWindowTokens = contextWindow.UsableWindowTokens,
            SafetyMarginTokens = contextWindow.SafetyMarginTokens,
            ProviderInputTokens = contextWindow.ProviderInputTokens,
            ProviderOutputTokens = contextWindow.ProviderOutputTokens,
            ProviderReasoningTokens = contextWindow.ProviderReasoningTokens,
            RequestedReasoningBudgetTokens = contextWindow.RequestedReasoningBudgetTokens,
            ReasoningBudgetTokens = contextWindow.ReasoningBudgetTokens,
            Estimated = contextWindow.Estimated is { } estimate
                ? new NodeChatContextWindowEstimateResponse
                {
                    SystemPromptTokens = estimate.SystemPromptTokens,
                    InstructionsTokens = estimate.InstructionsTokens,
                    ToolSchemaTokens = estimate.ToolSchemaTokens,
                    ToolTemplatePreambleTokens = estimate.ToolTemplatePreambleTokens,
                    KnowledgeTokens = estimate.KnowledgeTokens,
                    AttachmentTokens = estimate.AttachmentTokens,
                    CompactionTokens = estimate.CompactionTokens,
                    ConversationTokens = estimate.ConversationTokens,
                    TotalTokens = estimate.TotalTokens
                }
                : null,
            Tools =
            [
                .. contextWindow.Tools.Select(static tool => new NodeChatContextWindowToolResponse
                {
                    Name = tool.Name,
                    Tokens = tool.Tokens
                })
            ],
            ToolsWithheldCount = contextWindow.ToolsWithheldCount,
            Trimmed = contextWindow.Trimmed is { } trim
                ? new NodeChatContextWindowTrimResponse
                {
                    MessagesDropped = trim.MessagesDropped,
                    ToolResultsTruncated = trim.ToolResultsTruncated,
                    ReasoningStripped = trim.ReasoningStripped
                }
                : null
        };
    }
}
