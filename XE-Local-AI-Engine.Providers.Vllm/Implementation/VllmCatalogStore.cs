namespace XE_Local_AI_Engine.Providers.Vllm.Implementation;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.Python;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;

/// <summary>Catalog policy survives runtime removal. Never wait for the installation lock under this store's writer lock.</summary>
internal sealed class VllmCatalogStore
{
    internal const string NoRoot = "No XE runtime catalog key is provisioned in this build.";
    internal const string Revoked = "This installation was revoked. Select a different verified version.";
    internal const string DamageNotice = "The vLLM environment changed. Stop the server and reinstall this version from a trusted catalog, or choose another verified version.";
    internal const string Recovery = "The saved runtime policy or installation record could not be verified. Restore the last trusted state before starting vLLM.";

    private const int MaxStoredBytes = 3 * 1024 * 1024;
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 8
    };
    private readonly VllmRuntimeLayout _layout;
    private readonly RuntimeProfileTrust _trust;
    private readonly TimeProvider _clock;
    private readonly string _path;
    private readonly Lock _readLock = new();
    private State? _last;

    internal VllmCatalogStore(VllmRuntimeLayout layout, RuntimeProfileTrust trust, TimeProvider clock)
    {
        _layout = layout;
        _trust = trust;
        _clock = clock;
        _path = Path.Combine(Path.GetDirectoryName(layout.LockPath)!, "vllm-catalog.json");
    }

    internal bool CanImport => _trust.CanImport;

    internal Task<FileStream> AcquireAsync(CancellationToken ct) =>
        ManagedPythonToolchain.AcquireExclusiveLockAsync(_path + ".lock", VllmRuntimeService.DefaultLockWait, ct);

    internal State Read()
    {
        try
        {
            // Status and grant checks are synchronous. Compare the signed document itself, even across a same-size rename.
#pragma warning disable MA0045 // The synchronous runtime status contract must see a revocation before admitting a warm turn.
            using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length is 0 or > MaxStoredBytes || new FileInfo(_path).LinkTarget is not null)
            {
                return State.Invalid;
            }

            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
#pragma warning restore MA0045
            lock (_readLock)
            {
                if (_last is not null && bytes.AsSpan().SequenceEqual(_last.Bytes))
                {
                    return _last;
                }

                var saved = JsonSerializer.Deserialize<Saved>(bytes, Options);
                if (saved is null || saved.RevokedIds is null || saved.Damaged is null || saved.Damaged.Length > 1024
                    || saved.Damaged.Any(static id => !VllmProfile.IsDigest(id)) || saved.Generation is <= 0 or long.MaxValue || saved.RevokedIds.Length > 4096
                    || (saved.Document is null) != (saved.AcceptedAtUtc is null) || saved.RevokedIds.Any(static id => !ValidId(id)))
                {
                    return State.Invalid;
                }

                var state = saved.Document is null ? new State() : Decode(saved.Document);
                if (state.Catalog is { } catalog && (saved.AcceptedAtUtc is null || catalog.RevokedIds.Except(saved.RevokedIds, StringComparer.Ordinal).Any()))
                {
                    return State.Invalid;
                }

                if (state.Catalog is not null)
                {
                    LoadRetained(state);
                }

                state.Saved = saved;
                state.Bytes = bytes;
                _last = state;
                return state;
            }
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            lock (_readLock)
            {
                return _last is null ? new State() : State.Invalid;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or CryptographicException)
        {
            return State.Invalid;
        }
    }

    // An installed version retains its signed provenance. Only the current catalog can authorize a new installation.
    internal static string ReceiptPath(string directory) => Path.Combine(directory, ".xe-catalog.json");

    private void LoadRetained(State state)
    {
        var root = new DirectoryInfo(_layout.VersionsDirectory);
        if (!root.Exists || root.LinkTarget is not null || new DirectoryInfo(_layout.Root).LinkTarget is not null)
        {
            return;
        }

        foreach (var directory in root.EnumerateDirectories())
        {
            var id = directory.Name;
            if (!VllmProfile.IsDigest(id) || state.Profiles.ContainsKey(id) || directory.LinkTarget is not null
                || !File.Exists(VllmRuntimeLayout.TreeStatePathIn(directory.FullName)))
            {
                continue;
            }

            try
            {
                var path = ReceiptPath(directory.FullName);
#pragma warning disable MA0045 // Loaded once per policy change by the synchronous status contract.
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (stream.Length is 0 or > RuntimeProfileTrust.MaxBytes || new FileInfo(path).LinkTarget is not null)
                {
                    continue;
                }

                var bytes = new byte[stream.Length];
                stream.ReadExactly(bytes);
#pragma warning restore MA0045
                var signed = Decode(Encoding.UTF8.GetString(bytes));
                if (signed.Profiles.TryGetValue(id, out var profile) && !signed.Catalog!.RevokedIds.Contains(id, StringComparer.Ordinal))
                {
                    state.Profiles.Add(id, profile);
                    state.Retained.Add(id);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or CryptographicException)
            {
                // A missing or damaged historical receipt cannot authorize a launch or break the current catalog.
            }
        }
    }

    internal State Decode(string document)
    {
        var payload = _trust.Verify(document);
        var catalog = RuntimeProfileTrust.Parse<CatalogData>(payload);
        if (catalog.Schema != 1 || catalog.RuntimeId != RuntimeIds.Vllm || catalog.Sequence < 1
            || catalog.IssuedAtUtc == default || catalog.ExpiresAtUtc <= catalog.IssuedAtUtc
            || catalog.LatestStable.Length > 40 || !Version.TryParse(catalog.LatestStable, out _)
            || catalog.Profiles.Length > 8 || catalog.RevokedIds.Length > 1024 || catalog.RevokedIds.Any(static id => !ValidId(id)))
        {
            throw new InvalidDataException("This is not a supported vLLM catalog.");
        }

        var profiles = new Dictionary<string, VllmProfile>(StringComparer.Ordinal);
        foreach (var bytes in catalog.Profiles)
        {
            var profile = VllmProfile.Parse(bytes ?? throw new InvalidDataException(VllmProfile.Invalid));
            if (!profiles.TryAdd(profile.Id, profile))
            {
                throw new InvalidDataException("A profile was listed more than once.");
            }
        }

        if (catalog.RecommendedId is { } id && (!profiles.ContainsKey(id) || catalog.RevokedIds.Contains(id, StringComparer.Ordinal)))
        {
            throw new InvalidDataException("The catalog recommendation is unavailable.");
        }

        return new State { Catalog = catalog, Profiles = profiles, Digest = Convert.ToHexStringLower(SHA256.HashData(payload)) };
    }

    internal async Task<bool> ImportAsync(string document, InstalledVllmRuntimeStore installed, CancellationToken ct)
    {
        var next = Decode(document);
        var catalog = next.Catalog!;
        var writer = await AcquireAsync(ct).ConfigureAwait(false);
        await using (writer.ConfigureAwait(false))
        {
            var current = Read();
            var active = installed.Read();
            if (active is null && !installed.IsConfirmedAbsent())
            {
                throw new InvalidDataException(Recovery);
            }

            var now = _clock.GetUtcNow();
            if (current.Broken || current.Saved.AcceptedAtUtc > now || catalog.IssuedAtUtc > now.AddMinutes(5) || catalog.ExpiresAtUtc <= now)
            {
                throw new InvalidDataException("Cannot accept this catalog. Check the clock, validity period and stored policy.");
            }

            if (current.Digest == next.Digest)
            {
                return false;
            }

            if (current.Catalog?.Sequence >= catalog.Sequence)
            {
                throw new InvalidDataException("The catalog sequence must advance. Obtain a newer signed file.");
            }

            var revoked = current.Saved.RevokedIds.Union(catalog.RevokedIds, StringComparer.Ordinal).ToArray();
            if (revoked.Length > 4096 || catalog.RecommendedId is { } id && revoked.Contains(id, StringComparer.Ordinal))
            {
                throw new InvalidDataException("The updated catalog conflicts with the revocation policy.");
            }

            await WriteAsync(current.Saved with
            {
                Generation = current.NextGeneration(active),
                AcceptedAtUtc = now,
                Document = document,
                RevokedIds = revoked
            }, ct).ConfigureAwait(false);
            return true;
        }
    }

    internal Task WriteAsync(Saved state, CancellationToken ct)
    {
        // The envelope can expand when escaped inside the state document. Never publish an unreadable policy.
        var bytes = JsonSerializer.SerializeToUtf8Bytes(state, Options);
        if (bytes.Length > MaxStoredBytes)
        {
            throw new InvalidDataException("This catalog is too large to persist safely.");
        }

        return SecureFilePermissions.WriteAllBytesAtomicAsync(_path, bytes, ct);
    }

    internal static bool ValidId(string? id) => VllmProfile.IsDigest(id) || id is not null && id.StartsWith("xe-", StringComparison.Ordinal) && VllmProfile.IsDigest(id[3..]);

    internal sealed class CatalogData
    {
        public required int Schema { get; init; }

        public required string RuntimeId { get; init; }

        public required long Sequence { get; init; }

        public required DateTimeOffset IssuedAtUtc { get; init; }

        public required DateTimeOffset ExpiresAtUtc { get; init; }

        public required string LatestStable { get; init; }

        public required string? RecommendedId { get; init; }

        public required string[] RevokedIds { get; init; }

        public required byte[][] Profiles { get; init; }
    }

    internal sealed record Saved
    {
        public required long Generation { get; init; }

        public required DateTimeOffset? AcceptedAtUtc { get; init; }

        public required string? Document { get; init; }

        public required string[] RevokedIds { get; init; }

        public string[] Damaged { get; init; } = [];
    }

    internal sealed class State
    {
        internal static State Invalid { get; } = new() { Broken = true };
        internal bool Broken { get; init; }
        internal byte[] Bytes { get; set; } = [];
        internal Saved Saved { get; set; } = new() { Generation = 0, AcceptedAtUtc = null, Document = null, RevokedIds = [] };
        internal string? Digest { get; init; }
        internal CatalogData? Catalog { get; init; }
        internal Dictionary<string, VllmProfile> Profiles { get; init; } = new(StringComparer.Ordinal);
        internal HashSet<string> Retained { get; } = new(StringComparer.Ordinal);

        internal long Generation(InstalledVllmRuntime? installed) => Math.Max(Saved.Generation, installed?.Generation ?? 0);
        internal long NextGeneration(InstalledVllmRuntime? installed) => checked(Generation(installed) + 1);

        internal string? Blocked(string id) => Broken ? Recovery : Revocation(id);

        private string? Revocation(string id) => Saved.RevokedIds.Contains(id, StringComparer.Ordinal) ? Revoked : null;
    }
}
