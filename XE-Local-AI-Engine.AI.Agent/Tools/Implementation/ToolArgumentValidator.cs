namespace XE_Local_AI_Engine.AI.Agent.Tools.Implementation;

using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

/// <summary>
///     Applies tolerant coercion and then structural validation to the arguments a model supplied for a tool call,
///     using the tool's own model-visible JSON schema.
/// </summary>
/// <remarks>
///     Coercion first fixes what small local models get wrong most often — a number sent as a string, a boolean sent as
///     text, a lone value where an array is expected — rewriting in place so a well-intentioned call is not bounced on
///     a formatting nit. Validation then checks the request is answerable: required properties present, declared types
///     roughly matched, and, for the app's own tools, no undeclared properties. It stays permissive where the schema is
///     loose, so it never rejects a call a correct handler would have accepted.
/// </remarks>
internal static class ToolArgumentValidator
{
    private static readonly TimeSpan PatternTimeout = TimeSpan.FromMilliseconds(100);

    /// <summary>
    ///     Coerces common small-model argument mistakes in <paramref name="arguments" /> in place, then validates the
    ///     post-coercion arguments against <paramref name="schema" />.
    /// </summary>
    /// <remarks>
    ///     Returns the first structural problem found, or <see cref="ToolArgumentValidation.Valid" />. With
    ///     <paramref name="rejectUnknownProperties" /> false the undeclared-property check is skipped and extra keys
    ///     pass through — for third-party MCP tools whose published schemas may under-declare their inputs — while the
    ///     required and type checks still apply. With it true, for the app's own tools whose schemas fully enumerate
    ///     their inputs, an undeclared key is treated as a hallucinated property and rejected.
    /// </remarks>
    public static ToolArgumentValidation CoerceAndValidate(JsonElement schema,
        IDictionary<string, object?> arguments,
        bool rejectUnknownProperties = true)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        // A non-object schema (or one with no property map) carries nothing to validate against; accept as-is rather
        // than inventing constraints the tool never declared.
        if (schema.ValueKind != JsonValueKind.Object)
        {
            return ToolArgumentValidation.Valid();
        }

        var hasProperties = schema.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object;
        var wasCoerced = false;

        if (hasProperties)
        {
            wasCoerced = Coerce(properties, arguments);
        }

        if (TryFindRequiredViolation(schema, arguments, out var requiredReason))
        {
            return ToolArgumentValidation.Invalid(requiredReason);
        }

        if (!hasProperties)
        {
            // Without a property map only an explicit additionalProperties:false constrains the keys.
            return rejectUnknownProperties
                   && schema.TryGetProperty("additionalProperties", out var additional)
                   && additional.ValueKind == JsonValueKind.False
                   && TryFindUnknownPropertyViolation(schema, properties, arguments, out var closedReason)
                ? ToolArgumentValidation.Invalid(closedReason)
                : ToolArgumentValidation.Valid(wasCoerced);
        }

        if (TryFindTypeViolation(properties, arguments, out var typeReason))
        {
            return ToolArgumentValidation.Invalid(typeReason);
        }

        if (rejectUnknownProperties && TryFindUnknownPropertyViolation(schema, properties, arguments, out var unknownReason))
        {
            return ToolArgumentValidation.Invalid(unknownReason);
        }

        return ToolArgumentValidation.Valid(wasCoerced);
    }

    private static bool Coerce(JsonElement properties, IDictionary<string, object?> arguments)
    {
        var wasCoerced = false;
        foreach (var key in arguments.Keys.ToList())
        {
            if (!properties.TryGetProperty(key, out var propertySchema))
            {
                continue;
            }

            var targets = SchemaTypes(propertySchema);
            if (targets.Count == 0)
            {
                continue;
            }

            var value = arguments[key];
            var kind = KindOf(value);

            // Single value where an array is expected → wrap it as an array of one.
            if (targets.Contains("array", StringComparer.Ordinal) && kind is not JsonKind.Array and not JsonKind.Null)
            {
                arguments[key] = new List<object?>
                {
                    value
                };
                wasCoerced = true;
                continue;
            }

            if (kind != JsonKind.String)
            {
                continue;
            }

            var text = AsString(value);
            if (text is null)
            {
                continue;
            }

            // Boolean sent as the string "true"/"false".
            if (targets.Contains("boolean", StringComparer.Ordinal) && TryParseBoolean(text, out var parsedBool))
            {
                arguments[key] = parsedBool;
                wasCoerced = true;
                continue;
            }

            // Number sent as a quoted string.
            var wantsInteger = targets.Contains("integer", StringComparer.Ordinal);
            var wantsNumber = wantsInteger || targets.Contains("number", StringComparer.Ordinal);
            if (wantsNumber && TryParseNumber(text, wantsInteger, out var parsedNumber))
            {
                arguments[key] = parsedNumber;
                wasCoerced = true;
            }
        }

        return wasCoerced;
    }

    private static bool TryFindRequiredViolation(JsonElement schema, IDictionary<string, object?> arguments, out string reason)
    {
        reason = string.Empty;
        if (!schema.TryGetProperty("required", out var required) || required.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var entry in required.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            var name = entry.GetString();
            if (string.IsNullOrEmpty(name))
            {
                continue;
            }

            // Present-but-null counts as missing for a required property.
            if (!arguments.TryGetValue(name, out var value) || KindOf(value) == JsonKind.Null)
            {
                reason = $"Required property '{name}' is missing.";
                return true;
            }
        }

        return false;
    }

    private static bool TryFindTypeViolation(JsonElement properties, IDictionary<string, object?> arguments, out string reason)
    {
        reason = string.Empty;
        foreach (var (key, value) in arguments)
        {
            if (!properties.TryGetProperty(key, out var propertySchema))
            {
                continue;
            }

            var targets = SchemaTypes(propertySchema);
            if (targets.Count == 0)
            {
                continue;
            }

            var kind = KindOf(value);

            // A null or an unrecognized CLR shape is not treated as a type violation: null optionals are tolerated and
            // an unknown shape is something this structural check has no opinion on.
            if (kind is JsonKind.Null or JsonKind.Unknown)
            {
                continue;
            }

            if (!targets.Any(target => Matches(target, kind)))
            {
                reason = $"Property '{key}' should be of type {string.Join(" or ", targets)}.";
                return true;
            }
        }

        return false;
    }

    private static bool TryFindUnknownPropertyViolation(JsonElement schema,
        JsonElement properties,
        IDictionary<string, object?> arguments,
        out string reason)
    {
        reason = string.Empty;

        // Reached only under strict validation. An explicit opt-in to extra properties is honored; otherwise an
        // undescribed argument is a hallucinated key and is rejected — stricter than JSON Schema's own default.
        if (schema.TryGetProperty("additionalProperties", out var additional)
            && additional.ValueKind is JsonValueKind.True or JsonValueKind.Object)
        {
            return false;
        }

        foreach (var key in arguments.Keys)
        {
            var declared = properties.ValueKind == JsonValueKind.Object && properties.TryGetProperty(key, out _);
            if (!declared && !MatchesPatternProperty(schema, key))
            {
                reason = $"Unknown property '{key}' is not part of this tool's schema.";
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether a <c>patternProperties</c> pattern declares <paramref name="key" />; its value schema is not checked.</summary>
    private static bool MatchesPatternProperty(JsonElement schema, string key)
    {
        if (!schema.TryGetProperty("patternProperties", out var patterns) || patterns.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (var pattern in patterns.EnumerateObject())
        {
            try
            {
                // JSON Schema patterns are ECMA-262, where \d and \w are ASCII; .NET's default reads them as Unicode.
                // A \S inside a class has no spelling over the explicit set, so that pattern stays permissive.
                if (WithEcmaSemantics(pattern.Name) is not { } ecmaPattern
                    || Regex.IsMatch(key, ecmaPattern, RegexOptions.ECMAScript, PatternTimeout))
                {
                    return true;
                }
            }
            catch (Exception exception) when (exception is ArgumentException or RegexMatchTimeoutException)
            {
                // A pattern .NET cannot evaluate is no evidence against the key, so it stays permissive.
                return true;
            }
        }

        return false;
    }

    /// <summary>
    ///     <paramref name="pattern" /> rewritten so .NET's ECMAScript mode reads <c>\s</c>, <c>\S</c>, <c>$</c> and
    ///     <c>.</c> as ECMA-262 does; null for a <c>\S</c> inside a character class.
    /// </summary>
    private static string? WithEcmaSemantics(string pattern)
    {
        const string Whitespace = @"\t\n\v\f\r    -     　﻿";
        var rewritten = new StringBuilder(pattern.Length);
        var inClass = false;
        var index = 0;
        while (index < pattern.Length)
        {
            var current = pattern[index++];
            if (current != '\\' || index == pattern.Length)
            {
                // Outside a class, ECMA-262's $ (no multiline flag) is the end of input only and . matches no line
                // terminator; .NET's $ also matches before a final \n and its . matches \r, U+2028 and U+2029.
                _ = (inClass, current) switch
                {
                    (false, '$') => rewritten.Append(@"\z"),
                    (false, '.') => rewritten.Append("[^\n\r\u2028\u2029]"),
                    _ => rewritten.Append(current)
                };
                inClass = current == '[' || (inClass && current != ']');
                continue;
            }

            var escaped = pattern[index++];
            if (escaped == 'S' && inClass)
            {
                return null;
            }

            _ = escaped switch
            {
                's' => rewritten.Append(inClass ? Whitespace : $"[{Whitespace}]"),
                'S' => rewritten.Append($"[^{Whitespace}]"),
                _ => rewritten.Append(current).Append(escaped)
            };
        }

        return rewritten.ToString();
    }

    private static IReadOnlyList<string> SchemaTypes(JsonElement propertySchema)
    {
        if (propertySchema.ValueKind != JsonValueKind.Object || !propertySchema.TryGetProperty("type", out var type))
        {
            return [];
        }

        return type.ValueKind switch
        {
            JsonValueKind.String when type.GetString() is { Length: > 0 } single => [single],
            JsonValueKind.Array => type.EnumerateArray()
                                       .Where(static item => item.ValueKind == JsonValueKind.String)
                                       .Select(static item => item.GetString()!)
                                       .Where(static name => !string.IsNullOrEmpty(name))
                                       .ToList(),
            _ => []
        };
    }

    private static bool Matches(string schemaType, JsonKind kind)
    {
        return schemaType switch
        {
            "string" => kind == JsonKind.String,
            "boolean" => kind == JsonKind.Boolean,
            "integer" => kind == JsonKind.Integer,
            "number" => kind is JsonKind.Number or JsonKind.Integer,
            "array" => kind == JsonKind.Array,
            "object" => kind == JsonKind.Object,
            "null" => kind == JsonKind.Null,
            _ => true
        };
    }

    private static bool TryParseBoolean(string text, out bool value)
    {
        var trimmed = text.Trim();
        if (string.Equals(trimmed, "true", StringComparison.OrdinalIgnoreCase))
        {
            value = true;
            return true;
        }

        if (string.Equals(trimmed, "false", StringComparison.OrdinalIgnoreCase))
        {
            value = false;
            return true;
        }

        value = false;
        return false;
    }

    private static bool TryParseNumber(string text, bool preferInteger, out object value)
    {
        var trimmed = text.Trim();
        if (preferInteger && long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var asLong))
        {
            value = asLong;
            return true;
        }

        if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var asDouble))
        {
            // An integer target that arrived as "5.0": keep it integral so the downstream type check is satisfied.
            if (preferInteger && double.IsInteger(asDouble))
            {
                value = (long)asDouble;
                return true;
            }

            value = asDouble;
            return true;
        }

        value = 0d;
        return false;
    }

    private static string? AsString(object? value)
    {
        try
        {
            return value switch
            {
                string text => text,
                JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
                _ => null
            };
        }
        catch (InvalidOperationException)
        {
            // An escaped lone surrogate is no text to coerce; the type check then names the mismatch.
            return null;
        }
    }

    private static JsonKind KindOf(object? value)
    {
        switch (value)
        {
            case null:
                return JsonKind.Null;
            case JsonElement element:
                return element.ValueKind switch
                {
                    JsonValueKind.Object => JsonKind.Object,
                    JsonValueKind.Array => JsonKind.Array,
                    JsonValueKind.String => JsonKind.String,
                    JsonValueKind.Number => element.TryGetInt64(out _) ? JsonKind.Integer : JsonKind.Number,
                    JsonValueKind.True or JsonValueKind.False => JsonKind.Boolean,
                    JsonValueKind.Null => JsonKind.Null,
                    _ => JsonKind.Unknown
                };
            case bool:
                return JsonKind.Boolean;
            case string:
                return JsonKind.String;
            case sbyte or byte or short or ushort or int or uint or long or ulong:
                return JsonKind.Integer;
            case float or double or decimal:
                return JsonKind.Number;
            case IEnumerable:
                return JsonKind.Array;
            default:
                return JsonKind.Object;
        }
    }

    private enum JsonKind
    {
        Null,
        Boolean,
        Integer,
        Number,
        String,
        Array,
        Object,
        Unknown
    }
}
