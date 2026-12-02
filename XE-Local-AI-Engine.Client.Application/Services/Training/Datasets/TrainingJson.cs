namespace XE_Local_AI_Engine.Client.Services.Training.Datasets;

using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>Shared serializer settings for every training JSON payload. Web defaults + string enums, matching the wire DTOs.</summary>
public static class TrainingJson
{
    /// <summary>A repeated key is malformed input, not a last-wins read nor a crash in a validator's dictionary.</summary>
    private static readonly JsonDocumentOptions DistinctKeys = new()
    {
        AllowDuplicateProperties = false
    };

    public static JsonSerializerOptions Options { get; } = Create();

    /// <summary>
    ///     Parses untrusted JSON (teacher or model output, stored sample content) without throwing: unparseable text, a
    ///     repeated key or a string or name that is no text (an escaped lone surrogate) is the returned problem.
    /// </summary>
    /// <remarks>Every string and name of a returned document reads, so no later read of it throws.</remarks>
    public static bool TryParse(string json, [NotNullWhen(true)] out JsonDocument? document, [NotNullWhen(false)] out string? problem) =>
        TryParse(() => JsonDocument.Parse(json, DistinctKeys), out document, out problem);

    /// <inheritdoc cref="TryParse(string, out JsonDocument?, out string?)" />
    public static bool TryParse(ReadOnlyMemory<byte> utf8Json, [NotNullWhen(true)] out JsonDocument? document, [NotNullWhen(false)] out string? problem) =>
        TryParse(() => JsonDocument.Parse(utf8Json, DistinctKeys), out document, out problem);

    private static bool TryParse(Func<JsonDocument> parse, [NotNullWhen(true)] out JsonDocument? document, [NotNullWhen(false)] out string? problem)
    {
        document = null;
        try
        {
            var parsed = parse();
            if (!ToolSchemaWireCheck.IsReadableText(parsed.RootElement))
            {
                parsed.Dispose();
                problem = ToolSchemaWireCheck.UnreadableTextProblem;
                return false;
            }

            document = parsed;
            problem = null;
            return true;
        }
        catch (JsonException exception)
        {
            problem = exception.Message;
            return false;
        }
        // The repeated-key check unescapes member names, and a lone surrogate escape in one throws there.
        catch (InvalidOperationException)
        {
            problem = ToolSchemaWireCheck.UnreadableTextProblem;
            return false;
        }
    }

    private static JsonSerializerOptions Create()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }
}
