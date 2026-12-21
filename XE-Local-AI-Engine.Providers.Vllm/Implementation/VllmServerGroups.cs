namespace XE_Local_AI_Engine.Providers.Vllm.Implementation;

using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;

/// <summary>
/// A node's own spawn receipt authorizes its reaper. Other nodes sharing the cache may only check whether the
/// group is gone. A crashed parent drops its kernel lock even if a CUDA worker still belongs to that group.
/// </summary>
[SupportedOSPlatform("linux")]
internal static class VllmServerGroups
{
    internal static string DirectoryPath(VllmRuntimeLayout layout) =>
        layout.LockPath + ".groups";

    // Called with the exclusive runtime lock. No cooperating node can be between reserve and publish here.
    internal static bool InUse(VllmRuntimeLayout layout)
    {
        var directory = new DirectoryInfo(DirectoryPath(layout));
        if (directory.LinkTarget is not null)
        {
            return true;
        }

        try
        {
            return directory.EnumerateFileSystemInfos().Any(IsActive);
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
    }

    // CreateNew serializes starts for the same device. A crash before publication leaves an unknown owner.
    internal static string Reserve(VllmRuntimeLayout layout, string gpu)
    {
        var directory = new DirectoryInfo(DirectoryPath(layout));
        if (directory.LinkTarget is not null)
        {
            throw Busy();
        }

        Directory.CreateDirectory(directory.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(gpu)));
        if (!Guid.TryParse(LinuxBootId.Current, out var boot))
        {
            throw Busy();
        }

        var pending = Path.Combine(directory.FullName, $"{key}.{boot:D}.pending");
        try
        {
            using var handle = File.OpenHandle(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        }
        catch (IOException)
        {
            throw Busy();
        }

        try
        {
            if (directory.EnumerateFileSystemInfos(key + ".*").Any(entry => entry.FullName != pending && IsActive(entry)))
            {
                throw Busy();
            }

            return pending;
        }
        catch
        {
            BestEffortFile.TryDeleteFile(pending);
            throw;
        }
    }

    internal static string Publish(string pending, int group)
    {
        var ticks = Leader(group).StartTicks;
        var path = Path.ChangeExtension(pending, string.Create(CultureInfo.InvariantCulture, $"{group}.{ticks}"));
        File.Move(pending, path);
        return path;
    }

    private static LinuxProcStat Leader(int group) =>
        LinuxProcStat.Read(string.Create(CultureInfo.InvariantCulture, $"/proc/{group}/stat"));

    private static bool IsActive(FileSystemInfo entry)
    {
        var parts = entry.Name.Split('.');
        if (entry is not FileInfo || entry.LinkTarget is not null || !VllmProfile.IsDigest(parts[0])
            || parts.Length is not (3 or 4) || !Guid.TryParseExact(parts[1], "D", out var boot) || !Guid.TryParse(LinuxBootId.Current, out var current))
        {
            return true;
        }

        // A dead parent can leave an unregistered child between fork and publish. Only reboot rules that out.
        if (boot == current)
        {
            if (parts.Length != 4 || !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var group) || group <= 1
                || !long.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var started))
            {
                return true;
            }

            // Before setsid the leader can exist without its group. After leader exit the group can survive it.
            var leader = Leader(group);
            if (leader.Outcome == LinuxProcStatOutcome.Unreadable
                || leader.Outcome == LinuxProcStatOutcome.Parsed && (started == 0 || leader.StartTicks == started)
                || leader.Outcome == LinuxProcStatOutcome.Missing && !VllmServerSupervisor.ProbeGroupGone(group))
            {
                return true;
            }
        }

        BestEffortFile.TryDeleteFile(entry.FullName);
        return false;
    }

    private static VllmServerStartException Busy() =>
        new("Another vLLM server on this GPU has not been confirmed stopped. Check all nodes sharing this cache. An interrupted launch with unknown child ownership requires a host restart.")
        {
            Failure = VllmServerStartFailure.Busy
        };
}
