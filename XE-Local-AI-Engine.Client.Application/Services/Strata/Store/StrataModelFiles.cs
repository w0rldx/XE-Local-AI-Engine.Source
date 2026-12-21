namespace XE_Local_AI_Engine.Client.Services.Strata.Store;

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using XE_Local_AI_Engine.Client.Services.Models;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.HuggingFace.Options;
using XE_Local_AI_Engine.Providers.Strata.Contracts;

/// <summary>GGUF ownership stays with the registry. A private content-addressed publication lives below its top-level scan.</summary>
public sealed partial class StrataModelFiles
{
    internal const string InUse = "Strata is using this model. Stop the model or wait for preparation to finish.";
    internal const string Invalid = "Strata could not verify a local record or file. Check the original and the prepared files.";
    internal const string Stale = "The source or its Strata preparation changed. Refresh the model list and confirm the current files.";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly IGgufModelRegistry _registry;
    private readonly ModelReferenceCleaner _cleaner;
    private readonly ILogger<StrataModelFiles> _logger;
    private readonly IServiceScopeFactory _scopes;
    private readonly string _node;
    private readonly string _models;
    private readonly string _cache;

    public StrataModelFiles(INodeDataDirectory node, HuggingFaceOptions options, IGgufModelRegistry registry, ModelReferenceCleaner cleaner,
        IServiceScopeFactory scopes, ILogger<StrataModelFiles> logger)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(cleaner);
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        _registry = registry;
        _cleaner = cleaner;
        _scopes = scopes;
        _node = Path.Combine(node.Root, "strata-models");
        _models = options.ModelsDirectory;
        _cache = Path.Combine(_models, ".strata");
    }

    internal static StrataRecipe Recipe(string artifactKey) =>
        StrataRecipe.Find(artifactKey) ?? throw new KeyNotFoundException("No matching Strata model was found.");

    internal static StrataRecipe StoredRecipe(string key) =>
        StrataRecipe.All.FirstOrDefault(item => item.StorageKey == key) ?? throw new KeyNotFoundException("No matching Strata model was found.");

    internal static string RoutingId(StrataRecipe recipe) =>
        RuntimeModelId.Format(RuntimeIds.Strata, recipe.ArtifactKey);

    internal static bool Matches(StrataRecipe recipe, GgufModelRegistryEntry entry) =>
        entry.Role == GgufRole.Chat && recipe.SourceBytes == entry.SizeBytes && string.Equals(recipe.SourceSha256, entry.Sha256, StringComparison.OrdinalIgnoreCase);

    internal async Task<IReadOnlyList<GgufModelRegistryEntry>> SourcesAsync(CancellationToken ct) =>
        (await _registry.ListAsync(ct)).Where(entry => StrataRecipe.All.Any(recipe => Matches(recipe, entry))).ToArray();

    internal string DirectoryFor(StrataPublication publication) =>
        Path.Combine(_cache, $"{publication.Key}-{publication.Slot:N}");

    private string Manifest(StrataRecipe recipe) =>
        Path.Combine(_cache, recipe.StorageKey + ".json");

    private string Record(StrataRecipe recipe) =>
        Path.Combine(_node, recipe.StorageKey + ".json");

    // An earlier recipe may share this model store. Report its slot without taking ownership or traversing it.
    internal IReadOnlyList<string> UnrecordedDirectories(HashSet<string> published)
    {
        if (!OperatingSystem.IsLinux() || !Directory.Exists(_cache))
        {
            return [];
        }

        if (!LinuxFileStatus.IsOwnerOnlyDirectory(_cache, LinuxFileStatus.EffectiveUserId))
        {
            throw new InvalidDataException(Invalid);
        }

        return new DirectoryInfo(_cache).EnumerateDirectories()
                                        .Where(directory => directory.Name is { Length: 97 } name && name[64] == '-'
                                                                                                  && SignedRuntimeCatalog.IsDigest(name[..64]) && Guid.TryParseExact(name.AsSpan(65), "N", out _)
                                                                                                  && !published.Contains(directory.FullName) && directory.LinkTarget is null)
                                        .Select(static directory => ".strata/" + directory.Name)
                                        .Take(128).Order(StringComparer.Ordinal).ToArray();
    }

    internal FileStream Hold(StrataRecipe recipe, bool exclusive)
    {
        RequirePrivateDirectory(_cache);
        var path = Path.Combine(_cache, recipe.StorageKey + ".lock");
        try
        {
            if (new FileInfo(path).LinkTarget is not null)
            {
                throw new InvalidDataException(Invalid);
            }

            return new FileStream(path, FileMode.OpenOrCreate, exclusive ? FileAccess.ReadWrite : FileAccess.Read, exclusive ? FileShare.None : FileShare.Read);
        }
        catch (IOException ex)
        {
            throw new ModelOperationNotSupportedByProviderException(InUse, ex);
        }
    }

    internal async Task<StrataRegistration?> RegistrationAsync(StrataRecipe recipe, CancellationToken ct)
    {
        var record = await ReadAsync<StrataRegistration>(Record(recipe), ct);
        if (record is not null && (record.Key != recipe.StorageKey || record.Consumer == Guid.Empty || !recipe.SupportsContext(record.Context)
                                   || string.IsNullOrWhiteSpace(record.Source) || !Enum.IsDefined(record.State) || record.Proof is not null && !SignedRuntimeCatalog.IsDigest(record.Proof)))
        {
            throw new InvalidDataException(Invalid);
        }

        return record;
    }

    internal async Task<StrataPublication?> PublishedAsync(StrataRecipe recipe, CancellationToken ct)
    {
        var item = await ReadAsync<StrataPublication>(Manifest(recipe), ct);
        if (item is not null && (item.Key != recipe.StorageKey || item.Slot == Guid.Empty || item.Consumers.Count > 128
                                 || item.Consumers.Contains(Guid.Empty) || item.Consumers.Distinct().Count() != item.Consumers.Count))
        {
            throw new InvalidDataException(Invalid);
        }

        return item;
    }

    internal Task SaveAsync(StrataRecipe recipe, StrataRegistration record, CancellationToken ct)
    {
        RequirePrivateDirectory(_node);
        return SecureFilePermissions.WriteJsonAtomicAsync(Record(recipe), record, Json, ct);
    }

    internal Task PublishAsync(StrataRecipe recipe, StrataPublication item, CancellationToken ct)
    {
        if (item.Consumers.Count > 128 || item.Key != recipe.StorageKey)
        {
            throw new InvalidDataException(Invalid);
        }

        RequirePrivateDirectory(_cache);
        return SecureFilePermissions.WriteJsonAtomicAsync(Manifest(recipe), item, Json, ct);
    }

    internal static void RequirePrivateDirectory(string path)
    {
        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException();
        }

        Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if (!LinuxFileStatus.IsOwnerOnlyDirectory(path, LinuxFileStatus.EffectiveUserId))
        {
            throw new InvalidDataException(Invalid);
        }
    }

    private static async Task<T?> ReadAsync<T>(string path, CancellationToken ct) where T : class
    {
        if (!OperatingSystem.IsLinux() || !Directory.Exists(Path.GetDirectoryName(path)))
        {
            return null;
        }

        if (!LinuxFileStatus.IsOwnerOnlyDirectory(Path.GetDirectoryName(path)!, LinuxFileStatus.EffectiveUserId) ||
            new FileInfo(path).LinkTarget is not null)
        {
            throw new InvalidDataException(Invalid);
        }

        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            if (!LinuxFileStatus.TryAppendIdentity(path, directory: false, null))
            {
                throw new InvalidDataException(Invalid);
            }

            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length is 0 or > 16384)
            {
                throw new InvalidDataException(Invalid);
            }

            var bytes = new byte[stream.Length];
            await stream.ReadExactlyAsync(bytes, ct);
            return RuntimeProfileTrust.Parse<T>(bytes);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    internal static string Digest(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal static string SourceStamp(GgufModelRegistryEntry source)
    {
        if (!OperatingSystem.IsLinux() || LinuxFileStatus.SharedFileIdentity(source.LocalPath) is not { } identity)
        {
            throw new InvalidDataException(Invalid);
        }

        return Digest($"{source.ModelName}/{source.RegistryRevision}/{identity}");
    }

    internal static string Consent(StrataRecipe recipe, GgufModelRegistryEntry source, StrataPublication? item, string profileId) =>
        Digest($"{recipe.StorageKey}/{SourceStamp(source)}/{profileId}/{item?.Slot:N}/{item?.Prepared}");

    internal static string Proof(StrataRecipe recipe, StrataRegistration record, StrataPublication item, string stamp, string environment) =>
        Digest(string.Create(CultureInfo.InvariantCulture,
            $"strata-text-v1/{recipe.StorageKey}/{record.Consumer:N}/{item.Slot:N}/{record.Context}/{stamp}/{environment}"));

    // Acquire the source snapshot first. Transfer to non-blocking file holds and release the non-recursive model domain before loading.
    internal async Task<StrataInputs> PinAsync(StrataRecipe recipe, GgufModelRegistryEntry source, bool exclusive, CancellationToken ct)
    {
        var stamp = SourceStamp(source);
        StrataInputs? inputs = null;
        try
        {
            await using var scope = _scopes.CreateAsyncScope();
            var snapshots = scope.ServiceProvider.GetRequiredService<IInstalledModelSnapshotCoordinator>();
            await using var snapshot = await snapshots.AcquireReadSnapshotAsync(source.ModelName, ct);
            var member = snapshot.Snapshot.Members.SingleOrDefault(static item => item.Role == InstalledModelPhysicalMemberRole.Weight);
            if (member is null || !Matches(recipe, source) || member.SizeBytes != recipe.SourceBytes || !string.Equals(member.Sha256, recipe.SourceSha256, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(GgufFilePath.ResolveContainedPath(_models, member.RelativePath), source.LocalPath, StringComparison.Ordinal))
            {
                throw new InvalidDataException(Stale);
            }

            inputs = new StrataInputs(Hold(recipe, exclusive), stamp);
            inputs.Pin(source.LocalPath);
            if (stamp != SourceStamp(source))
            {
                throw new InvalidDataException(Stale);
            }
        }
        catch
        {
            if (inputs is not null)
            {
                await inputs.DisposeAsync();
            }

            throw;
        }

        return inputs;
    }
}
