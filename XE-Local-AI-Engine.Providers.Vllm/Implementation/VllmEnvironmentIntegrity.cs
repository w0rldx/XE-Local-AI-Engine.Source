namespace XE_Local_AI_Engine.Providers.Vllm.Implementation;

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Python;

/// <summary>Bind the installed files to the successful offline sync. Never traverse a directory alias or hash generated kernel caches.</summary>
internal static class VllmEnvironmentIntegrity
{
    internal static async Task<string> ComputeAsync(string project, CancellationToken ct, Action<string>? progress = null, bool metadataOnly = false)
    {
        var root = new DirectoryInfo(Path.Combine(project, ".venv"));
        if (root.LinkTarget is not null)
        {
            throw new ManagedPythonException("The selected vLLM environment is a link.");
        }

        long verified = 0;
        var reportAt = 1L << 30;
        progress?.Invoke("Checking the installed vLLM files against their SHA-256 receipt.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await AppendAsync(root).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash.GetHashAndReset());

        async Task AppendAsync(DirectoryInfo directory)
        {
            if (OperatingSystem.IsLinux() && !LinuxFileStatus.TryAppendIdentity(directory.FullName, directory: true, metadataOnly ? hash : null))
            {
                throw new ManagedPythonException("A vLLM installation directory is missing or linked.");
            }

            foreach (var item in directory.EnumerateFileSystemInfos().OrderBy(static f => f.Name, StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                var name = Path.GetRelativePath(root.FullName, item.FullName);
                if (item.LinkTarget is { } target)
                {
                    var alias = target == "python" && (name == "bin/python3" || name == "bin/python" + ManagedPythonPins.PythonMinor);
                    if (name != "bin/python" && !alias && !(name == "lib64" && target == "lib"))
                    {
                        throw new ManagedPythonException("The vLLM environment contains an unexpected link.");
                    }

                    hash.AppendData(Encoding.UTF8.GetBytes($"{name}\0link\0{target}\0"));
                    if (name != "bin/python")
                    {
                        continue;
                    }
                }

                if (item is DirectoryInfo child)
                {
                    await AppendAsync(child).ConfigureAwait(false);
                    continue;
                }

                if (OperatingSystem.IsLinux() && name != "bin/python")
                {
                    if (!LinuxFileStatus.TryAppendIdentity(item.FullName, directory: false, metadataOnly ? hash : null))
                    {
                        throw new ManagedPythonException("A vLLM installation file is missing, linked or not a regular file.");
                    }

                    if (metadataOnly && name != "pyvenv.cfg")
                    {
                        hash.AppendData(Encoding.UTF8.GetBytes($"{name}\0"));
                        continue;
                    }
                }

                var file = await FileSha256.ComputeWithLengthAsync(item.FullName, ct).ConfigureAwait(false);
                hash.AppendData(Encoding.UTF8.GetBytes($"{name}\0file\0{file.Sha256}\0"));
                verified += file.SizeBytes;
                if (progress is not null && verified >= reportAt)
                {
                    progress(string.Create(CultureInfo.InvariantCulture, $"Checked {verified >> 30} GiB of installed vLLM files."));
                    reportAt = ((verified >> 30) + 1) << 30;
                }
            }
        }
    }
}
