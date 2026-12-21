namespace XE_Local_AI_Engine.Client.Services.Vllm.CustomModels;

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using XE_Local_AI_Engine.Client.Services.Vllm.Catalog;
using XE_Local_AI_Engine.Client.Services.Vllm.ModelConfig;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.HuggingFace.Contracts;

/// <summary>
///     An operator-added vLLM model as its record persists it (the pinned repo and manifest, the facts the inspect read and
///     the effective launch settings), served through <see cref="ToEntry" />.
/// </summary>
/// <remarks>
///     Every member has a default and enum-valued members are strings, so a definition a later build cannot interpret
///     still deserializes: <see cref="ValidateStructure" /> holds what protects paths and ownership (a violation makes the
///     whole records file unreadable), <see cref="ValidateRow" /> what may move between builds (the row is listed as
///     invalid and only deletable). Equality compares the lists by reference.
/// </remarks>
public sealed partial record VllmCustomModelDefinition
{
    /// <summary>The exact shape of a custom id; ownership of a managed wire id is this pattern, never a prefix.</summary>
    public const string IdPattern = "^custom-[a-z0-9]+(?:-[a-z0-9]+)*-[0-9a-f]{8}$";

    public const int MaxIdLength = 56;

    private const int MaxSlugLength = 40;
    private const int MaxRepoSegmentLength = 96;

    public string Id { get; init; } = string.Empty;

    /// <summary>The canonical Hugging Face repo id, <c>org/name</c>.</summary>
    public string Repo { get; init; } = string.Empty;

    /// <summary>The pinned 40-hex commit.</summary>
    public string Revision { get; init; } = string.Empty;

    /// <summary>The license the inspect showed, or <see langword="null" /> when the repo declared none.</summary>
    public string? License { get; init; }

    /// <summary>Every file the model downloads, each sized and hashed; retries and resumes never resolve the repo again.</summary>
    public IReadOnlyList<ManifestFile> Manifest { get; init; } = [];

    /// <summary><see cref="ComputeManifestDigest" /> of <see cref="Manifest" />, the value the operator confirmed.</summary>
    public string ManifestDigest { get; init; } = string.Empty;

    public string Architecture { get; init; } = string.Empty;

    public string ModelType { get; init; } = string.Empty;

    /// <summary>A <see cref="VllmQuantizationRow" /> member name.</summary>
    public string Quantization { get; init; } = string.Empty;

    /// <summary>The quantization row's lowest compute capability, <c>major.minor</c>.</summary>
    public string MinComputeCapability { get; init; } = string.Empty;

    public int NativeMaxContext { get; init; }

    /// <summary><see cref="VllmFootprintEstimator.KvShape.FullBytesPerToken" />.</summary>
    public long KvBytesPerToken { get; init; }

    /// <summary><see cref="VllmFootprintEstimator.KvShape.SlidingBytesPerToken" />.</summary>
    public long SlidingKvBytesPerToken { get; init; }

    public int SlidingWindow { get; init; }

    public int MaxModelLen { get; init; }

    public int MaxNumSeqs { get; init; }

    public double GpuMemoryGiB { get; init; }

    /// <summary>
    ///     Whether the operator set <see cref="GpuMemoryGiB" />; otherwise it is the estimate, and an edit estimates it again at the
    ///     new settings. A record written before this member reads as not explicit.
    /// </summary>
    public bool GpuMemoryExplicit { get; init; }

    public double HostRamGiB { get; init; }

    /// <summary>The server's tool-parser name (<see cref="VllmCatalog.ToolParserName" />), or <see langword="null" /> for none.</summary>
    public string? ToolParser { get; init; }

    /// <summary>The server's reasoning-parser name, or <see langword="null" /> for none.</summary>
    public string? ReasoningParser { get; init; }

    /// <summary><see cref="VllmModelCapabilities" /> member names.</summary>
    public IReadOnlyList<string> Capabilities { get; init; } = [];

    /// <summary><see cref="VllmServeSwitches" /> member names.</summary>
    public IReadOnlyList<string> Switches { get; init; } = [];

    /// <summary>
    ///     <c>custom-&lt;slug&gt;-&lt;8 hex&gt;</c>: the slug is the lowercased repo name with every other run of characters
    ///     turned into one <c>-</c>, cut to 40; the hex is the head of SHA-256 over the lowercased repo id.
    /// </summary>
    public static string DeriveId(string repo)
    {
        if (!IsValidRepo(repo))
        {
            throw new ArgumentException("The repo id is not a valid custom-model repo.", nameof(repo));
        }

#pragma warning disable CA1308 // The id is lowercase by definition; the input is ASCII by the repo grammar.
        var lower = repo.ToLowerInvariant();
#pragma warning restore CA1308
        var slug = NotSlug().Replace(lower[(lower.IndexOf('/', StringComparison.Ordinal) + 1)..], "-").Trim('-');
        slug = slug.Length > MaxSlugLength ? slug[..MaxSlugLength].Trim('-') : slug;
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(lower)))[..8];
        return $"custom-{(slug.Length == 0 ? "model" : slug)}-{hash}";
    }

    /// <summary>Whether <paramref name="id" /> has exactly the <see cref="IdPattern" /> shape.</summary>
    public static bool IsCustomId(string? id) =>
        id is { Length: <= MaxIdLength } && IdShape().IsMatch(id);

    /// <summary>
    ///     The repo grammar: <see cref="HuggingFaceRepoId.IsValid" />, both segments starting with a letter or digit and at most
    ///     96 characters, and no <c>--</c>, which would let <c>a--b/c</c> and <c>a/b--c</c> flatten to one directory.
    /// </summary>
    public static bool IsValidRepo(string? repo) =>
        HuggingFaceRepoId.IsValid(repo) && RepoShape().IsMatch(repo) && !repo.Contains("--", StringComparison.Ordinal)
        && repo.Split('/').All(static segment => segment.Length <= MaxRepoSegmentLength);

    /// <summary>SHA-256 over the ordinally sorted <c>name:size:sha256</c> lines of <paramref name="files" />.</summary>
    public static string ComputeManifestDigest(IEnumerable<ManifestFile> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        var lines = files.Select(static file => string.Create(CultureInfo.InvariantCulture, $"{file.Name}:{file.SizeBytes}:{file.Sha256}")).Order(StringComparer.Ordinal);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines))));
    }

    /// <summary>Why the definition breaks a rule that protects paths and ownership (the records file is then unreadable), or <see langword="null" />.</summary>
    public string? ValidateStructure()
    {
        if (!IsValidRepo(Repo))
        {
            return "A custom model's repo id is not valid.";
        }

        if (!IsCustomId(Id) || !string.Equals(Id, DeriveId(Repo), StringComparison.Ordinal))
        {
            return "A custom model's id does not match its repo.";
        }

        if (Revision is null || !LowerHex40().IsMatch(Revision))
        {
            return "A custom model's revision is not a 40-hex commit.";
        }

        if (Manifest is null || Manifest.Any(static file => file is null || file.Name is null || !IsSafeFileName(file.Name)))
        {
            return "A custom model's manifest names a file outside the model directory.";
        }

        return Manifest.DistinctBy(static file => file.Name, StringComparer.OrdinalIgnoreCase).Count() == Manifest.Count
            ? null
            : "A custom model's manifest names a file twice.";
    }

    /// <summary>Why this build cannot serve the definition (it is listed as invalid, deletable only), or <see langword="null" />; assumes <see cref="ValidateStructure" /> passed.</summary>
    public string? ValidateRow()
    {
        if (Manifest.Any(static file => file.SizeBytes <= 0 || file.Sha256 is null || !LowerHex64().IsMatch(file.Sha256) || !IsName<BaseCheckpointFileRole>(file.Role))
            || !Manifest.Any(static file => file.Role == nameof(BaseCheckpointFileRole.Weights))
            || !string.Equals(ManifestDigest, ComputeManifestDigest(Manifest), StringComparison.Ordinal))
        {
            return "The saved manifest is incomplete or does not match its digest. Delete the model and add it again.";
        }

        if (string.IsNullOrWhiteSpace(Architecture) || string.IsNullOrWhiteSpace(ModelType) || !IsName<VllmQuantizationRow>(Quantization)
            || !Version.TryParse(MinComputeCapability, out var capability) || capability < new Version(8, 0))
        {
            return "The saved model facts are not ones this version understands. Delete the model and add it again.";
        }

        if (NativeMaxContext is < VllmFootprintEstimator.MinContext or > VllmModelConfigReader.MaxContext
            || MaxModelLen < VllmFootprintEstimator.MinContext || MaxModelLen > NativeMaxContext
            || MaxNumSeqs is < 1 or > VllmFootprintEstimator.MaxSequences
            || KvBytesPerToken < 0 || SlidingKvBytesPerToken < 0 || KvBytesPerToken + SlidingKvBytesPerToken <= 0
            || SlidingWindow < 0 || (SlidingKvBytesPerToken > 0 && SlidingWindow == 0)
            || !double.IsFinite(GpuMemoryGiB) || GpuMemoryGiB <= 0 || !double.IsFinite(HostRamGiB) || HostRamGiB <= 0)
        {
            return "The saved settings are outside the limits this version accepts. Delete the model and add it again.";
        }

        return ParserRefusal() ?? CapabilityRefusal();
    }

    /// <summary>The entry the store, launch and load test serve, with no engine sampling; requires <see cref="ValidateRow" /> to pass.</summary>
    /// <exception cref="InvalidOperationException">The definition is not valid for this build.</exception>
    public VllmCatalogEntry ToEntry()
    {
        if ((ValidateStructure() ?? ValidateRow()) is { } problem)
        {
            throw new InvalidOperationException(problem);
        }

        return new VllmCatalogEntry
        {
            Id = Id,
            Architecture = Architecture,
            ModelType = ModelType,
            DisplayName = Repo,
            Repo = Repo,
            Revision = Revision,
            License = License ?? string.Empty,
            ApproxDownloadBytes = Manifest.Sum(static file => file.SizeBytes),
            GpuMemoryGiB = GpuMemoryGiB,
            HostRamGiB = HostRamGiB,
            MinComputeCapability = Version.Parse(MinComputeCapability),
            MaxModelLen = MaxModelLen,
            MaxNumSeqs = MaxNumSeqs,
            ToolParser = ToolParserOrNull(ToolParser) ?? VllmToolParser.None,
            ReasoningParser = ReasoningParserOrNull(ReasoningParser) ?? VllmReasoningParser.None,
            Switches = Switches.Aggregate(VllmServeSwitches.None, static (all, name) => all | Enum.Parse<VllmServeSwitches>(name)),
            Capabilities = Capabilities.Aggregate(VllmModelCapabilities.None, static (all, name) => all | Enum.Parse<VllmModelCapabilities>(name)),
            Sampling = null
        };
    }

    /// <summary>The stored KV shape, for re-evaluating settings without the repo.</summary>
    public VllmFootprintEstimator.KvShape ToKvShape() =>
        new()
        {
            FullBytesPerToken = KvBytesPerToken,
            SlidingBytesPerToken = SlidingKvBytesPerToken,
            SlidingWindow = SlidingWindow
        };

    /// <summary>The bytes of the manifest's weight files, the part of the footprint the estimate sizes from the files.</summary>
    public long WeightBytes() =>
        Manifest.Where(static file => file.Role == nameof(BaseCheckpointFileRole.Weights)).Sum(static file => file.SizeBytes);

    private static VllmToolParser? ToolParserOrNull(string? name) =>
        Enum.GetValues<VllmToolParser>().Where(parser => parser != VllmToolParser.None && string.Equals(VllmCatalog.ToolParserName(parser), name, StringComparison.Ordinal))
            .Select(static parser => (VllmToolParser?)parser).FirstOrDefault();

    private static VllmReasoningParser? ReasoningParserOrNull(string? name) =>
        Enum.GetValues<VllmReasoningParser>()
            .Where(parser => parser != VllmReasoningParser.None && string.Equals(VllmCatalog.ReasoningParserName(parser), name, StringComparison.Ordinal))
            .Select(static parser => (VllmReasoningParser?)parser).FirstOrDefault();

    // A member name only: Enum.TryParse would also accept a number or a comma list.
    private static bool IsName<TEnum>(string? name)
        where TEnum : struct, Enum =>
        name is not null && Enum.GetNames<TEnum>().Contains(name, StringComparer.Ordinal);

    private string? ParserRefusal() =>
        (ToolParser is not null && ToolParserOrNull(ToolParser) is null) || (ReasoningParser is not null && ReasoningParserOrNull(ReasoningParser) is null)
            ? "The saved settings name a parser this version does not know. Delete the model and add it again."
            : null;

    private string? CapabilityRefusal()
    {
        if (Capabilities is null || Switches is null || !Capabilities.All(IsName<VllmModelCapabilities>) || !Switches.All(IsName<VllmServeSwitches>))
        {
            return "The saved settings name a capability or switch this version does not know. Delete the model and add it again.";
        }

        var capabilities = Capabilities.Aggregate(VllmModelCapabilities.None, static (all, name) => all | Enum.Parse<VllmModelCapabilities>(name));
        var thinking = capabilities.HasFlag(VllmModelCapabilities.ThinkingSwitch);
        var consistent = !capabilities.HasFlag(VllmModelCapabilities.Vision)
                         && (!capabilities.HasFlag(VllmModelCapabilities.Tools) || ToolParser is not null)
                         && capabilities.HasFlag(VllmModelCapabilities.Reasoning) == thinking
                         && (!thinking || ReasoningParser is not null)
                         && (!capabilities.HasFlag(VllmModelCapabilities.ThinkingBudgetCandidate) || thinking);
        return consistent
            ? null
            : "The saved capabilities need parsers or a thinking switch they do not have, or name vision. Delete the model and add it again.";
    }

    [GeneratedRegex(IdPattern, RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex IdShape();

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]*/[A-Za-z0-9][A-Za-z0-9._-]*$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex RepoShape();

    [GeneratedRegex("[^a-z0-9]+", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex NotSlug();

    [GeneratedRegex("^[0-9a-f]{40}$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex LowerHex40();

    [GeneratedRegex("^[0-9a-f]{64}$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex LowerHex64();

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,254}$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex SafeFileName();

    /// <summary>Whether <paramref name="name" /> is a root-level file name the model directory accepts.</summary>
    public static bool IsSafeFileName(string name) =>
        SafeFileName().IsMatch(name) && !name.Contains("..", StringComparison.Ordinal);

    /// <summary>One file of the model as the inspect read it.</summary>
    public sealed record ManifestFile
    {
        /// <summary>A root-level file name in the model directory.</summary>
        public string Name { get; init; } = string.Empty;

        public long SizeBytes { get; init; }

        /// <summary>The lowercase hex SHA-256 the download must reproduce.</summary>
        public string Sha256 { get; init; } = string.Empty;

        /// <summary>A <see cref="BaseCheckpointFileRole" /> member name.</summary>
        public string Role { get; init; } = string.Empty;
    }
}
