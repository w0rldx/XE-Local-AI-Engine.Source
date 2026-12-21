namespace XE_Local_AI_Engine.Client.Services.Vllm.Catalog;

using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text.Json;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;

/// <summary>
///     What the locked vLLM runtime registers (architectures, model types, parsers), read from the committed
///     <c>VllmSupportSnapshot.json</c> that <c>scripts/vllm/generate-vllm-support-snapshot.py</c> writes.
/// </summary>
/// <remarks>
///     A snapshot instead of a runtime query: asking the installed runtime would import torch on every inspect and cannot
///     run in CI. <c>VllmSupportSnapshotTests</c> binds it to the <c>vllm</c> and <c>transformers</c> versions in
///     <c>tools/vllm/uv.lock</c>, so a bump of either is red until the snapshot is regenerated.
/// </remarks>
public sealed class VllmSupportSnapshot
{
    /// <summary>The largest snapshot document read; the committed one is a few dozen KiB.</summary>
    public const int MaxResourceBytes = 1024 * 1024;

    private const string ResourceNameSuffix = "VllmSupportSnapshot.json";

    private static readonly Lazy<VllmSupportSnapshot> Embedded = new(LoadEmbedded);

    private static volatile VllmSupportSnapshot? _selected;

    private readonly FrozenDictionary<string, VllmArchitectureKind> _architectures;
    private readonly FrozenSet<string> _modelTypes;
    private readonly FrozenSet<string> _reasoningParsers;
    private readonly FrozenSet<string> _toolParsers;

    private VllmSupportSnapshot(string digest, string vllmVersion, string transformersVersion, FrozenDictionary<string, VllmArchitectureKind> architectures,
        FrozenSet<string> modelTypes, FrozenSet<string> toolParsers, FrozenSet<string> reasoningParsers)
    {
        Digest = digest;
        VllmVersion = vllmVersion;
        TransformersVersion = transformersVersion;
        _architectures = architectures;
        _modelTypes = modelTypes;
        _toolParsers = toolParsers;
        _reasoningParsers = reasoningParsers;
    }

    /// <summary>The snapshot embedded in this build, loaded once.</summary>
    public static VllmSupportSnapshot Current => Embedded.Value;

    internal string Digest { get; }

    internal static VllmSupportSnapshot For(VllmRuntimeStatus? runtime)
    {
        if (runtime?.SupportSnapshot is not { IsEmpty: false } bytes)
        {
            return Current;
        }

        // A verified receipt binds the snapshot bytes. Keep at most the last parsed import.
        var cached = _selected;
        if (cached is not null && cached.Digest == runtime.Installed?.SnapshotSha256)
        {
            return cached;
        }

        using var stream = new MemoryStream(bytes.ToArray(), writable: false);
        return _selected = Parse(stream);
    }

    internal string? Refusal(VllmCatalogEntry entry)
    {
        if (entry.Architecture is { } architecture &&
            (ArchitectureKind(architecture) is VllmArchitectureKind.Unknown or VllmArchitectureKind.Other
             || (entry.CatalogModelId is null && ArchitectureKind(architecture) != VllmArchitectureKind.TextGeneration)))
        {
            return $"vLLM {VllmVersion} cannot serve the model architecture {architecture} with this adapter.";
        }

        if (entry.ModelType is { } type && !IsKnownModelType(type))
        {
            return $"The transformers {TransformersVersion} snapshot lacks model type {type}.";
        }

        if (VllmCatalog.ToolParserName(entry.ToolParser) is { } tool && !HasToolParser(tool))
        {
            return $"vLLM {VllmVersion} lacks the {tool} tool parser.";
        }

        return VllmCatalog.ReasoningParserName(entry.ReasoningParser) is { } parser && !HasReasoningParser(parser)
            ? $"vLLM {VllmVersion} lacks the {parser} reasoning parser."
            : null;
    }

    public string VllmVersion { get; }

    public string TransformersVersion { get; }

    /// <summary>How the runtime registers <paramref name="architecture" /> (ordinal); <see cref="VllmArchitectureKind.Unknown" /> when it does not.</summary>
    public VllmArchitectureKind ArchitectureKind(string architecture) =>
        _architectures.GetValueOrDefault(architecture, VllmArchitectureKind.Unknown);

    public bool IsKnownModelType(string modelType) =>
        _modelTypes.Contains(modelType);

    public bool HasToolParser(string name) =>
        _toolParsers.Contains(name);

    public bool HasReasoningParser(string name) =>
        _reasoningParsers.Contains(name);

    /// <summary>Parses a snapshot document; one above <see cref="MaxResourceBytes" /> or of another shape is refused.</summary>
    /// <exception cref="InvalidDataException">The document is too large or is not a snapshot.</exception>
    internal static VllmSupportSnapshot Parse(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (stream.Length > MaxResourceBytes)
        {
            throw new InvalidDataException($"The vLLM support snapshot is larger than {MaxResourceBytes} bytes.");
        }

        try
        {
#pragma warning disable MA0045 // Read once from the Lazy initializer, which cannot await.
            var digest = Convert.ToHexStringLower(SHA256.HashData(stream));
            stream.Position = 0;
            using var document = JsonDocument.Parse(stream);
#pragma warning restore MA0045
            var root = document.RootElement;
            var architectures = new Dictionary<string, VllmArchitectureKind>(StringComparer.Ordinal);
            foreach (var property in root.GetProperty("architectures").EnumerateObject())
            {
                architectures.Add(property.Name, KindOf(property.Value.GetString()));
            }

            return new VllmSupportSnapshot(digest, RequiredString(root, "vllmVersion"),
                RequiredString(root, "transformersVersion"),
                architectures.ToFrozenDictionary(StringComparer.Ordinal),
                Names(root, "modelTypes"),
                Names(root, "toolParsers"),
                Names(root, "reasoningParsers"));
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException or ArgumentException)
        {
            throw new InvalidDataException("The vLLM support snapshot is not a valid snapshot document.", exception);
        }
    }

    private static VllmSupportSnapshot LoadEmbedded()
    {
        var assembly = typeof(VllmSupportSnapshot).Assembly;
        var resourceName = assembly.GetManifestResourceNames().FirstOrDefault(static name => name.EndsWith(ResourceNameSuffix, StringComparison.Ordinal))
                           ?? throw new InvalidOperationException($"Embedded resource '{ResourceNameSuffix}' was not found in assembly '{assembly.GetName().Name}'.");
#pragma warning disable MA0045 // Read once from the Lazy initializer, which cannot await.
        using var stream = assembly.GetManifestResourceStream(resourceName)
                           ?? throw new InvalidOperationException($"Embedded resource '{resourceName}' could not be opened.");
#pragma warning restore MA0045
        return Parse(stream);
    }

    private static VllmArchitectureKind KindOf(string? kind) =>
        kind switch
        {
            "text-generation" => VllmArchitectureKind.TextGeneration,
            "multimodal" => VllmArchitectureKind.Multimodal,
            "other" => VllmArchitectureKind.Other,
            _ => throw new InvalidOperationException($"Unknown architecture kind '{kind}'.")
        };

    private static string RequiredString(JsonElement root, string name) =>
        root.GetProperty(name).GetString() is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException($"The snapshot's {name} is empty.");

    private static FrozenSet<string> Names(JsonElement root, string name) =>
        root.GetProperty(name).EnumerateArray().Select(static item => item.GetString() ?? throw new InvalidOperationException("A snapshot name is null."))
            .ToFrozenSet(StringComparer.Ordinal);
}

/// <summary>How the runtime registers an architecture; only <see cref="TextGeneration" /> is served as a custom model.</summary>
public enum VllmArchitectureKind
{
    /// <summary>The snapshot does not list it.</summary>
    Unknown = 0,
    TextGeneration = 1,

    /// <summary>Vision, audio or speech models: refused until a later round adds them.</summary>
    Multimodal = 2,

    /// <summary>Registered for another task (embedding, scoring) or only through the Transformers backend.</summary>
    Other = 3
}
