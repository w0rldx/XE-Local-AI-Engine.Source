namespace XE_Local_AI_Engine.Providers.Abstractions;

using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;

/// <summary>Linux statx without following links. The kernel defines one layout for all architectures.</summary>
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

    public static bool IsOwnerOnlyDirectory(string path, uint uid)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        Span<byte> bytes = stackalloc byte[256];
        return Read(path, TypeModeAndUid, bytes)
               && BitConverter.ToUInt16(bytes[ModeOffset..]) == 0x41C0 // directory, 0700
               && BitConverter.ToUInt32(bytes[20..]) == uid;
    }

    /// <summary>Rejects special files and hard links. Optionally contributes the entry's identity to a local change detector.</summary>
    public static bool TryAppendIdentity(string path, bool directory, IncrementalHash? metadata)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        Span<byte> bytes = stackalloc byte[256];
        if (!Read(path, Identity, bytes)
            || (BitConverter.ToUInt16(bytes[ModeOffset..]) & FileTypeMask) != (directory ? 0x4000 : 0x8000)
            || !directory && BitConverter.ToUInt32(bytes[16..]) != 1)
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
