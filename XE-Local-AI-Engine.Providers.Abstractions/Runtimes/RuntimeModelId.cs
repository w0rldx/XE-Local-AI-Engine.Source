namespace XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

using System.Diagnostics.CodeAnalysis;

/// <summary>The routing id <c>rt:{runtimeId}/{artifactKey}</c> of a model served by one of the node's own runtimes: its grammar, formatting and parsing.</summary>
/// <remarks>
///     The parse is structural only: the runtime id is narrow and lower-case exact, the artifact key is everything after
///     the first <c>/</c> with no character rule, so every key a runtime's store holds has exactly one routing id.
///     Which keys a surface accepts stays that surface's rule; nothing here folds case or canonicalizes.
/// </remarks>
public static class RuntimeModelId
{
    /// <summary>The scheme prefix that marks a runtime model id, including its separator.</summary>
    public const string Scheme = "rt:";

    /// <summary>Maximum length of the runtime id.</summary>
    public const int MaxRuntimeIdLength = 32;

    /// <summary>The longest artifact key a validated surface accepts: the bare model-name bound.</summary>
    public const int MaxArtifactKeyLength = 150;

    /// <summary>The longest routing id a validated surface can accept; a holder of a whole id allows at least this, it is never an endpoint bound.</summary>
    public const int MaxLength = 3 + MaxRuntimeIdLength + 1 + MaxArtifactKeyLength;

    /// <summary>The bound of the structural parse over the whole id; a parse limit, not an acceptance policy.</summary>
    public const int MaxParsedLength = 1024;

    /// <summary>The runtime id grammar, as a human-readable pattern for messages and documentation.</summary>
    public const string RuntimeIdPattern = "[a-z0-9-]{1,32}";

    /// <summary>Builds the routing id for <paramref name="artifactKey" /> on <paramref name="runtimeId" />, both preserved exactly.</summary>
    /// <exception cref="ArgumentException">The runtime id violates its grammar, the key is empty, or the id would exceed <see cref="MaxParsedLength" />.</exception>
    public static string Format(string runtimeId, string artifactKey)
    {
        if (!IsValidRuntimeId(runtimeId))
        {
            throw new ArgumentException($"A runtime id must match {RuntimeIdPattern}.", nameof(runtimeId));
        }

        if (string.IsNullOrEmpty(artifactKey) || Scheme.Length + runtimeId.Length + 1 + artifactKey.Length > MaxParsedLength)
        {
            throw new ArgumentException($"An artifact key must be non-empty and keep the routing id within {MaxParsedLength} characters.",
                nameof(artifactKey));
        }

        return string.Concat(Scheme, runtimeId, "/", artifactKey);
    }

    /// <summary>True when <paramref name="id" /> starts with the lower-case scheme; it does not assert the rest of the grammar.</summary>
    public static bool HasRuntimeScheme([NotNullWhen(true)] string? id)
    {
        return id is not null && id.StartsWith(Scheme, StringComparison.Ordinal);
    }

    /// <summary>Splits a well-formed routing id into its runtime id and artifact key; returns <see langword="false" />, never throws, otherwise.</summary>
    public static bool TryParse(string? id,
        [NotNullWhen(true)] out string? runtimeId,
        [NotNullWhen(true)] out string? artifactKey)
    {
        runtimeId = null;
        artifactKey = null;

        if (!HasRuntimeScheme(id) || id.Length > MaxParsedLength)
        {
            return false;
        }

        var remainder = id.AsSpan(Scheme.Length);
        var separator = remainder.IndexOf('/');
        if (separator <= 0 || separator == remainder.Length - 1)
        {
            return false;
        }

        var candidateRuntimeId = remainder[..separator].ToString();
        if (!IsValidRuntimeId(candidateRuntimeId))
        {
            return false;
        }

        runtimeId = candidateRuntimeId;
        artifactKey = remainder[(separator + 1)..].ToString();
        return true;
    }

    /// <summary>True when <paramref name="runtimeId" /> matches <see cref="RuntimeIdPattern" /> exactly, lower case included.</summary>
    public static bool IsValidRuntimeId([NotNullWhen(true)] string? runtimeId)
    {
        return runtimeId is { Length: > 0 and <= MaxRuntimeIdLength }
               && runtimeId.All(static character => char.IsAsciiLetterLower(character) || char.IsAsciiDigit(character) || character == '-');
    }
}
