namespace XE_Local_AI_Engine.Providers.Vllm.Implementation;

using System.IO.Compression;
using System.Net;
using System.Text;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Python;

/// <summary>Materializes a local, frozen uv project from an authenticated binary closure. No registry is consulted by uv.</summary>
internal static class VllmWheelhouse
{
    internal static async Task StageAsync(HttpClient client, VllmProfile profile, string directory, bool download, Action<string> progress, CancellationToken ct)
    {
        var wheels = Path.Combine(directory, "wheels");
        Directory.CreateDirectory(wheels);
        RefuseLink(new DirectoryInfo(wheels));
        var index = 0;
        long expanded = 0;
        foreach (var wheel in profile.Wheels)
        {
            ct.ThrowIfCancellationRequested();
            progress($"Checking wheel {++index} of {profile.Wheels.Length} ({wheel.Name} {wheel.Version}).");
            var path = Path.Combine(wheels, wheel.Filename);
            var cached = new FileInfo(path);
            RefuseLink(cached);
            if (cached.Exists && OperatingSystem.IsLinux() && !LinuxFileStatus.TryAppendIdentity(path, directory: false, null))
            {
                throw new ManagedPythonException("A cached wheel is linked or not a regular file. Check its location before retrying.");
            }

            if (!cached.Exists || cached.Length != wheel.Bytes || !await FileSha256.MatchesAsync(path, wheel.Sha256, ct).ConfigureAwait(false))
            {
                if (!download)
                {
                    throw new ManagedPythonException($"The offline wheel for {wheel.Name} {wheel.Version} is missing or damaged. Confirm a download to repair it.");
                }

                await DownloadAsync(client, wheel, path, ct).ConfigureAwait(false);
            }

            expanded += await CheckArchiveAsync(path, ct).ConfigureAwait(false);
            if (expanded > profile.InstalledBytes + (1L << 30))
            {
                throw new ManagedPythonException("The locked wheels exceed the qualified disk budget.");
            }
        }

        await SecureFilePermissions.WriteAllBytesAtomicAsync(Path.Combine(directory, VllmRuntimeLayout.ProjectFileName),
            Encoding.UTF8.GetBytes(Project(profile)), ct).ConfigureAwait(false);
        await SecureFilePermissions.WriteAllBytesAtomicAsync(Path.Combine(directory, VllmRuntimeLayout.LockfileName),
            Encoding.UTF8.GetBytes(Lock(profile)), ct).ConfigureAwait(false);
    }

    internal static void DiscardPartialDownloads(VllmProfile profile, string directory)
    {
        var wheels = new DirectoryInfo(Path.Combine(directory, "wheels"));
        if (!wheels.Exists || wheels.LinkTarget is not null)
        {
            return;
        }

        var names = profile.Wheels.Select(static w => w.Filename).ToHashSet(StringComparer.Ordinal);
        foreach (var file in wheels.EnumerateFiles("*.part"))
        {
            var stem = Path.GetFileNameWithoutExtension(file.Name);
            var split = stem.LastIndexOf('.');
            if (split > 0 && names.Contains(stem[..split]) && Guid.TryParseExact(stem[(split + 1)..], "N", out _) && file.LinkTarget is null)
            {
                BestEffortFile.TryDeleteFile(file.FullName);
            }
        }
    }

    private static void RefuseLink(FileSystemInfo path)
    {
        if (path.LinkTarget is not null)
        {
            throw new ManagedPythonException("The vLLM wheel cache contains a link. Check its location before retrying.");
        }
    }

    private static async Task<long> CheckArchiveAsync(string path, CancellationToken ct)
    {
        await using var archive = await ZipFile.OpenReadAsync(path, ct).ConfigureAwait(false);
        var names = new HashSet<string>(StringComparer.Ordinal);
        long expanded = 0;
        foreach (var entry in archive.Entries)
        {
            var name = entry.FullName.TrimEnd('/');
            var kind = (entry.ExternalAttributes >> 16) & 0xF000;
            if (name.Length is 0 or > 1024 || kind is not (0 or 0x8000 or 0x4000) || name.Contains('\\', StringComparison.Ordinal) || name.Contains(':', StringComparison.Ordinal)
                || name.Split('/').Any(static part => part is "" or "." or "..") || !names.Add(name) || names.Count > 250000)
            {
                throw new ManagedPythonException("A wheel contains unsafe archive entries.");
            }

            expanded = checked(expanded + entry.Length);
        }

        return expanded;
    }

    private static async Task DownloadAsync(HttpClient client, VllmProfile.Wheel wheel, string path, CancellationToken ct)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(30));
            using var response = await OpenAsync(client, wheel, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength is { } length && length != wheel.Bytes)
            {
                throw new ManagedPythonException($"The {wheel.Name} wheel was unavailable or its size changed.");
            }

            await using var input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, FileOptions.Asynchronous))
            {
                var buffer = new byte[131072];
                long total = 0;
                int count;
                while ((count = await input.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) > 0)
                {
                    total += count;
                    if (total > wheel.Bytes)
                    {
                        throw new ManagedPythonException("A wheel exceeded the signed download size.");
                    }

                    await output.WriteAsync(buffer.AsMemory(0, count), timeout.Token).ConfigureAwait(false);
                }
            }

            if (new FileInfo(temporary).Length != wheel.Bytes || !await FileSha256.MatchesAsync(temporary, wheel.Sha256, ct).ConfigureAwait(false))
            {
                throw new ManagedPythonException($"The downloaded {wheel.Name} wheel failed its integrity check.");
            }

            ct.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception exception) when (exception is HttpRequestException || exception is OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new ManagedPythonException($"The {wheel.Name} wheel could not be downloaded. Check the connection and retry.", exception);
        }
        finally
        {
            BestEffortFile.TryDeleteFile(temporary);
        }
    }

    private static async Task<HttpResponseMessage> OpenAsync(HttpClient client, VllmProfile.Wheel wheel, CancellationToken ct)
    {
        var response = await client.GetAsync(wheel.DownloadUri(), HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (wheel.Source != "flashinfer" || response.StatusCode != HttpStatusCode.Found)
        {
            return response;
        }

        var location = response.Headers.Location;
        response.Dispose();
        if (location is not { IsAbsoluteUri: true, Scheme: "https", Host: "release-assets.githubusercontent.com", IsDefaultPort: true, UserInfo.Length: 0 })
        {
            throw new ManagedPythonException("The wheel download was redirected outside the approved release service.");
        }

        return await client.GetAsync(location, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
    }

    internal static string Project(VllmProfile profile)
    {
        var packages = string.Join(", ", profile.Wheels.Select(static w => $"\"{w.Name}=={w.Version}\""));
        return $"[project]\nname = \"xe-vllm-runtime\"\nversion = \"0.1.0\"\nrequires-python = \"=={ManagedPythonPins.PythonMinor}.*\"\ndependencies = [{packages}]\n";
    }

    internal static string Lock(VllmProfile profile)
    {
        var result = new StringBuilder($"version = 1\nrevision = 5\nrequires-python = \"=={ManagedPythonPins.PythonMinor}.*\"\n");
        foreach (var wheel in profile.Wheels)
        {
            result.Append("\n[[package]]\nname = \"").Append(wheel.Name).Append("\"\nversion = \"").Append(wheel.Version)
                  .Append("\"\nsource = { path = \"wheels/").Append(wheel.Filename)
                  .Append("\" }\nwheels = [{ filename = \"").Append(wheel.Filename).Append("\", hash = \"sha256:").Append(wheel.Sha256).Append("\" }]\n");
        }

        result.Append("\n[[package]]\nname = \"xe-vllm-runtime\"\nversion = \"0.1.0\"\nsource = { virtual = \".\" }\ndependencies = [\n");
        foreach (var wheel in profile.Wheels)
        {
            result.Append("    { name = \"").Append(wheel.Name).Append("\" },\n");
        }

        return result.Append("]\n").ToString();
    }
}
