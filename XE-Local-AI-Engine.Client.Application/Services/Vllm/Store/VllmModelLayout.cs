namespace XE_Local_AI_Engine.Client.Services.Vllm.Store;

using System.Buffers;
using System.Text.RegularExpressions;
using XE_Local_AI_Engine.Client.Services.Vllm.Catalog;
using XE_Local_AI_Engine.Client.Services.Vllm.CustomModels;

/// <summary>
///     Where each catalog model lives under <c>&lt;models&gt;/vllm/</c>, and the containment and symbolic-link checks
///     every create, reuse, start and delete runs first.
/// </summary>
/// <remarks>
///     Every path is composed from catalog constants or from an operator-added model's record, whose repo the records file
///     checked against the custom repo grammar (no <c>--</c>, so two repos never flatten to one directory); none comes from a request.
/// </remarks>
internal sealed partial class VllmModelLayout
{
    public const string PartialSuffix = ".partial";

    /// <summary>The file in a staging, carried into the published tree, that names the record owning it (<see cref="VllmModelRecord.OwnerToken" />).</summary>
    public const string OwnerMarkerFileName = ".xe-owner";

    private const string DeletingPrefix = ".deleting-";

    private static readonly SearchValues<char> LowerHexDigits = SearchValues.Create("0123456789abcdef");

    public VllmModelLayout(string modelsDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelsDirectory);
        Root = Path.GetFullPath(Path.Combine(modelsDirectory, VllmModelStore.ModelsSubdirectory));
    }

    /// <summary>The vLLM models root, <c>&lt;models&gt;/vllm</c>.</summary>
    public string Root { get; }

    public string RepoDirectory(VllmCatalogEntry entry) =>
        Path.Combine(Root, FlattenRepo(entry.Repo));

    /// <summary>The published directory of <paramref name="repo" /> at <paramref name="revision" />, relative to the root and <c>/</c>-separated.</summary>
    public static string RelativeModelDirectory(string repo, string revision) =>
        $"{FlattenRepo(repo)}/{revision}";

    /// <summary>The published directory, <c>&lt;org&gt;--&lt;repo&gt;/&lt;revision&gt;</c>.</summary>
    public string ModelDirectory(VllmCatalogEntry entry) =>
        Path.Combine(RepoDirectory(entry), entry.Revision);

    /// <summary>The staging directory a download writes into before it publishes.</summary>
    public string PartialDirectory(VllmCatalogEntry entry) =>
        ModelDirectory(entry) + PartialSuffix;

    public string OwnerMarker(VllmCatalogEntry entry) =>
        Path.Combine(PartialDirectory(entry), OwnerMarkerFileName);

    /// <summary>The cross-process lock of one repo and revision: in the root, outside the repo directory a delete removes.</summary>
    public string LockPath(VllmCatalogEntry entry) =>
        Path.Combine(Root, $"{Path.GetFileName(RepoDirectory(entry))}@{entry.Revision}.lock");

    /// <summary>A path relative to the models directory, for messages and the card: never a host path.</summary>
    public string RelativeToModels(string path) =>
        Path.GetRelativePath(Path.GetDirectoryName(Root)!, path).Replace('\\', '/');

    /// <summary>
    ///     Refuses when a path of <paramref name="entry" /> leaves the root, or when the root, the repo directory, the
    ///     published or staged directory, or anything inside them is a symbolic link.
    /// </summary>
    /// <exception cref="VllmModelRefusedException">A path escapes or crosses a link, or a custom entry's repo breaks the custom repo grammar.</exception>
    public void EnsureSafeTree(VllmCatalogEntry entry)
    {
        string[] paths = [RepoDirectory(entry), ModelDirectory(entry), PartialDirectory(entry)];
        if ((VllmCustomModelDefinition.IsCustomId(entry.Id) && !VllmCustomModelDefinition.IsValidRepo(entry.Repo))
            || !Array.TrueForAll(paths, path => Path.GetFullPath(path).StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
        {
            throw new VllmModelRefusedException("A vLLM model path left the models directory.");
        }

        if (new[]
            {
                Root,
                RepoDirectory(entry)
            }.FirstOrDefault(static directory => new DirectoryInfo(directory).LinkTarget is not null) is { } linked)
        {
            throw LinkRefused(linked);
        }

        EnsureNoLinks(ModelDirectory(entry));
        EnsureNoLinks(PartialDirectory(entry));
    }

    /// <summary>Refuses when <paramref name="directory" /> or anything beneath it is a symbolic link; a missing directory passes.</summary>
    public void EnsureNoLinks(string directory)
    {
        var info = new DirectoryInfo(directory);
        if (info.LinkTarget is not null)
        {
            throw LinkRefused(directory);
        }

        if (!info.Exists)
        {
            return;
        }

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.None,
            IgnoreInaccessible = false
        };

        // Enumeration yields a link before anything beneath it, so the first one found stops the walk.
        if (info.EnumerateFileSystemInfos("*", options).FirstOrDefault(static item => item.LinkTarget is not null) is { } link)
        {
            throw LinkRefused(link.FullName);
        }
    }

    /// <summary>
    ///     Directories under the root no record owns: an unknown repo directory, or a repo child that is neither a
    ///     downloaded record's published directory nor a downloading record's staging.
    /// </summary>
    public string[] ScanUnrecorded(IReadOnlyList<VllmCatalogEntry> catalog, IReadOnlyDictionary<string, VllmModelRecord> records)
    {
        if (!Directory.Exists(Root))
        {
            return [];
        }

        var owned = new HashSet<string>(StringComparer.Ordinal);
        var repoDirectories = catalog.Select(RepoDirectory).ToHashSet(StringComparer.Ordinal);
        foreach (var entry in catalog)
        {
            // At the recorded pin: a superseded revision, a renamed repo's included, is its record's, not unrecorded.
            var record = records.GetValueOrDefault(entry.Id);
            var pin = record is null ? entry : RecordedPin(entry, record) ?? entry;
            _ = repoDirectories.Add(RepoDirectory(pin));
            if (record?.State == VllmModelState.Downloaded)
            {
                _ = owned.Add(ModelDirectory(pin));
            }
            else if (record?.State == VllmModelState.Downloading)
            {
                _ = owned.Add(PartialDirectory(pin));
            }
        }

        var unrecorded = new List<string>();
        foreach (var repo in Directory.EnumerateDirectories(Root))
        {
            if (!repoDirectories.Contains(repo))
            {
                unrecorded.Add(RelativeToModels(repo));
                continue;
            }

            unrecorded.AddRange(Directory.EnumerateDirectories(repo).Where(child => !owned.Contains(child)).Select(RelativeToModels));
        }

        return [.. unrecorded.Order(StringComparer.Ordinal)];
    }

    /// <summary>Whether <paramref name="record" /> names another repo or revision than the catalog's current pin of its model.</summary>
    public static bool IsSuperseded(VllmCatalogEntry entry, VllmModelRecord record) =>
        !string.Equals(record.Repo, entry.Repo, StringComparison.Ordinal) || !string.Equals(record.Revision, entry.Revision, StringComparison.Ordinal);

    /// <summary>
    ///     <paramref name="entry" /> at the pin <paramref name="record" /> names: the entry itself for the catalog's pin, a superseded
    ///     pin's paths for another well-formed one, and <see langword="null" /> for a name the engine never composes.
    /// </summary>
    public static VllmCatalogEntry? RecordedPin(VllmCatalogEntry entry, VllmModelRecord record)
    {
        if (!IsSuperseded(entry, record))
        {
            return entry;
        }

        return RepoGrammar().IsMatch(record.Repo) && record.Revision.Length == 40 && !record.Revision.AsSpan().ContainsAnyExcept(LowerHexDigits)
            ? entry with
            {
                Repo = record.Repo,
                Revision = record.Revision
            }
            : null;
    }

    /// <summary>The checks a delete passes before anything changes: a well-formed recorded pin and tombstone name, and a link-free tree.</summary>
    /// <returns>The recorded pin, whose paths the delete removes.</returns>
    /// <exception cref="VllmModelRefusedException">The record names a path the engine did not create, or a path crosses a link.</exception>
    public VllmCatalogEntry EnsureDeletable(VllmCatalogEntry entry, VllmModelRecord record)
    {
        var pin = RecordedPin(entry, record)
                  ?? throw new VllmModelRefusedException("The model's record names a revision path the engine did not create, so nothing was deleted.");
        if (record.DeletingDirectoryName is { } name && !IsDeletingName(name))
        {
            throw new VllmModelRefusedException("The model's delete record names a directory the engine did not create, so nothing was deleted.");
        }

        EnsureSafeTree(pin);
        return pin;
    }

    /// <summary>
    ///     Renames the one directory <paramref name="record" /> owns to its recorded <c>.deleting-*</c> name, deletes it, and
    ///     removes the repo directory once it is empty; a sibling the record does not name survives.
    /// </summary>
    /// <remarks>
    ///     Paths are the recorded pin's (<see cref="EnsureDeletable" />), so a superseded revision is removed too. The source moves only
    ///     when it carries the record's token: across a crash another node may have published the same revision there. A record without
    ///     a token predates them; only a delete's first pass (<paramref name="replay" /> false) of the catalog's own pin moves its source.
    /// </remarks>
    /// <exception cref="VllmModelRefusedException">The record names a foreign directory or revision, or a path crosses a link.</exception>
    public async Task DeleteOwnedDirectoryAsync(VllmCatalogEntry entry, VllmModelRecord record, bool replay, CancellationToken ct)
    {
        var pin = EnsureDeletable(entry, record);
        var deletingName = record.DeletingDirectoryName ?? NewDeletingName();
        var repoDirectory = RepoDirectory(pin);
        var tombstone = Path.GetFullPath(Path.Combine(repoDirectory, deletingName));
        if (!string.Equals(Path.GetDirectoryName(tombstone), repoDirectory, StringComparison.Ordinal))
        {
            throw new VllmModelRefusedException("The model's delete record names a directory the engine did not create, so nothing was deleted.");
        }

        // A record without a source predates it: Published, which at worst moves nothing and leaves a staging unrecorded.
        var source = record.DeletingSource == VllmModelDeleteSource.Staging ? PartialDirectory(pin) : ModelDirectory(pin);
        var movesUnmarked = !replay && !IsSuperseded(entry, record);
        if (Directory.Exists(source) && (record.OwnerToken is null ? movesUnmarked : await IsMarkedByAsync(source, record, ct)))
        {
            Directory.Move(source, tombstone);
        }

        if (Directory.Exists(tombstone))
        {
            EnsureNoLinks(tombstone);
            Directory.Delete(tombstone, recursive: true);
        }

        if (Directory.Exists(repoDirectory) && !Directory.EnumerateFileSystemEntries(repoDirectory).Any())
        {
            Directory.Delete(repoDirectory);
        }
    }

    /// <summary>
    ///     The cross-process lock of <paramref name="entry" />'s repo and revision, or <see langword="null" /> while another process holds
    ///     it or the root is missing.
    /// </summary>
    /// <remarks>Never creates the root: on an unmounted volume it would land on the mount point, under the remounted volume. Only a download creates it.</remarks>
    public FileStream? AcquirePathLockOrNull(VllmCatalogEntry entry)
    {
        try
        {
            // Write access without sharing is flock(LOCK_EX) on Unix, as the runtime lock's exclusive side.
            return new FileStream(LockPath(entry), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Whether <paramref name="directory" /> (a staging or a published tree) carries <paramref name="record" />'s owner token, so that record wrote it.</summary>
    public static async Task<bool> IsMarkedByAsync(string directory, VllmModelRecord record, CancellationToken ct)
    {
        var marker = Path.Combine(directory, OwnerMarkerFileName);
        return record.OwnerToken is { } owner
               && File.Exists(marker)
               && string.Equals((await File.ReadAllTextAsync(marker, ct)).Trim(), owner, StringComparison.Ordinal);
    }

    public static string NewDeletingName() =>
        DeletingPrefix + Guid.NewGuid().ToString("N");

    /// <summary>Exactly <see cref="NewDeletingName" />'s form: the prefix and 32 lowercase hex digits.</summary>
    private static bool IsDeletingName(string name) =>
        name.Length == DeletingPrefix.Length + 32
        && name.StartsWith(DeletingPrefix, StringComparison.Ordinal)
        && !name.AsSpan(DeletingPrefix.Length).ContainsAnyExcept(LowerHexDigits);

    private static string FlattenRepo(string repo) =>
        repo.Replace("/", "--", StringComparison.Ordinal);

    private VllmModelRefusedException LinkRefused(string path) =>
        new($"{RelativeToModels(path)} is a symbolic link, which the engine refuses.");

    // The catalog's own repo form: each half one path segment, never a dot segment. \A…\z: '$' would accept a trailing line feed.
    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._-]*/[A-Za-z0-9][A-Za-z0-9._-]*\z",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex RepoGrammar();
}
