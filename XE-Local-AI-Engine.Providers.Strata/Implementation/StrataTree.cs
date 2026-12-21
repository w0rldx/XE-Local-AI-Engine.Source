namespace XE_Local_AI_Engine.Providers.Strata.Implementation;

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using XE_Local_AI_Engine.Providers.Abstractions;

/// <summary>Same manifest format for the three released trees and both reproducible preparation outputs.</summary>
internal sealed class StrataTree
{
    private readonly Dictionary<string, string> _verified = new(StringComparer.Ordinal);
    private readonly Lock _sync = new();

    internal async Task VerifyAsync(string directory, int files, long size, string digest, bool force, CancellationToken ct)
    {
        var entries = new SortedDictionary<string, FileInfo>(StringComparer.Ordinal);
        var identity = Inspect(directory, entries, files, size, ct);
        lock (_sync)
        {
            if (!force && _verified.TryGetValue(directory, out var saved) && saved == digest + identity)
            {
                return;
            }
        }

        using var tree = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (name, file) in entries)
        {
            var sha = await FileSha256.ComputeAsync(file.FullName, ct).ConfigureAwait(false);
            var execute = (file.UnixFileMode & UnixFileMode.UserExecute) == UnixFileMode.None ? 0 : 1;
            var line = string.Create(CultureInfo.InvariantCulture, $"{sha} {file.Length} {execute} {name}\n");
            tree.AppendData(Encoding.UTF8.GetBytes(line));
        }

        if (Convert.ToHexStringLower(tree.GetHashAndReset()) != digest || identity != Inspect(directory, entries, files, size, ct))
        {
            throw new InvalidDataException("A Strata file changed or does not match the reviewed manifest.");
        }

        lock (_sync)
        {
            if (_verified.Count >= 64)
            {
                _verified.Clear();
            }

            _verified[directory] = digest + identity;
        }
    }

    private static string Inspect(string directory, SortedDictionary<string, FileInfo> entries, int files, long size, CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException();
        }

        entries.Clear();
        using var metadata = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var remaining = size;
        Visit(new DirectoryInfo(directory), 0);
        if (remaining != 0 || entries.Count != files)
        {
            throw new InvalidDataException("Strata files are missing or incomplete.");
        }

        return Convert.ToHexStringLower(metadata.GetHashAndReset());

        void Visit(DirectoryInfo folder, int depth)
        {
            if (depth > 32 || !LinuxFileStatus.TryAppendIdentity(folder.FullName, directory: true, metadata))
            {
                throw new InvalidDataException("Unsafe Strata directory.");
            }

            var before = entries.Count;
            foreach (var item in folder.EnumerateFileSystemInfos().OrderBy(static info => info.Name, StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                if (item is DirectoryInfo subdirectory)
                {
                    Visit(subdirectory, depth + 1);
                    continue;
                }

                var file = (FileInfo)item;
                if (entries.Count >= files || !LinuxFileStatus.TryAppendIdentity(file.FullName, directory: false, metadata)
                                           || (file.UnixFileMode & ~(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute)) != UnixFileMode.None
                                           || remaining < file.Length)
                {
                    throw new InvalidDataException("A Strata file is unsafe or exceeds its manifest.");
                }

                remaining -= file.Length;
                var name = Path.GetRelativePath(directory, file.FullName);
                metadata.AppendData(Encoding.UTF8.GetBytes(name + "\0"));
                entries.Add(name, file);
            }

            if (before == entries.Count)
            {
                throw new InvalidDataException("Unexpected empty directory in Strata files.");
            }
        }
    }
}
