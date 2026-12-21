namespace XE_Local_AI_Engine.Providers.Strata.Implementation;

using System.Formats.Tar;
using System.IO.Compression;
using Microsoft.Extensions.Logging;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.ProcessSupervision;

internal sealed class StrataAssets
{
    private readonly IHttpClientFactory _http;
    private readonly ILogger _logger;
    private readonly StrataTree _tree = new();

    internal StrataAssets(IHttpClientFactory http, ILogger logger)
    {
        _http = http;
        _logger = logger;
    }

    internal async Task InstallAsync(StrataProfile profile, string stage, Action<string> progress, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(45));
        using var client = _http.CreateClient(nameof(StrataAssets));
        var archive = Path.Combine(stage, "component.tar.gz");
        foreach (var asset in profile.Assets)
        {
            progress($"Downloading {asset.Name} {asset.Version}");
            var download = new ManagedRuntimeArchiveInstaller(client, "Strata", "strata", asset.Bytes,
                static (message, cause) => new InvalidDataException(message, cause), _logger);
            await download.DownloadToFileAsync(asset.Url, archive, timeout.Token).ConfigureAwait(false);
            progress($"Verifying {asset.Name}");
            if (new FileInfo(archive).Length != asset.Bytes || !await FileSha256.MatchesAsync(archive, asset.Sha256, timeout.Token).ConfigureAwait(false))
            {
                throw new InvalidDataException("A Strata download did not match its pin.");
            }

            var target = Path.Combine(stage, asset.Name);
            Directory.CreateDirectory(target);
            await ExtractAsync(archive, target, asset, timeout.Token).ConfigureAwait(false);
            File.Delete(archive);
        }

        await VerifyAsync(profile, stage, force: true, timeout.Token).ConfigureAwait(false);
    }

    internal async Task VerifyAsync(StrataProfile profile, string directory, bool force, CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux() || !LinuxFileStatus.IsOwnerOnlyDirectory(directory, LinuxFileStatus.EffectiveUserId)
                                       || Directory.EnumerateFileSystemEntries(directory).Take(4).Count() != 3)
        {
            throw new InvalidDataException("Unexpected Strata installation contents.");
        }

        foreach (var asset in profile.Assets)
        {
            await _tree.VerifyAsync(Path.Combine(directory, asset.Name), asset.Files, asset.ExpandedBytes, asset.TreeSha256, force, ct).ConfigureAwait(false);
        }
    }

    internal static async Task ExtractAsync(string archive, string target, StrataProfile.Asset asset, CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException();
        }

        await using var source = File.OpenRead(archive);
        await using var gzip = new GZipStream(source, CompressionMode.Decompress);
        await using var tar = new TarReader(gzip);
        var remaining = asset.ExpandedBytes;
        var count = asset.Files;
        var aliases = 0;
        while (await tar.GetNextEntryAsync(copyData: false, ct).ConfigureAwait(false) is { } entry)
        {
            var name = entry.Name;
            if (name.Length is 0 or > 1024 || name.Any(static c => c is < ' ' or > '~' or '\\')
                                           || name.Split('/').Any(static part => part is "" or "." or ".."))
            {
                throw new InvalidDataException("Unsafe Strata archive path.");
            }

            // Control ships optional aliases for Python and terminfo. Never materialize or follow them.
            if (entry.EntryType == TarEntryType.SymbolicLink && asset.Name == "control" && ++aliases <= 2048)
            {
                continue;
            }

            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile)
                || --count < 0 || entry.Length > remaining || (entry.DataStream is null && entry.Length != 0))
            {
                throw new InvalidDataException("Unexpected Strata archive contents.");
            }

            remaining -= entry.Length;
            var path = Path.Combine(target, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await using var output = new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | (entry.Mode & UnixFileMode.UserExecute)
            });
            if (entry.DataStream is { } data)
            {
                await data.CopyToAsync(output, ct).ConfigureAwait(false);
            }
        }

        if (remaining != 0 || count != 0)
        {
            throw new InvalidDataException("Incomplete Strata archive.");
        }
    }
}
