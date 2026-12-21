namespace XE_Local_AI_Engine.Providers.Abstractions;

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;

/// <summary>Linux statx with no-follow checks on filesystem inputs. The kernel defines one layout for all architectures.</summary>
[SupportedOSPlatform("linux")]
public static partial class LinuxFileStatus
{
    private const int AtCurrentDirectory = -100;
    private const int AtSymlinkNoFollow = 0x100;
    private const uint TypeModeAndUid = 0xB;
    private const uint Identity = 0x3DF; // mode, links, owner, group, mtime, ctime, inode, size
    private const int ModeOffset = 28;
    private const int FileTypeMask = 0xF000;

    public static uint EffectiveUserId => GetEffectiveUserId();

    /// <summary><paramref name="runtimeDirectory" /> when it is an absolute 0700 directory owned by <paramref name="uid" />, else <c>/tmp</c>.</summary>
    [SuppressMessage("Security Hotspot",
        "S5443:Using publicly writable directories is security-sensitive",
        Justification = "Only the parent; both supervisors require a 0700 directory owned by this uid below it before every spawn.")]
    public static string ResolveShortRoot(string? runtimeDirectory, uint uid) =>
        runtimeDirectory is { Length: > 0 } && Path.IsPathFullyQualified(runtimeDirectory) && IsOwnerOnlyDirectory(runtimeDirectory, uid)
            ? runtimeDirectory
            : "/tmp";

    public static bool IsOwnerOnlyDirectory(string path, uint uid)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        Span<byte> bytes = stackalloc byte[256];
        return Read(path, TypeModeAndUid, bytes)
               && BitConverter.ToUInt16(bytes[ModeOffset..]) == 0x41C0 // directory, 0700
               && BitConverter.ToUInt32(bytes[20..]) == uid;
    }

    /// <summary>Compare the kernel's running image with a verified binary, including across a private bind mount.</summary>
    public static bool RunsExecutable(int pid, string executable)
    {
        ArgumentException.ThrowIfNullOrEmpty(executable);
        const uint typeAndInode = 0x101;
        var proc = string.Create(CultureInfo.InvariantCulture, $"/proc/{pid}/exe");
        Span<byte> expected = stackalloc byte[256];
        Span<byte> running = stackalloc byte[256];
        // Follow only the kernel link. Compare stx_ino and stx_dev_{major,minor} from linux/stat.h.
        return pid > 1 && Read(executable, typeAndInode, expected) && (BitConverter.ToUInt16(expected[ModeOffset..]) & FileTypeMask) == 0x8000
               && Statx(AtCurrentDirectory, proc, 0, typeAndInode, running) == 0 && (BitConverter.ToUInt32(running) & typeAndInode) == typeAndInode
               && expected[32..40].SequenceEqual(running[32..40]) && expected[136..144].SequenceEqual(running[136..144]);
    }

    /// <summary>Rejects special files and hard links. Optionally contributes the entry's identity to a local change detector.</summary>
    public static bool TryAppendIdentity(string path, bool directory, IncrementalHash? metadata) =>
        TryAppendIdentity(path, directory, metadata, allowHardLinks: false);

    /// <summary>Bind the GGUF digest cache to the actual inode and change time. Original weights can be hard-linked into a lab.</summary>
    public static string? SharedFileIdentity(string path)
    {
        using var metadata = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        return TryAppendIdentity(path, directory: false, metadata, allowHardLinks: true)
            ? Convert.ToHexStringLower(metadata.GetHashAndReset())
            : null;
    }

    private static bool TryAppendIdentity(string path, bool directory, IncrementalHash? metadata, bool allowHardLinks)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        Span<byte> bytes = stackalloc byte[256];
        if (!Read(path, Identity, bytes)
            || (BitConverter.ToUInt16(bytes[ModeOffset..]) & FileTypeMask) != (directory ? 0x4000 : 0x8000)
            || !directory && !allowHardLinks && BitConverter.ToUInt32(bytes[16..]) != 1)
        {
            return false;
        }

        // Include ctime even if a writer restored mtime. Reads must not invalidate the stamp via atime.
        metadata?.AppendData(bytes[16..48]);
        metadata?.AppendData(bytes[96..128]);
        return true;
    }

    private static bool Read(string path, uint mask, Span<byte> buffer) =>
        Statx(AtCurrentDirectory, path, AtSymlinkNoFollow, mask, buffer) == 0 && (BitConverter.ToUInt32(buffer) & mask) == mask;

    [LibraryImport("libc", EntryPoint = "geteuid")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial uint GetEffectiveUserId();

    [LibraryImport("libc", EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int Statx(int directoryFileDescriptor, string pathname, int flags, uint mask, Span<byte> buffer);
}
