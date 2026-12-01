namespace XE_Local_AI_Engine.Client.Services.Validation;

using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using XE_Local_AI_Engine.Client.Configuration;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

public sealed class ModelNameValidator
{
    private const string InvalidModelIdentifier = "Invalid model identifier";

    private readonly Regex _allowedPattern;

    public ModelNameValidator(IOptions<SecurityOptions> securityOptions)
    {
        ArgumentNullException.ThrowIfNull(securityOptions);

        var pattern = securityOptions.Value.AllowedModelNamePattern;
        _allowedPattern = new Regex(pattern, RegexOptions.Compiled, TimeSpan.FromSeconds(1));
    }

    /// <summary>The reason <paramref name="modelName" /> is not an acceptable model identifier, or null when it is.</summary>
    /// <remarks>
    ///     An external id (<c>ext:{connectionId}/{wireId}</c>) is validated by its OWN grammar and returns unconditionally: the general allow-pattern
    ///     cannot express the namespaced form (its first slash segment may not contain a colon, and two slashes fail outright), and widening it would
    ///     loosen validation for every other provider. <c>ExternalModelId</c> enforces both charsets, the <c>ext:</c>-only 165-character bound (longer
    ///     than any other provider's, which is why the general 150 bound must not apply), and the same traversal and empty-segment refusals.
    /// </remarks>
    public string? GetValidationError(string? modelName)
    {
        if (string.IsNullOrWhiteSpace(modelName))
        {
            return null;
        }

        // The ext: branch is validated by ExternalModelId's own grammar and returns unconditionally. See this method's remarks.
        if (ExternalModelId.HasExternalScheme(modelName))
        {
            return ExternalModelId.TryParse(modelName, out _, out _) ? null : InvalidModelIdentifier;
        }

        // A routing id's artifact key passes exactly the bare-name rule, 150 bound included: a surface accepts the routing id of the keys it accepts bare.
        // A case variant of the scheme or runtime id (RT:llamacpp/…) passes here and is refused by routing as stale in the shared words.
        if (modelName.StartsWith(RuntimeModelId.Scheme, StringComparison.OrdinalIgnoreCase))
        {
            var separator = modelName.IndexOf('/', StringComparison.Ordinal);
            var structural = modelName.ToCharArray();
            // Lower-cases only the ASCII scheme and runtime id; a non-ASCII character stops it and then fails the runtime-id grammar.
            _ = Ascii.ToLowerInPlace(structural.AsSpan(0, separator < 0 ? structural.Length : separator), out _);
            return RuntimeModelId.TryParse(new string(structural), out _, out var artifactKey) ? GetBareNameError(artifactKey) : InvalidModelIdentifier;
        }

        return GetBareNameError(modelName);
    }

    public bool IsValid(string? modelName)
    {
        return GetValidationError(modelName) is null;
    }

    private string? GetBareNameError(string modelName)
    {
        // 150 comfortably fits Hugging Face GGUF references (hf.co/org/repo:quant), which are longer than plain name:tag ids.
        if (modelName.Length > 150)
        {
            return InvalidModelIdentifier;
        }

        // Path-traversal / scheme guards run BEFORE the regex so "hf.co/../etc" and "file://x" are rejected even though
        // the allow pattern now permits the hf.co/huggingface.co two-slash form. The regex governs all other slash placement.
        if (modelName.Contains("..", StringComparison.Ordinal) ||
            modelName.Contains(value: '\\', StringComparison.Ordinal) ||
            modelName.Contains("://", StringComparison.Ordinal))
        {
            return InvalidModelIdentifier;
        }

        return _allowedPattern.IsMatch(modelName) ? null : InvalidModelIdentifier;
    }
}
