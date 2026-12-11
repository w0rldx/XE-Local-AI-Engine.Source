namespace XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     This process's open file descriptors on a path, read from <c>/proc/self/fd</c>. Linux only: elsewhere it reports none,
///     and the caller's own delete (which Windows refuses while a handle is open) is the check.
/// </summary>
internal static class ProcessFileHandles
{
    /// <summary>The targets of every descriptor whose path starts with <paramref name="pathPrefix" />, a deleted file's included.</summary>
    public static string[] OpenTo(string pathPrefix)
    {
        if (!OperatingSystem.IsLinux())
        {
            return [];
        }

        var handles = new List<string>();
        foreach (var descriptor in Directory.EnumerateFileSystemEntries("/proc/self/fd"))
        {
            try
            {
                if (new FileInfo(descriptor).LinkTarget is { } target && target.StartsWith(pathPrefix, StringComparison.Ordinal))
                {
                    handles.Add(target);
                }
            }
            catch (IOException)
            {
                // The descriptor closed between the listing and the read.
            }
        }

        return [.. handles];
    }
}
