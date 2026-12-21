namespace XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

using System.Security.Cryptography;
using System.Text.Json.Serialization;

/// <summary>Verified catalog policy shared by offline runtime installers. Each provider validates its own profile bytes.</summary>
public sealed class SignedRuntimeCatalog
{
    public required int Schema { get; init; }
    public required string RuntimeId { get; init; }
    public required long Sequence { get; init; }
    public required DateTimeOffset IssuedAtUtc { get; init; }
    public required DateTimeOffset ExpiresAtUtc { get; init; }
    public required string LatestStable { get; init; }
    public required string? RecommendedId { get; init; }
    public required IReadOnlyList<string> RevokedIds { get; init; }
    public required IReadOnlyList<byte[]> Profiles { get; init; }

    [JsonIgnore]
    public string Digest { get; private set; } = string.Empty;

    public static bool IsDigest(string? value) =>
        value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);

    public static bool ValidId(string? id) =>
        IsDigest(id) || id is not null && id.StartsWith("xe-", StringComparison.Ordinal) && IsDigest(id[3..]);

    public static SignedRuntimeCatalog Decode(RuntimeProfileTrust trust, string document, string runtimeId)
    {
        ArgumentNullException.ThrowIfNull(trust);
        var payload = trust.Verify(document);
        var catalog = RuntimeProfileTrust.Parse<SignedRuntimeCatalog>(payload);
        if (catalog.Schema != 1 || catalog.RuntimeId != runtimeId || catalog.Sequence < 1
            || catalog.IssuedAtUtc == default || catalog.ExpiresAtUtc <= catalog.IssuedAtUtc
            || catalog.LatestStable.Length > 40 || !Version.TryParse(catalog.LatestStable, out _)
            || catalog.Profiles.Count > 8 || catalog.RevokedIds.Count > 1024 || catalog.RevokedIds.Any(static id => !ValidId(id)))
        {
            throw new InvalidDataException("This is not a supported catalog for the selected runtime.");
        }

        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (catalog.Profiles.Any(profile => profile is not { Length: > 0 } || !ids.Add(Convert.ToHexStringLower(SHA256.HashData(profile)))))
        {
            throw new InvalidDataException("The catalog contains an empty or duplicate profile.");
        }

        if (catalog.RecommendedId is { } id && (!ids.Contains(id) || catalog.RevokedIds.Contains(id, StringComparer.Ordinal)))
        {
            throw new InvalidDataException("The catalog recommendation is unavailable.");
        }

        catalog.Digest = Convert.ToHexStringLower(SHA256.HashData(payload));
        return catalog;
    }

    /// <summary>Run under the policy writer lock. Null means the exact same catalog is already in effect.</summary>
    public string[]? RevocationsAfterImport(SignedRuntimeCatalog? current, DateTimeOffset? acceptedAtUtc, string[] revokedIds, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(revokedIds);
        if (acceptedAtUtc > now || IssuedAtUtc > now.AddMinutes(5) || ExpiresAtUtc <= now)
        {
            throw new InvalidDataException("Cannot accept this catalog. Check the clock, validity period and stored policy.");
        }

        if (current?.Digest == Digest)
        {
            return null;
        }

        if (current?.Sequence >= Sequence)
        {
            throw new InvalidDataException("The catalog sequence must advance. Obtain a newer signed file.");
        }

        var revoked = revokedIds.Union(RevokedIds, StringComparer.Ordinal).ToArray();
        if (revoked.Length > 4096 || RecommendedId is { } id && revoked.Contains(id, StringComparer.Ordinal))
        {
            throw new InvalidDataException("The updated catalog conflicts with the revocation policy.");
        }

        return revoked;
    }
}
