namespace XE_Local_AI_Engine.Providers.Vllm.Implementation;

using System.Text.Json;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;

/// <summary>Reads and atomically replaces <c>installed-vllm-runtime.json</c>, the record of the adopted runtime.</summary>
/// <remarks>
///     An unreadable record reads as absent: the only safe reading is "nothing installed", so the next install rebuilds instead
///     of trusting it. <see cref="IsConfirmedAbsent" /> tells a missing record from an unreadable one where that matters.
/// </remarks>
internal sealed class InstalledVllmRuntimeStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        MaxDepth = 8,
        WriteIndented = true
    };

    private readonly string _statePath;

    public InstalledVllmRuntimeStore(string statePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(statePath);
        _statePath = statePath;
    }

    /// <summary>Whether two records name one installation: every adoption writes a new install time, and the lockfile names what it holds.</summary>
    public static bool SameInstallation(InstalledVllmRuntime? left, InstalledVllmRuntime? right) =>
        left is null
            ? right is null
            : right is not null && left.InstalledAtUtc == right.InstalledAtUtc && left.VersionId == right.VersionId
              && left.EnvironmentStamp == right.EnvironmentStamp
              && left.EnvironmentSha256 == right.EnvironmentSha256 && left.ProjectSha256 == right.ProjectSha256 && left.SnapshotSha256 == right.SnapshotSha256
              && string.Equals(left.LockfileSha256, right.LockfileSha256, StringComparison.Ordinal);

    public InstalledVllmRuntime? Read()
    {
        try
        {
            if (!File.Exists(_statePath))
            {
                return null;
            }

            // Sync by contract: the synchronous GetStatus() reads it, and the record is a few hundred bytes.
#pragma warning disable MA0045 // Contract-forced: sync status read.
            using var stream = new FileStream(_statePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length is 0 or > 32 * 1024 || new FileInfo(_statePath).LinkTarget is not null)
            {
                return null;
            }

            var state = JsonSerializer.Deserialize<InstalledVllmRuntime>(stream, SerializerOptions);
            return state is null || state.Generation is < 0 or long.MaxValue || state.InstalledBytes < 0
                   || state.VersionId is { } id && !VllmProfile.IsDigest(id)
                   || state.PreviousId is { } previous && !VllmCatalogStore.ValidId(previous)
                ? null
                : state;
#pragma warning restore MA0045
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Whether no file is at the path, as its open reports it: a record that exists but cannot be read or parsed is not absent.</summary>
    public bool IsConfirmedAbsent()
    {
        try
        {
            if (new FileInfo(_statePath).LinkTarget is not null)
            {
                return false;
            }

#pragma warning disable MA0045 // Contract-forced: the synchronous status read calls it.
            using var stream = new FileStream(_statePath, FileMode.Open, FileAccess.Read, FileShare.Read);
#pragma warning restore MA0045
            return false;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public async Task WriteAsync(InstalledVllmRuntime state)
    {
        ArgumentNullException.ThrowIfNull(state);
        Directory.CreateDirectory(Path.GetDirectoryName(_statePath)!);

        // No token: the write sits between the swap's renames and the backup delete, where a cancellation must not land.
        await SecureFilePermissions.WriteJsonAtomicAsync(_statePath, state, SerializerOptions, CancellationToken.None).ConfigureAwait(false);
    }
}
