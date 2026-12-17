namespace XE_Local_AI_Engine.Client.Services.Chat.Compaction.State;

using System.Text.Json;
using XE_Local_AI_Engine.Client.Common;

/// <summary>Projects a persisted chat message onto the distiller's input, keeping tool calls as short excerpts.</summary>
internal static class ConversationStateSourceMessageMapper
{
    /// <summary>Per-excerpt cap for a tool call's arguments and its result.</summary>
    internal const int ToolExcerptChars = 400;

    public static ConversationStateSourceMessage Map(NodeChatPersistedMessageDto message, int anchorSequence)
    {
        ArgumentNullException.ThrowIfNull(message);

        // A tool part carries its call AND its collapsed result (NodeChatPartAccumulator); a legacy message has no parts.
        var tools = (message.Parts ?? [])
                    .Where(static part => string.Equals(part.Kind, NodeChatMessagePartKinds.Tool, StringComparison.Ordinal)
                                          && !string.IsNullOrWhiteSpace(part.Name))
                    .OrderBy(static part => part.Sequence)
                    .Select(static part => new ConversationStateToolPart
                    {
                        Name = part.Name!,
                        Path = part.State == NodeChatToolPartStates.Received ? FileArgument(part.Args) : null,
                        ArgumentsExcerpt = Excerpt(part.Args),
                        ResultExcerpt = Excerpt(part.Result)
                    })
                    .ToList();

        return new ConversationStateSourceMessage
        {
            Sequence = anchorSequence,
            Role = message.Role,
            Content = message.Content,
            Tools = tools
        };
    }

    private static string? FileArgument(string? json)
    {
        if (json is not { Length: > 0 and <= 65536 })
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object &&
                   (root.TryGetProperty("path", out var path) || root.TryGetProperty("filePath", out path)) &&
                   path.ValueKind == JsonValueKind.String
                ? path.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static IEnumerable<ConversationArtifact> References(ConversationStateSourceMessage message)
    {
        foreach (var tool in message.Tools)
        {
            if (tool.Path is { Length: > 0 and <= 120 } path && !path.Any(char.IsControl))
            {
                yield return new ConversationArtifact
                {
                    Sequence = message.Sequence,
                    Value = path
                };
            }
        }

        if (message.Role == "user")
        {
            var label = string.Empty;
            foreach (var word in TextTruncation.TruncateAtRuneBoundary(message.Content, 2048).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                var value = word.Trim('?', ',', '.', '"', '`', '(', ')');
                if (value.Length is >= 4 and <= 80 && value.Any(char.IsLetter) &&
                    ((value.Contains('-', StringComparison.Ordinal) && value.Any(char.IsDigit)) ||
                     (value.Contains('/', StringComparison.Ordinal) && value.Contains('.', StringComparison.Ordinal) && !value.Contains(':', StringComparison.Ordinal))))
                {
                    yield return new ConversationArtifact
                    {
                        Sequence = message.Sequence,
                        Value = label + value
                    };
                }

                // Preserve the noun that disambiguates an identifier from a version, ticket or channel.
                label = value.Length is >= 2 and <= 24 && value.All(char.IsLetter) ? value + " " : string.Empty;
            }
        }
    }

    internal static string? Excerpt(string? value) =>
        value is null ? null : TextTruncation.TruncateAtRuneBoundary(value, ToolExcerptChars);
}
