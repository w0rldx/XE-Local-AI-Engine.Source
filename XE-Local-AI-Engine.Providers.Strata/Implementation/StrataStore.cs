namespace XE_Local_AI_Engine.Providers.Strata.Implementation;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>One atomic activation pointer. Policy survives uninstall. Writers always take the use lock before the policy lock, except catalog import which only needs policy.</summary>
internal sealed class StrataStore
{
    internal const string Recovery = "The Strata policy could not be verified. Restore the last trusted state.";
    internal const string Busy = "Strata is in use. Stop it and wait for any active operation before retrying.";

    internal const string Stale = "The Strata selection changed. Refresh and retry.";

    // 17 base64 catalogs plus 4,096 revocations and slot metadata must fit in the 2 MiB policy file.
    private const int MaxCatalogBytes = 64 * 1024;

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly RuntimeProfileTrust _trust;
    private readonly string _state;
    private readonly string _marker;
    private volatile bool _seen;

    internal StrataStore(string root, RuntimeProfileTrust trust)
    {
        Root = root;
        _trust = trust;
        _state = Path.Combine(root, "state.json");
        _marker = Path.Combine(root, ".initialized");
    }

    internal string Root { get; }
    internal bool CanImport => _trust.CanImport;

    internal string PathFor(Guid slot) =>
        Path.Combine(Root, $"version-{slot:N}");

    internal static void EnsurePrivate(string directory)
    {
        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException();
        }

        Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if (!LinuxFileStatus.IsOwnerOnlyDirectory(directory, LinuxFileStatus.EffectiveUserId))
        {
            throw new InvalidDataException("A private, owner-only Strata directory is required.");
        }
    }

    internal async Task<FileStream?> AcquireWriterOrNullAsync(CancellationToken ct)
    {
        EnsurePrivate(Root);
        var path = Path.Combine(Root, "policy.lock");
        for (var attempt = 0; attempt < 40; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), ct).ConfigureAwait(false);
            }
        }

        return null;
    }

    internal FileStream? AcquireLeaseOrNull(bool readOnly = false)
    {
        EnsurePrivate(Root);
        var path = Path.Combine(Root, "use.lock");
        try
        {
            return readOnly
                ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)
                : new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (FileNotFoundException ex) when (readOnly)
        {
            throw new InvalidOperationException("Install Strata before loading a model.", ex);
        }
        catch (IOException)
        {
            return null;
        }
    }

    internal State Read()
    {
        try
        {
            if (!OperatingSystem.IsLinux() || !Directory.Exists(Root))
            {
                return _seen ? State.Invalid : new State();
            }

            if (!LinuxFileStatus.IsOwnerOnlyDirectory(Root, LinuxFileStatus.EffectiveUserId))
            {
                return State.Invalid;
            }
#pragma warning disable MA0045 // Warm-turn admission must observe replacement or revocation before granting a lease.
            using var stream = new FileStream(_state, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length is 0 or > RuntimeProfileTrust.MaxBytes || !LinuxFileStatus.TryAppendIdentity(_state, directory: false, null))
            {
                return State.Invalid;
            }

            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
#pragma warning restore MA0045
            _seen = true;
            var saved = RuntimeProfileTrust.Parse<Saved>(bytes);
            if (saved.Generation is <= 0 or long.MaxValue || saved.Revoked.Count > 4096 || saved.Revoked.Any(static id => !SignedRuntimeCatalog.ValidId(id))
                || (saved.Document is null) != (saved.AcceptedAtUtc is null) || saved.Installed.Count > 16 || saved.Retiring.Count > 17
                || saved.Retiring.Contains(Guid.Empty) || saved.Installed.Any(static item => item is null || item.Slot == Guid.Empty
                                                                                                          || item.Receipt is { Length: > MaxCatalogBytes } || !SignedRuntimeCatalog.IsDigest(item.Id))
                || saved.Installed.Select(static item => item.Slot).Concat(saved.Retiring).Distinct().Count() != saved.Installed.Count + saved.Retiring.Count
                || saved.Installed.Select(static item => item.Id).Distinct(StringComparer.Ordinal).Count() != saved.Installed.Count
                || saved.ActiveId is null && saved.Installed.Count != 0 || saved.ActiveId is not null && saved.Find(saved.ActiveId) is null
                || saved.PreviousId is not null && (saved.Find(saved.PreviousId) is null || saved.PreviousId == saved.ActiveId))
            {
                return State.Invalid;
            }

            var state = saved.Document is null ? new State() : Decode(Encoding.UTF8.GetString(saved.Document));
            if (state.Catalog is { } catalog && catalog.RevokedIds.Except(saved.Revoked, StringComparer.Ordinal).Any())
            {
                return State.Invalid;
            }

            foreach (var item in saved.Installed)
            {
                if (state.Profiles.ContainsKey(item.Id) || item.Receipt is null)
                {
                    continue;
                }

                try
                {
                    var retained = Decode(Encoding.UTF8.GetString(item.Receipt));
                    if (retained.Profiles.TryGetValue(item.Id, out var profile) && retained.Catalog is { } receipt && !receipt.RevokedIds.Contains(item.Id, StringComparer.Ordinal))
                    {
                        state.Profiles.Add(item.Id, profile);
                        state.Retained.Add(item.Id);
                    }
                }
                catch (Exception ex) when (ex is InvalidDataException or CryptographicException)
                {
                    // A retired key or damaged historical receipt cannot authorize a launch or invalidate the current policy.
                }
            }

            state.Saved = saved;
            return state;
        }
        catch (FileNotFoundException)
        {
            return _seen || File.Exists(_marker) || Directory.EnumerateDirectories(Root, "version-*").Any() ? State.Invalid : new State();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or CryptographicException)
        {
            return State.Invalid;
        }
    }

    internal State Decode(string document)
    {
        if (Encoding.UTF8.GetByteCount(document) > MaxCatalogBytes)
        {
            throw new InvalidDataException("A Strata catalog may be at most 64 KiB.");
        }

        var catalog = SignedRuntimeCatalog.Decode(_trust, document, RuntimeIds.Strata);
        var state = new State
        {
            Catalog = catalog
        };
        foreach (var profile in catalog.Profiles.Select(StrataProfile.Parse))
        {
            state.Profiles[profile.Id] = profile;
        }

        return state;
    }

    internal async Task SaveAsync(Saved saved, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(saved, Options);
        if (bytes.Length > RuntimeProfileTrust.MaxBytes || saved.Generation == long.MaxValue || saved.Installed.Count > 16)
        {
            throw new InvalidDataException("Remove retained Strata versions before installing more.");
        }

        await SecureFilePermissions.WriteAllBytesAtomicAsync(_state, bytes, ct).ConfigureAwait(false);
        _seen = true;
        if (!File.Exists(_marker))
        {
            await SecureFilePermissions.WriteAllBytesAtomicAsync(_marker, "strata"u8.ToArray(), CancellationToken.None).ConfigureAwait(false);
        }
    }

    internal sealed class Installed
    {
        public required Guid Slot { get; init; }
        public required string Id { get; init; }
        public required byte[]? Receipt { get; init; }
    }

    internal sealed record Saved
    {
        public required long Generation { get; init; }
        public required byte[]? Document { get; init; }
        public required DateTimeOffset? AcceptedAtUtc { get; init; }
        public required IReadOnlyList<string> Revoked { get; init; }
        public required string? ActiveId { get; init; }
        public required string? PreviousId { get; init; }
        public required IReadOnlyList<Installed> Installed { get; init; }
        public required IReadOnlyList<Guid> Retiring { get; init; }

        internal Installed? Find(string? id) =>
            Installed.FirstOrDefault(item => item.Id == id);
    }

    internal sealed class State
    {
        internal static State Invalid { get; } = new()
        {
            Broken = true
        };

        internal bool Broken { get; init; }
        internal SignedRuntimeCatalog? Catalog { get; init; }

        internal Dictionary<string, StrataProfile> Profiles { get; } = new(StringComparer.Ordinal)
        {
            [StrataProfile.BuiltIn.Id] = StrataProfile.BuiltIn
        };

        internal HashSet<string> Retained { get; } = new(StringComparer.Ordinal);

        internal Saved Saved { get; set; } = new()
        {
            Generation = 0,
            Document = null,
            AcceptedAtUtc = null,
            Revoked = [],
            ActiveId = null,
            PreviousId = null,
            Installed = [],
            Retiring = []
        };

        internal string? Recommended => Catalog is null ? StrataProfile.BuiltIn.Id : Catalog.RecommendedId;

        internal string? Blocked(string id)
        {
            if (Broken)
            {
                return Recovery;
            }

            if (!Profiles.ContainsKey(id))
            {
                return "This older installation has no verifiable profile. Select another version or remove Strata.";
            }

            return Saved.Revoked.Contains(id, StringComparer.Ordinal) ? "This Strata profile has been revoked." : null;
        }

        internal string? DownloadBlocked(string id, DateTimeOffset now) =>
            Retained.Contains(id)
            || id != StrataProfile.BuiltIn.Id && (Catalog is null || Catalog.ExpiresAtUtc <= now || Saved.AcceptedAtUtc > now)
                ? "Import a current signed profile before installing this version."
                : null;
    }
}
