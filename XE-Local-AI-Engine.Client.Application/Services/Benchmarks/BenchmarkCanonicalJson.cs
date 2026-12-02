namespace XE_Local_AI_Engine.Client.Services.Benchmarks;

using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using XE_Local_AI_Engine.Client.Common;

/// <summary>
///     Canonical JSON for the benchmark launch evidence — the persisted launch receipt and the runtime environment
///     facts — plus the SHA-256 over it that makes two runs' evidence comparable by a single value.
/// </summary>
/// <remarks>
///     Canonical means: object members emitted in ordinal name order (so a later reordering of a record's properties
///     cannot change a stored hash), nothing omitted (<see cref="JsonIgnoreCondition.Never" />, so a member that turns
///     <see langword="null" /> is a visible difference rather than an absence), no indentation, invariant formatting
///     throughout, and enums written as camel-case NAMES — an ordinal would silently re-label every stored receipt the
///     day a member is inserted, and it reaches the UI as a number nobody can read.
/// </remarks>
public static class BenchmarkCanonicalJson
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        WriteIndented = false,
        Converters =
        {
            new JsonStringEnumConverter(JsonNamingPolicy.CamelCase)
        }
    };

    /// <summary>The canonical JSON text for <paramref name="value" />.</summary>
    public static string Serialize<T>(T value)
    {
        using var document = JsonSerializer.SerializeToDocument(value, SerializerOptions);
        return Write(document.RootElement, canonicalNumbers: false);
    }

    /// <summary>The canonical JSON text for a parsed document, with every number also written in one exact canonical form, so 1, 1.0 and 1e0 agree.</summary>
    /// <remarks>
    ///     For a digest recomputed from its source each time, such as a tool schema's. <see cref="Serialize{T}" /> keeps each number's text,
    ///     so the hashes already persisted over it cannot change. Two numbers agree exactly when they are mathematically equal: nothing is rounded.
    /// </remarks>
    public static string SerializeWithCanonicalNumbers(JsonElement element) =>
        Write(element, canonicalNumbers: true);

    /// <summary>
    ///     Reads a document this class wrote back into its record. Same options, so the camel-case enum NAMES it
    ///     emitted bind again — the default converter would reject them as non-numeric.
    /// </summary>
    public static T? Deserialize<T>(ReadOnlySpan<byte> canonicalJson) =>
        JsonSerializer.Deserialize<T>(canonicalJson, SerializerOptions);

    /// <summary>The lowercase-hex SHA-256 of an already-canonical JSON document.</summary>
    public static string Hash(string canonicalJson)
    {
        ArgumentNullException.ThrowIfNull(canonicalJson);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalJson)));
    }

    /// <summary>The lowercase-hex SHA-256 of <paramref name="value" />'s canonical JSON.</summary>
    public static string HashOf<T>(T value) =>
        Hash(Serialize(value));

    private static string Write(JsonElement element, bool canonicalNumbers) =>
        Encoding.UTF8.GetString(Utf8JsonBuffer.Write(writer => WriteCanonical(element, writer, canonicalNumbers)));

    private static void WriteCanonical(JsonElement element, Utf8JsonWriter writer, bool canonicalNumbers)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject().OrderBy(static member => member.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    WriteCanonical(property.Value, writer, canonicalNumbers);
                }

                writer.WriteEndObject();
                return;

            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteCanonical(item, writer, canonicalNumbers);
                }

                writer.WriteEndArray();
                return;

            case JsonValueKind.Number when canonicalNumbers:
                writer.WriteRawValue(CanonicalNumber(element.GetRawText()));
                return;

            default:
                element.WriteTo(writer);
                return;
        }
    }

    /// <summary>A JSON number literal as its sign, its significant digits without leading or trailing zeros, and an integer exponent; zero is 0.</summary>
    private static string CanonicalNumber(string literal)
    {
        var exponentAt = literal.IndexOfAny(['e', 'E']);
        var exponent = exponentAt < 0 ? BigInteger.Zero : BigInteger.Parse(literal.AsSpan(exponentAt + 1), CultureInfo.InvariantCulture);
        var mantissa = exponentAt < 0 ? literal : literal[..exponentAt];
        var unsigned = mantissa.TrimStart('-');
        var point = unsigned.IndexOf('.', StringComparison.Ordinal);
        if (point >= 0)
        {
            exponent -= unsigned.Length - point - 1;
        }

        var significant = unsigned.Replace(".", string.Empty, StringComparison.Ordinal).TrimStart('0');
        var digits = significant.TrimEnd('0');
        if (digits.Length == 0)
        {
            return "0";
        }

        exponent += significant.Length - digits.Length;
        return string.Create(CultureInfo.InvariantCulture, $"{(literal.StartsWith('-') ? "-" : "")}{digits}e{exponent}");
    }
}
