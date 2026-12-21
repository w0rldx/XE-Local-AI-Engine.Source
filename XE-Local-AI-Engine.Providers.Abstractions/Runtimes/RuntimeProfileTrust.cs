namespace XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>Release roots are supplied by the host composition. Nothing in an imported file can add a key.</summary>
public sealed class RuntimeProfileTrust
{
    public const int MaxBytes = 2 * 1024 * 1024;

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 12
    };

    private readonly Dictionary<string, string> _keys;

    public RuntimeProfileTrust(IReadOnlyDictionary<string, string> publicKeys)
    {
        ArgumentNullException.ThrowIfNull(publicKeys);
        _keys = new Dictionary<string, string>(publicKeys, StringComparer.Ordinal);
    }

    public bool CanImport => _keys.Count > 0;

    public byte[] Verify(string document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.Length > MaxBytes || Encoding.UTF8.GetByteCount(document) > MaxBytes)
        {
            throw new InvalidDataException("The signed catalog exceeds 2 MiB.");
        }

        var envelope = Parse<Envelope>(Encoding.UTF8.GetBytes(document));
        if (envelope.KeyId.Length is 0 or > 64 || !_keys.TryGetValue(envelope.KeyId, out var publicKey)
                                               || envelope.Payload.Length == 0 || envelope.Signature.Length != 64)
        {
            throw new InvalidDataException("The runtime catalog has no trusted signature.");
        }

        using var verifier = ECDsa.Create();
        var key = Convert.FromBase64String(publicKey);
        verifier.ImportSubjectPublicKeyInfo(key, out var read);
        if (read != key.Length || verifier.ExportParameters(false).Curve.Oid.Value != ECCurve.NamedCurves.nistP256.Oid.Value
                               || !verifier.VerifyData(envelope.Payload, envelope.Signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
        {
            throw new InvalidDataException("The runtime catalog signature is invalid.");
        }

        return envelope.Payload;
    }

    public static T Parse<T>(byte[] data) where T : class
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Length is > 0 and <= MaxBytes)
        {
            try
            {
                return JsonSerializer.Deserialize<T>(data, Options) ?? throw new InvalidDataException("The runtime document is empty.");
            }
            catch (JsonException exception)
            {
                throw new InvalidDataException("The runtime document does not match the supported schema.", exception);
            }
        }

        throw new InvalidDataException("Invalid runtime document length.");
    }

    internal sealed class Envelope
    {
        public required string KeyId { get; init; }

        public required byte[] Payload { get; init; }

        public required byte[] Signature { get; init; }
    }
}
