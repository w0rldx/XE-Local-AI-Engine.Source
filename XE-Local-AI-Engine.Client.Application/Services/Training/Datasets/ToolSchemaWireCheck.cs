namespace XE_Local_AI_Engine.Client.Services.Training.Datasets;

using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>
///     Refuses a tool parameter schema that evaluation's OpenAI adapter cannot send, so it never reaches training or
///     evaluation.
/// </summary>
/// <remarks>
///     The adapter reads <c>type</c> (string), <c>required</c> (strings) and <c>properties</c> (object) into typed
///     members, names matched case-insensitively, null meaning absent; anything else throws on every request. Other
///     keywords, <c>additionalProperties</c> included, pass verbatim. Every non-object root is refused, null by the
///     stricter <see cref="NullRootProblem" /> rule. A blank or unparseable schema becomes the open object. Pinned per
///     shape by <c>EvaluationToolSchemaShapeWireTests</c>.
/// </remarks>
public static class ToolSchemaWireCheck
{
    /// <summary>The null-root rule's problem text: the one refusal for a shape the adapter can send.</summary>
    internal const string NullRootProblem = "its root is null, which no chat template renders as a tool's parameters.";

    /// <summary>The adapter also throws on an escaped lone surrogate in any string or name of a schema, nested ones too.</summary>
    internal const string UnreadableTextProblem = "a string or name in it is not valid text (a lone surrogate escape).";

    /// <summary>Stricter than the adapter, which sends any root type: arguments are always an object, so no call could satisfy another.</summary>
    internal const string NonObjectRootTypeProblem = "its root 'type' is not \"object\", and tool arguments are always a JSON object.";

    /// <summary>
    ///     Stricter than the adapter, which sends the literal: llama-server's JSON parser (nlohmann, llama.cpp b11669)
    ///     refuses a number past the double range (error 406), and the trainer would render it as Infinity.
    /// </summary>
    internal const string OverflowingNumberProblem = "a number in it is past the double range, which llama-server refuses.";

    private static readonly string[] WireKeywords = ["type", "required", "properties", "additionalProperties"];

    private static readonly JsonElement OpenObject = JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone();

    /// <summary>The first tool whose schema cannot be sent, as an operator-facing message naming it; null when all can.</summary>
    public static string? RefusalOrNull(IEnumerable<DatasetToolSnapshotV1> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        return tools.Select(static tool => RefusalOrNull(tool.Name, tool.ParameterSchema)).FirstOrDefault(static refusal => refusal is not null);
    }

    /// <summary>Why <paramref name="toolName" />'s schema cannot be sent, naming the tool; null when it can.</summary>
    public static string? RefusalOrNull(string toolName, string? parameterSchema)
    {
        var problem = ProblemOrNull(parameterSchema);
        return problem is null ? null : $"The parameter schema of tool '{toolName}' cannot be sent to a model: {problem}";
    }

    private static string? ProblemOrNull(string? parameterSchema)
    {
        if (string.IsNullOrWhiteSpace(parameterSchema))
        {
            return null;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(parameterSchema);
        }
        catch (JsonException)
        {
            return null;
        }

        using (document)
        {
            var root = document.RootElement;
            // The null-root rule, stricter than the adapter on purpose: the adapter sends a null root as "parameters":null,
            // but no chat template renders a null parameter object as a usable tool, so the model would be offered nothing.
            if (root.ValueKind == JsonValueKind.Null)
            {
                return NullRootProblem;
            }

            if (root.ValueKind != JsonValueKind.Object)
            {
                return "its root is not a JSON object.";
            }

            if (!IsReadableText(root))
            {
                return UnreadableTextProblem;
            }

            if (HasOverflowingNumber(root))
            {
                return OverflowingNumberProblem;
            }

            foreach (var member in root.EnumerateObject())
            {
                var value = member.Value;
                var problem = value.ValueKind == JsonValueKind.Null
                    ? null
                    : member.Name switch
                    {
                        _ when Is(member.Name, "type") && value.ValueKind != JsonValueKind.String => "'type' is not a string.",
                        _ when Is(member.Name, "properties") && value.ValueKind != JsonValueKind.Object => "'properties' is not an object.",
                        _ when Is(member.Name, "required") && (value.ValueKind != JsonValueKind.Array
                                                               || value.EnumerateArray().Any(static item => item.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)))
                            => "'required' is not an array of strings.",
                        _ => null
                    };
                if (problem is not null)
                {
                    return problem;
                }
            }

            // The adapter's last spelling wins, as WireSchema reads it.
            var type = root.EnumerateObject().LastOrDefault(static member => Is(member.Name, "type")).Value;
            return type.ValueKind == JsonValueKind.String && !string.Equals(type.GetString(), "object", StringComparison.Ordinal)
                ? NonObjectRootTypeProblem
                : null;
        }
    }

    /// <summary>The <c>parameters</c> the adapter sends for a stored schema, for validating arguments against.</summary>
    /// <remarks>
    ///     Blank or unparseable is the open-object fallback. The four keywords take their canonical names, the last
    ///     duplicate winning; null <c>type</c>, <c>required</c> or <c>properties</c> drop; absent ones default to
    ///     <c>"object"</c>, <c>[]</c>, <c>{}</c> and <c>false</c>; <c>required</c> loses duplicates.
    /// </remarks>
    public static JsonElement WireSchema(string? parameterSchema)
    {
        JsonElement schema;
        try
        {
            // Same fallback as DeclaredOnlyAIFunction.
            schema = string.IsNullOrWhiteSpace(parameterSchema) ? OpenObject : JsonSerializer.Deserialize<JsonElement>(parameterSchema);
        }
        catch (JsonException)
        {
            schema = OpenObject;
        }

        if (schema.ValueKind != JsonValueKind.Object)
        {
            return schema;
        }

        var members = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var member in schema.EnumerateObject())
        {
            members[Array.Find(WireKeywords, keyword => Is(member.Name, keyword)) ?? member.Name] = member.Value;
        }

        var wire = new JsonObject();
        AddKeyword(wire, members, "type", fallback: "object");
        AddKeyword(wire, members, "required", fallback: new JsonArray());
        if (wire["required"] is JsonArray required)
        {
            wire["required"] = new JsonArray([.. required.DistinctBy(static item => item?.ToJsonString(), StringComparer.Ordinal).Select(static item => item?.DeepClone())]);
        }

        AddKeyword(wire, members, "properties", fallback: new JsonObject());
        if (members.TryGetValue("properties", out var properties) && properties.ValueKind == JsonValueKind.Object)
        {
            // The adapter reads the map into a dictionary, so a duplicate property name keeps its last schema.
            var map = new JsonObject();
            foreach (var property in properties.EnumerateObject())
            {
                map[property.Name] = JsonNode.Parse(property.Value.GetRawText());
            }

            wire["properties"] = map;
        }

        // additionalProperties keeps an explicit null.
        wire["additionalProperties"] = members.TryGetValue("additionalProperties", out var additional) ? JsonNode.Parse(additional.GetRawText()) : JsonValue.Create(false);
        foreach (var (name, value) in members.Where(static member => !WireKeywords.Contains(member.Key, StringComparer.Ordinal)))
        {
            wire[name] = JsonNode.Parse(value.GetRawText());
        }

        return JsonSerializer.SerializeToElement(wire);
    }

    private static void AddKeyword(JsonObject wire, Dictionary<string, JsonElement> members, string keyword, JsonNode fallback)
    {
        if (!members.TryGetValue(keyword, out var value))
        {
            wire[keyword] = fallback;
        }
        else if (value.ValueKind != JsonValueKind.Null)
        {
            wire[keyword] = JsonNode.Parse(value.GetRawText());
        }
    }

    /// <summary>
    ///     Whether every string and member name in <paramref name="element" /> reads as text. An escaped lone surrogate
    ///     parses but does not read: the adapter throws on it anywhere in a schema, and the mock engine on it in arguments.
    /// </summary>
    internal static bool IsReadableText(JsonElement element)
    {
        try
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.String:
                    _ = element.GetString();
                    return true;
                case JsonValueKind.Object:
                    foreach (var property in element.EnumerateObject())
                    {
                        // Reading the name unescapes it, which is where a lone surrogate in a key throws.
                        _ = property.Name;
                        if (!IsReadableText(property.Value))
                        {
                            return false;
                        }
                    }

                    return true;
                case JsonValueKind.Array:
                    return element.EnumerateArray().All(IsReadableText);
                default:
                    return true;
            }
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static bool HasOverflowingNumber(JsonElement element) =>
        element.ValueKind switch
        {
            JsonValueKind.Number => !element.TryGetDouble(out var value) || !double.IsFinite(value),
            JsonValueKind.Object => element.EnumerateObject().Any(static property => HasOverflowingNumber(property.Value)),
            JsonValueKind.Array => element.EnumerateArray().Any(HasOverflowingNumber),
            _ => false
        };

    private static bool Is(string name, string keyword) =>
        string.Equals(name, keyword, StringComparison.OrdinalIgnoreCase);
}
