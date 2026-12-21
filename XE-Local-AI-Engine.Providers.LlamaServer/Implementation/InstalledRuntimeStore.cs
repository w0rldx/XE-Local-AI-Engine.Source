namespace XE_Local_AI_Engine.Providers.LlamaServer.Implementation;

using System.Text.Json;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;

/// <summary>
///     Default <see cref="IInstalledRuntimeStore" />: persists <see cref="InstalledRuntimeState" /> to
///     <c>installed-runtime.json</c> under the cache root.
/// </summary>
/// <remarks>
///     Tolerant deserialize (absent/corrupt → <see langword="null" />); writes go through
///     <see cref="SecureFilePermissions.WriteJsonAtomicAsync{T}" />, atomic and owner-only.
/// </remarks>
public sealed class InstalledRuntimeStore : IInstalledRuntimeStore, IDisposable
{
    private const string StateFileName = "installed-runtime.json";

    /// <summary>Attempts <see cref="AcquireAsync" /> makes, 25 ms apart — just under ten seconds of waiting on another node.</summary>
    internal const string InvalidState = "The llama.cpp selection record is unreadable. Restore its last valid copy before starting or changing builds.";

    private const int MaxStateBytes = 1024 * 1024;
    private const int LockAttempts = 400;

    private static readonly TimeSpan LockPollInterval = TimeSpan.FromMilliseconds(25);

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        MaxDepth = 12
    };

    private readonly SemaphoreSlim _lock = new(initialCount: 1, maxCount: 1);
    private readonly string _statePath;

    /// <summary>Creates the store under <paramref name="cacheRoot" /> (defaulting to the shared app cache root).</summary>
    public InstalledRuntimeStore(string? cacheRoot = null)
    {
        var root = string.IsNullOrWhiteSpace(cacheRoot) ? RuntimeCacheDirectory.Resolve() : cacheRoot;
        _statePath = Path.Combine(root, StateFileName);
    }

    public void Dispose()
    {
        _lock.Dispose();
    }

    /// <inheritdoc />
    public async Task<IDisposable> AcquireAsync(CancellationToken ct)
    {
        var lockPath = _statePath + ".lock";
        Directory.CreateDirectory(Path.GetDirectoryName(_statePath)!);

        // FileShare.None is a real OS lock on every platform we ship (flock on Unix, a share mode on Windows) and is released with the handle, a dying process included, so a
        // leftover lock FILE never wedges anyone. Held only across a read-then-write, so exhausting the wait means another node is stuck mid-update: overwriting it blind is worse.
        for (var attempt = 1; attempt < LockAttempts; attempt++)
        {
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                await Task.Delay(LockPollInterval, ct).ConfigureAwait(false);
            }
        }

        // Budget spent: the last attempt surfaces its own IOException rather than a synthesized one.
        return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    /// <inheritdoc />
    public async Task<InstalledRuntimeState?> ReadAsync(CancellationToken ct)
    {
        try
        {
            var state = await ReadInventoryAsync(ct).ConfigureAwait(false);
            return state is { Removed: true } ? null : state;
        }
        catch (LlamaRuntimeException)
        {
            // Legacy status queries tolerate an unreadable record. Acquisition and mutation use the strict inventory.
            return null;
        }
    }

    public IDisposable AcquireUsage(bool exclusive)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_statePath)!);
        try
        {
            return new FileStream(_statePath + ".use", FileMode.OpenOrCreate,
                exclusive ? FileAccess.ReadWrite : FileAccess.Read, exclusive ? FileShare.None : FileShare.ReadWrite);
        }
        catch (IOException exception)
        {
            throw new LlamaRuntimeException("Another process is using or changing the llama.cpp runtime. Stop its models and retry.", exception);
        }
    }

    public async Task<InstalledRuntimeState?> ReadInventoryAsync(CancellationToken ct)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            try
            {
                if (new FileInfo(_statePath).LinkTarget is not null)
                {
                    throw new LlamaRuntimeException(InvalidState);
                }

                await using var stream = new FileStream(_statePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (stream.Length is 0 or > MaxStateBytes)
                {
                    throw new LlamaRuntimeException(InvalidState);
                }

                var state = await JsonSerializer.DeserializeAsync<InstalledRuntimeState>(stream, SerializerOptions, ct).ConfigureAwait(false);
                return Validate(state);
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                return null;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
                throw new LlamaRuntimeException(InvalidState, exception);
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    private static InstalledRuntimeState Validate(InstalledRuntimeState? state)
    {
        if (state is null || state.Tag is null || state.Asset is null || state.Sha256 is null
            || state.Generation is < 0 or long.MaxValue || state.Builds is null || !Enum.IsDefined(state.Variant)
            || state.Builds.Any(static build => build is null || !Enum.IsDefined(build.Variant) || !LlamaCppBinaryManager.IsValidTag(build.Tag)
                                                || !LlamaCppBinaryManager.IsValidAssetName(build.Asset) || !Digest(build.Sha256) || !Digest(build.TreeSha256)
                                                || build.TreeStamp is { } stamp && !Digest(stamp)
                                                || build.CompanionSha256 is { } companion && !Digest(companion) || build.Bytes < 0)
            || state.Builds.DistinctBy(static build => build.Id, StringComparer.Ordinal).Count() != state.Builds.Count
            || state.ExactVersion && (state.Removed || state.SourceBuildPath is not null || !state.Builds.Any(build =>
                build.Tag == state.Tag && build.Variant == state.Variant && build.Sha256 == state.Sha256 && build.Asset == state.Asset)))
        {
            throw new LlamaRuntimeException(InvalidState);
        }

        return state;

        static bool Digest(string? value) =>
            value is { Length: 64 } && value.All(Uri.IsHexDigit);
    }

    /// <inheritdoc />
    public async Task WriteAsync(InstalledRuntimeState state, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(state);

        var prior = await ReadInventoryAsync(ct).ConfigureAwait(false);
        var changed = prior is { Removed: false, SourceBuildPath: null } && (prior.Tag != state.Tag || prior.Variant != state.Variant || state.Removed || state.SourceBuildPath is not null);
        var previousId = changed ? LlamaCppBuildReceipt.Key(prior!.Tag, prior.Variant) : prior?.PreviousId;
        var builds = state.Builds.Concat(prior?.Builds ?? []).DistinctBy(static build => build.Id, StringComparer.Ordinal).ToArray();
        state = state with
        {
            Generation = checked((prior?.Generation ?? 0) + 1),
            PreviousId = builds.Any(build => build.Id == previousId) ? previousId : null,
            Builds = builds
        };

        var bytes = JsonSerializer.SerializeToUtf8Bytes(Validate(state), SerializerOptions);
        if (bytes.Length > MaxStateBytes)
        {
            throw new LlamaRuntimeException("The llama.cpp build inventory exceeds its size limit.");
        }

        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_statePath)!);
            await SecureFilePermissions.WriteAllBytesAtomicAsync(_statePath, bytes, ct).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <inheritdoc />
    public async Task DeleteAsync(CancellationToken ct)
    {
        if (await ReadInventoryAsync(ct).ConfigureAwait(false) is { Removed: false })
        {
            await WriteAsync(new InstalledRuntimeState(string.Empty, string.Empty, string.Empty, GpuVariant.Cpu, default)
            {
                Removed = true
            }, ct).ConfigureAwait(false);
        }
    }
}
