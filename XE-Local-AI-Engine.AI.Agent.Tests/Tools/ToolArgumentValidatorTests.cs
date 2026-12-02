namespace XE_Local_AI_Engine.AI.Agent.Tests.Tools;

using System.Text.Json;
using XE_Local_AI_Engine.AI.Agent.Tools.Implementation;
using XE_Local_AI_Engine.Tests.Testing;

[Category(TestCategories.Unit)]
public sealed class ToolArgumentValidatorTests
{
    private const string ObjectSchema = """
                                        {"type":"object","properties":{"path":{"type":"string"},"count":{"type":"integer"},"ratio":{"type":"number"},"enabled":{"type":"boolean"},"tags":{"type":"array"}},"required":["path"]}
                                        """;

    [Test]
    public void CoerceAndValidate_AllValid_ReturnsValid()
    {
        var arguments = Args(("path", "a.txt"), ("count", 3L), ("enabled", true));

        var result = ToolArgumentValidator.CoerceAndValidate(Schema(ObjectSchema), arguments);

        AssertEx.True(result.IsValid, result.Reason);
    }

    [Test]
    public void CoerceAndValidate_MissingRequiredProperty_ReturnsInvalidNamingIt()
    {
        var arguments = Args(("count", 3L));

        var result = ToolArgumentValidator.CoerceAndValidate(Schema(ObjectSchema), arguments);

        AssertEx.False(result.IsValid);
        AssertEx.Contains(result.Reason, "path");
        AssertEx.Contains(result.Reason, "missing");
    }

    [Test]
    public void CoerceAndValidate_RequiredPropertyPresentButNull_TreatedAsMissing()
    {
        var arguments = Args(("path", null));

        var result = ToolArgumentValidator.CoerceAndValidate(Schema(ObjectSchema), arguments);

        AssertEx.False(result.IsValid);
        AssertEx.Contains(result.Reason, "path");
    }

    [Test]
    public void CoerceAndValidate_UnknownProperty_ReturnsInvalid()
    {
        var arguments = Args(("path", "a.txt"), ("bogus", "x"));

        var result = ToolArgumentValidator.CoerceAndValidate(Schema(ObjectSchema), arguments);

        AssertEx.False(result.IsValid);
        AssertEx.Contains(result.Reason, "bogus");
    }

    [Test]
    public void CoerceAndValidate_UnknownProperty_AllowedWhenAdditionalPropertiesTrue()
    {
        const string schema = """{"type":"object","properties":{"path":{"type":"string"}},"additionalProperties":true}""";
        var arguments = Args(("path", "a.txt"), ("extra", "ok"));

        var result = ToolArgumentValidator.CoerceAndValidate(Schema(schema), arguments);

        AssertEx.True(result.IsValid, result.Reason);
    }

    [Test]
    public void CoerceAndValidate_UnknownProperty_AllowedWhenRejectUnknownPropertiesFalse()
    {
        // Non-strict mode (third-party MCP tools): an undeclared key passes through rather than being rejected.
        var arguments = Args(("path", "a.txt"), ("undeclared", "x"));

        var result = ToolArgumentValidator.CoerceAndValidate(Schema(ObjectSchema), arguments, rejectUnknownProperties: false);

        AssertEx.True(result.IsValid, result.Reason);
    }

    [Test]
    public void CoerceAndValidate_NonStrict_StillEnforcesRequiredProperties()
    {
        // Relaxing the unknown-property check must not relax the required check.
        var arguments = Args(("count", 3L), ("undeclared", "x"));

        var result = ToolArgumentValidator.CoerceAndValidate(Schema(ObjectSchema), arguments, rejectUnknownProperties: false);

        AssertEx.False(result.IsValid);
        AssertEx.Contains(result.Reason, "path");
        AssertEx.Contains(result.Reason, "missing");
    }

    [Test]
    public void CoerceAndValidate_NonStrict_StillEnforcesDeclaredTypes()
    {
        // A declared property with the wrong type is still rejected in non-strict mode.
        var arguments = Args(("path", "a.txt"), ("count", new Dictionary<string, object?>()), ("undeclared", "x"));

        var result = ToolArgumentValidator.CoerceAndValidate(Schema(ObjectSchema), arguments, rejectUnknownProperties: false);

        AssertEx.False(result.IsValid);
        AssertEx.Contains(result.Reason, "count");
    }

    [Test]
    public void CoerceAndValidate_TypeMismatch_ReturnsInvalidNamingProperty()
    {
        // "count" is an integer; an object cannot be coerced and must be reported.
        var arguments = Args(("path", "a.txt"), ("count", new Dictionary<string, object?>()));

        var result = ToolArgumentValidator.CoerceAndValidate(Schema(ObjectSchema), arguments);

        AssertEx.False(result.IsValid);
        AssertEx.Contains(result.Reason, "count");
    }

    [Test]
    public void CoerceAndValidate_NumericStringForInteger_CoercedToLongAndValid()
    {
        var arguments = Args(("path", "a.txt"), ("count", "42"));

        var result = ToolArgumentValidator.CoerceAndValidate(Schema(ObjectSchema), arguments);

        AssertEx.True(result.IsValid, result.Reason);
        AssertEx.True(arguments["count"] is 42L, "the numeric string must be coerced to a long");
    }

    [Test]
    public void CoerceAndValidate_NumericStringForNumber_CoercedToDouble()
    {
        var arguments = Args(("path", "a.txt"), ("ratio", "1.5"));

        var result = ToolArgumentValidator.CoerceAndValidate(Schema(ObjectSchema), arguments);

        AssertEx.True(result.IsValid, result.Reason);
        AssertEx.True(arguments["ratio"] is 1.5d, "the numeric string must be coerced to a double");
    }

    [Test]
    public void CoerceAndValidate_BooleanString_Coerced()
    {
        var arguments = Args(("path", "a.txt"), ("enabled", "true"));

        var result = ToolArgumentValidator.CoerceAndValidate(Schema(ObjectSchema), arguments);

        AssertEx.True(result.IsValid, result.Reason);
        AssertEx.True(arguments["enabled"] is true, "the boolean string must be coerced to a bool");
    }

    [Test]
    public void CoerceAndValidate_SingleValueForArray_WrappedInArrayOfOne()
    {
        var arguments = Args(("path", "a.txt"), ("tags", "solo"));

        var result = ToolArgumentValidator.CoerceAndValidate(Schema(ObjectSchema), arguments);

        AssertEx.True(result.IsValid, result.Reason);
        var wrapped = arguments["tags"] as IReadOnlyList<object?> ?? throw new AssertionException("expected an array");
        AssertEx.Equal(1, wrapped.Count);
        AssertEx.Equal("solo", wrapped[0] as string);
    }

    [Test]
    public void CoerceAndValidate_JsonElementArguments_AreUnderstood()
    {
        using var document = JsonDocument.Parse("""{"path":"a.txt","count":7}""");
        var arguments = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var property in document.RootElement.EnumerateObject())
        {
            arguments[property.Name] = property.Value.Clone();
        }

        var result = ToolArgumentValidator.CoerceAndValidate(Schema(ObjectSchema), arguments);

        AssertEx.True(result.IsValid, result.Reason);
    }

    [Test]
    public void CoerceAndValidate_NonObjectSchema_ReturnsValid()
    {
        var arguments = Args(("anything", "goes"));

        var result = ToolArgumentValidator.CoerceAndValidate(Schema("""{"type":"string"}"""), arguments);

        AssertEx.True(result.IsValid, result.Reason);
    }

    [Test]
    public void CoerceAndValidate_SchemaWithoutProperties_OnlyEnforcesRequired()
    {
        const string schema = """{"type":"object","required":["path"]}""";

        var missing = ToolArgumentValidator.CoerceAndValidate(Schema(schema), Args(("other", "x")));
        AssertEx.False(missing.IsValid);

        var present = ToolArgumentValidator.CoerceAndValidate(Schema(schema), Args(("path", "a.txt"), ("other", "x")));
        AssertEx.True(present.IsValid, present.Reason);
    }

    [Test]
    public void CoerceAndValidate_ClosedSchemaWithoutProperties_RejectsUndeclaredKeysOnlyWhenStrict()
    {
        const string schema = """{"type":"object","properties":null,"additionalProperties":false}""";

        var strict = ToolArgumentValidator.CoerceAndValidate(Schema(schema), One("path", "a.txt"));
        AssertEx.False(strict.IsValid);
        AssertEx.Contains(strict.Reason, "Unknown property 'path'");

        AssertEx.True(ToolArgumentValidator.CoerceAndValidate(Schema(schema), Args()).IsValid);
        AssertEx.True(ToolArgumentValidator.CoerceAndValidate(Schema(schema), One("path", "a.txt"), rejectUnknownProperties: false).IsValid);
    }

    [Test]
    [Arguments("""{"type":"object","properties":{},"patternProperties":{"^x_":{"type":"string"}},"additionalProperties":false}""", "x_path", true)]
    [Arguments("""{"type":"object","properties":{},"patternProperties":{"^x_":{"type":"string"}},"additionalProperties":false}""", "path", false)]
    [Arguments("""{"type":"object","patternProperties":{"^x_":{}},"additionalProperties":false}""", "x_path", true)]
    // A pattern .NET cannot parse is no evidence against the key.
    [Arguments("""{"type":"object","properties":{},"patternProperties":{"(":{}},"additionalProperties":false}""", "path", true)]
    // Patterns are ECMA-262: \d and \w are ASCII, so an Arabic-Indic digit or an accented letter matches neither.
    [Arguments("""{"type":"object","patternProperties":{"^x_\\d+$":{}},"additionalProperties":false}""", "x_12", true)]
    [Arguments("""{"type":"object","patternProperties":{"^x_\\d+$":{}},"additionalProperties":false}""", "x_١٢", false)]
    [Arguments("""{"type":"object","patternProperties":{"^x_\\w+$":{}},"additionalProperties":false}""", "x_é", false)]
    // ECMAScript mode still reads a Unicode category escape, so such a pattern is applied rather than waved through.
    [Arguments("""{"type":"object","patternProperties":{"^\\p{Lu}+$":{}},"additionalProperties":false}""", "ABC", true)]
    [Arguments("""{"type":"object","patternProperties":{"^\\p{Lu}+$":{}},"additionalProperties":false}""", "abc", false)]
    // ECMA-262 \s is Unicode whitespace (U+00A0, U+FEFF and more), wider than .NET's ECMAScript mode, in a class too.
    [Arguments("""{"type":"object","patternProperties":{"^x\\sy$":{}},"additionalProperties":false}""", "x y", true)]
    [Arguments("""{"type":"object","patternProperties":{"^x\\sy$":{}},"additionalProperties":false}""", "x﻿y", true)]
    [Arguments("""{"type":"object","patternProperties":{"^x\\Sy$":{}},"additionalProperties":false}""", "x y", false)]
    [Arguments("""{"type":"object","patternProperties":{"^x\\Sy$":{}},"additionalProperties":false}""", "x﻿y", false)]
    [Arguments("""{"type":"object","patternProperties":{"^x[_\\s]y$":{}},"additionalProperties":false}""", "x y", true)]
    // An escaped backslash before s is a literal backslash, not the class.
    [Arguments("""{"type":"object","patternProperties":{"^x\\\\s$":{}},"additionalProperties":false}""", "x\\s", true)]
    // A \S inside a class has no spelling over the explicit set, so that pattern is waved through.
    [Arguments("""{"type":"object","patternProperties":{"^x[\\S]y$":{}},"additionalProperties":false}""", "x y", true)]
    // ECMA-262 $ (no multiline flag) is the end of input, not also the place before a final line feed.
    [Arguments("""{"type":"object","patternProperties":{"^x$":{}},"additionalProperties":false}""", "x", true)]
    [Arguments("""{"type":"object","patternProperties":{"^x$":{}},"additionalProperties":false}""", "x\n", false)]
    // ECMA-262 . matches no line terminator: LF, CR, U+2028, U+2029.
    [Arguments("""{"type":"object","patternProperties":{"^x.y$":{}},"additionalProperties":false}""", "xay", true)]
    [Arguments("""{"type":"object","patternProperties":{"^x.y$":{}},"additionalProperties":false}""", "x\ny", false)]
    [Arguments("""{"type":"object","patternProperties":{"^x.y$":{}},"additionalProperties":false}""", "x\ry", false)]
    [Arguments("""{"type":"object","patternProperties":{"^x.y$":{}},"additionalProperties":false}""", "x\u2028y", false)]
    [Arguments("""{"type":"object","patternProperties":{"^x.y$":{}},"additionalProperties":false}""", "x\u2029y", false)]
    // Escaped, or inside a class, . and $ are literals.
    [Arguments("""{"type":"object","patternProperties":{"^x\\.y\\$$":{}},"additionalProperties":false}""", "x.y$", true)]
    [Arguments("""{"type":"object","patternProperties":{"^x\\.y$":{}},"additionalProperties":false}""", "xay", false)]
    [Arguments("""{"type":"object","patternProperties":{"^x[.$]$":{}},"additionalProperties":false}""", "x$", true)]
    [Arguments("""{"type":"object","patternProperties":{"^x[.$]$":{}},"additionalProperties":false}""", "xa", false)]
    public void CoerceAndValidate_PatternProperties_DeclareTheKeysTheyMatch(string schema, string key, bool valid)
    {
        var result = ToolArgumentValidator.CoerceAndValidate(Schema(schema), One(key, "a.txt"));

        AssertEx.Equal(valid, result.IsValid, result.Reason ?? "valid");
    }

    [Test]
    public void CoerceAndValidate_LoneSurrogateWhereANumberIsDeclared_IsATypeMismatchNotAThrow()
    {
        using var document = JsonDocument.Parse("""{"count":"\uD800"}""");
        var arguments = One("path", "a.txt");
        arguments["count"] = document.RootElement.GetProperty("count");

        var result = ToolArgumentValidator.CoerceAndValidate(Schema(ObjectSchema), arguments);

        AssertEx.False(result.IsValid);
        AssertEx.Equal("Property 'count' should be of type integer.", result.Reason);
    }

    private static JsonElement Schema(string json)
    {
        return MetadataToolFunction.ParseSchema(json);
    }

    private static Dictionary<string, object?> One(string key, object? value) =>
        new(StringComparer.Ordinal)
        {
            [key] = value
        };

    private static Dictionary<string, object?> Args(params (string Key, object? Value)[] pairs)
    {
        var arguments = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, value) in pairs)
        {
            arguments[key] = value;
        }

        return arguments;
    }
}
