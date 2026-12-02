namespace XE_Local_AI_Engine.Client.Services.Runtimes.Llama;

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

/// <summary>The one llama verification key: SHA-256 over a versioned canonical form of a <see cref="LlamaLaunchSnapshot" />.</summary>
/// <remarks>
///     The resolved arguments enter by an explicit member list, so a member added to them later stays out of the key until it
///     is added here on purpose.
/// </remarks>
public static class LlamaVerificationKey
{
    private const string Scheme = "llama-verification-v1";

    public static string Compute(LlamaLaunchSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var resolved = snapshot.Resolved;
        string?[] members =
        [
            Scheme,
            snapshot.Role.ToString(),
            snapshot.Variant.ToString(),
            snapshot.ExecutableSha256,
            snapshot.Fingerprint.Version.ToString(CultureInfo.InvariantCulture),
            snapshot.Fingerprint.Value,
            resolved.ExploreMode ? "explore" : "replay",
            Number(resolved.CtxSize),
            Number(resolved.ExploreContextTokensOverride),
            Number(resolved.NGpuLayers),
            resolved.TensorSplit,
            resolved.OverrideTensor,
            resolved.KvTypeK,
            resolved.KvTypeV,
            resolved.FlashAttn ? "fa-on" : "fa-off",
            Number(resolved.CpuThreadsOverride),
            Number(resolved.CpuThreadsBatchOverride),
            snapshot.ExploreKvCacheType
        ];

        // A JSON array keeps null distinct from any text and escapes every separator.
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(members))));
    }

    private static string? Number(int? value) =>
        value?.ToString(CultureInfo.InvariantCulture);
}
