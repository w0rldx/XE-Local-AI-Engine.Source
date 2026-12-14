namespace XE_Local_AI_Engine.AI.Agent.Tools.Implementation;

using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>
///     Builds and reads the structured repair messages a tool returns when a call cannot proceed.
/// </summary>
/// <remarks>
///     A well-shaped result rather than an exception turns the framework's function-invocation loop into the repair
///     loop: the model sees what was wrong plus the schema it must satisfy, and self-corrects on the next turn.
///     Messages are deliberately structural — they name the offending property and never echo the supplied argument
///     values — so a malformed call can never leak secrets into chat history, logs or telemetry.
/// </remarks>
internal readonly record struct ToolArgumentRepairResult(bool Disabled, string Reason)
{
    private const string InvalidArgumentsCode = "invalid_arguments";
    private const string DisabledCode = "tool_disabled";

    /// <summary>
    ///     Result for a call whose arguments failed validation, or that the handler could not parse: it carries the
    ///     specific <paramref name="reason" /> and the tool's <paramref name="expectedSchema" /> for a repaired retry.
    /// </summary>
    public static string InvalidArguments(string reason, JsonElement expectedSchema)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);

        return new JsonObject
        {
            ["error"] = InvalidArgumentsCode,
            ["reason"] = reason,
            ["expected_schema"] = expectedSchema.ValueKind == JsonValueKind.Undefined
                ? new JsonObject()
                : JsonNode.Parse(expectedSchema.GetRawText()),
            ["hint"] = "Correct the arguments to match expected_schema and call the tool again."
        }.ToJsonString();
    }

    /// <summary>
    ///     Terminal result for a tool that has exhausted its repair budget for the request, telling the model to stop
    ///     calling it rather than burn the remaining iteration budget on the same malformed call.
    /// </summary>
    public static string ToolDisabled(string toolName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);

        return new JsonObject
        {
            ["error"] = DisabledCode,
            ["reason"] = $"Tool '{toolName}' was disabled for this run after repeated invalid-argument calls.",
            ["hint"] = "Do not call this tool again during this run; continue without it."
        }.ToJsonString();
    }

    /// <summary>Both serializers write the error code first, before a long reason or schema can be cut.</summary>
    public static bool HasRepairPrefix(string result) =>
        result.StartsWith("{\"error\":\"" + InvalidArgumentsCode + "\",\"reason\":", StringComparison.Ordinal)
        || result.StartsWith("{\"error\":\"" + DisabledCode + "\",\"reason\":", StringComparison.Ordinal);

    /// <summary>Reads the repair marker shared by tool execution, disabled notices and chat feedback.</summary>
    public static ToolArgumentRepairResult? Read(string? result)
    {
        if (result is null || result.AsSpan().TrimStart() is not ['{', ..])
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(result);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("error", out var error)
                || error.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            var code = error.GetString();
            if (code is not (InvalidArgumentsCode or DisabledCode))
            {
                return null;
            }

            var reasonText = document.RootElement.TryGetProperty("reason", out var reason) && reason.ValueKind == JsonValueKind.String
                ? reason.GetString() ?? code
                : code;
            return new ToolArgumentRepairResult(code == DisabledCode, reasonText);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
